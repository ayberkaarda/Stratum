using System.Buffers;
using System.Text;
using Stratum.Engine.Primitives;

namespace Stratum.Engine.SSTable;

internal sealed class TableProperties
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    public string ComparerName { get; init; } = "";
    public string CompressorName { get; init; } = "none";
    public DateTimeOffset CreationTime { get; init; }
    public ulong DataBlocks { get; init; }
    public ulong Entries { get; init; }
    public int FilterBitsPerKey { get; init; }
    public byte[] LargestKey { get; init; } = [];
    public ulong LargestSequence { get; init; }
    public string? PrefixExtractorName { get; init; }
    public ulong RawKeyBytes { get; init; }
    public ulong RawValueBytes { get; init; }
    public byte[] SmallestKey { get; init; } = [];
    public ulong SmallestSequence { get; init; }
    public ulong Tombstones { get; init; }
    public IReadOnlyList<KeyValuePair<string, byte[]>> RawProperties { get; init; } = [];
    public void WriteTo(BlockBuilder builder)
    {
        if (builder.RestartInterval != 1 || !builder.IsEmpty)
        {
            throw new ArgumentException("Properties require an empty block with restart interval one.", nameof(builder));
        }
        void Text(string name, string value) => builder.Add(Encoding.ASCII.GetBytes(name), Encoding.UTF8.GetBytes(value));
        void Number(string name, ulong value)
        {
            Span<byte> bytes = stackalloc byte[10];
            int size = Varint.Write(bytes, value);
            builder.Add(Encoding.ASCII.GetBytes(name), bytes[..size]);
        }
        Text("stratum.comparer", ComparerName);
        Text("stratum.compressor", CompressorName);
        Number("stratum.creation.time.ms", checked((ulong)CreationTime.ToUnixTimeMilliseconds()));
        Number("stratum.data.blocks", DataBlocks);
        Number("stratum.entries", Entries);
        Number("stratum.filter.bits.per.key", (ulong)FilterBitsPerKey);
        builder.Add("stratum.largest.key"u8, LargestKey);
        Number("stratum.largest.seq", LargestSequence);
        if (PrefixExtractorName != null)
        {
            Text("stratum.prefix.extractor", PrefixExtractorName);
        }
        Number("stratum.raw.key.bytes", RawKeyBytes);
        Number("stratum.raw.value.bytes", RawValueBytes);
        builder.Add("stratum.smallest.key"u8, SmallestKey);
        Number("stratum.smallest.seq", SmallestSequence);
        Number("stratum.tombstones", Tombstones);
    }

    public static TableProperties Decode(BlockReader block)
    {
        block.Validate(null);
        return DecodeValidated(block);
    }

    internal static TableProperties DecodeValidated(BlockReader block)
    {
        var offsets = new Dictionary<string, int>(StringComparer.Ordinal);
        StratumCorruptionException Invalid(string name) =>
            new($"Invalid property {name} at in-block offset {offsets[name]}.", block.FileName, block.BlockOffset);
        var values = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var raw = new List<KeyValuePair<string, byte[]>>();
        var iterator = new BlockIterator(null);
        iterator.Reset(block);
        for (iterator.SeekToFirst(); iterator.IsValid; iterator.Next())
        {
            string name;
            try
            {
                name = StrictUtf8.GetString(iterator.Key);
            }
            catch (DecoderFallbackException)
            {
                throw new StratumCorruptionException($"Invalid property name at in-block offset {iterator.EntryOffset}.", block.FileName, block.BlockOffset);
            }
            byte[] bytes = iterator.Value.ToArray();
            if (!values.TryAdd(name, bytes))
            {
                throw new StratumCorruptionException($"Duplicate property {name} at in-block offset {iterator.EntryOffset}.", block.FileName, block.BlockOffset);
            }
            offsets.Add(name, iterator.EntryOffset);
            raw.Add(new(name, bytes));
        }
        byte[] Required(string name) => values.TryGetValue(name, out byte[]? value) ? value : throw new StratumCorruptionException($"Missing required property {name}.", block.FileName, block.BlockOffset);
        ulong Number(string name)
        {
            byte[] bytes = Required(name);
            if (Varint.TryRead(bytes, out ulong number, out int consumed) != VarintStatus.Success || consumed != bytes.Length)
            {
                throw Invalid(name);
            }
            return number;
        }
        string Text(string name)
        {
            byte[] bytes = Required(name);
            if (bytes.Length is < 1 or > 255)
            {
                throw Invalid(name);
            }
            try
            {
                return StrictUtf8.GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                throw Invalid(name);
            }
        }
        byte[] Key(string name)
        {
            byte[] key = Required(name);
            if (InternalKey.TryParse(key, out _, out _, out _) != InternalKeyStatus.Valid)
            {
                throw Invalid(name);
            }
            return key;
        }
        byte[] bitBytes = Required("stratum.filter.bits.per.key");
        if (Varint.TryRead(bitBytes, out uint bits, out int bitLength) != VarintStatus.Success || bitLength != bitBytes.Length)
        {
            throw Invalid("stratum.filter.bits.per.key");
        }
        ulong milliseconds = Number("stratum.creation.time.ms");
        ulong smallestSequence = Number("stratum.smallest.seq"), largestSequence = Number("stratum.largest.seq");
        string compressor = Text("stratum.compressor");
        if (bits > 32)
        {
            throw Invalid("stratum.filter.bits.per.key");
        }
        if (milliseconds > 253402300799999UL)
        {
            throw Invalid("stratum.creation.time.ms");
        }
        if (!InternalKey.IsValidSequence(smallestSequence))
        {
            throw Invalid("stratum.smallest.seq");
        }
        if (!InternalKey.IsValidSequence(largestSequence) || smallestSequence > largestSequence)
        {
            throw Invalid("stratum.largest.seq");
        }
        if (compressor is not ("none" or "deflate" or "zstd"))
        {
            throw Invalid("stratum.compressor");
        }
        return new TableProperties
        {
            ComparerName = Text("stratum.comparer"),
            CompressorName = compressor,
            CreationTime = DateTimeOffset.FromUnixTimeMilliseconds((long)milliseconds),
            DataBlocks = Number("stratum.data.blocks"),
            Entries = Number("stratum.entries"),
            FilterBitsPerKey = (int)bits,
            LargestKey = Key("stratum.largest.key"),
            LargestSequence = largestSequence,
            PrefixExtractorName = values.ContainsKey("stratum.prefix.extractor") ? Text("stratum.prefix.extractor") : null,
            RawKeyBytes = Number("stratum.raw.key.bytes"),
            RawValueBytes = Number("stratum.raw.value.bytes"),
            SmallestKey = Key("stratum.smallest.key"),
            SmallestSequence = smallestSequence,
            Tombstones = Number("stratum.tombstones"),
            RawProperties = raw.AsReadOnly(),
        }
;
    }
}

