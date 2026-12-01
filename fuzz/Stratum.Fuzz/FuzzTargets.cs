using System.Buffers;
using System.Text;
using Stratum.Engine.IO;
using Stratum.Engine.Primitives;
using Stratum.Engine.Primitives.Comparers;
using Stratum.Engine.SSTable;
using Stratum.Engine.Version;
using Stratum.Engine.Wal;
using Stratum.Engine.Write;

namespace Stratum.Fuzz;

internal static class FuzzTargets
{
    private const string ManifestFileName = "MANIFEST-000001";
    // Metadata lookup must not initialize engine objects before the fuzzer callback runs.
    public static IReadOnlyList<FuzzTarget> All { get; } =
    [
        new("data-block", "Data block decoder and iterator traversal.", DecodeBlock, CreateBlockSeeds),
        new("manifest-edit", "Version edit decoder and key-order validation (FORMAT 7).", DecodeVersionEdit, CreateVersionEditSeeds),
        new("table-footer", "SSTable footer decoder.", DecodeFooter, CreateFooterSeeds),
        new("table-properties", "SSTable properties block decoder.", DecodeProperties, CreatePropertiesSeeds),
        new("wal-fragments", "WAL physical fragment reader and batch decoder.", DecodeWal, CreateWalSeeds),
        new("wal-batch", "Write batch payload decoder without fragment framing.", DecodeWalBatch, CreateWalBatchSeeds),
    ];

    public static FuzzTarget? Find(string name) => All.FirstOrDefault(target => string.Equals(target.Name, name, StringComparison.Ordinal));

    private static void DecodeVersionEdit(ReadOnlySpan<byte> input)
    {
        var edit = VersionEdit.Decode(input, ManifestFileName, 0);
        edit.ValidateKeyOrder(new InternalKeyComparer(BytewiseKeyComparer.Instance), ManifestFileName, 0);
        _ = edit.Encode();
    }

    private static void DecodeBlock(ReadOnlySpan<byte> input)
    {
        if (input.Length > TableFormat.MaxDataBlockContents)
        {
            throw new StratumCorruptionException("Data block exceeds limit.", "fuzz", 0);
        }

        var block = BlockReader.Open(input.ToArray(), "fuzz", 0);
        Traverse(block, null);
        Traverse(block, new InternalKeyComparer(BytewiseKeyComparer.Instance));
    }

    private static void Traverse(BlockReader block, InternalKeyComparer? comparer)
    {
        var iterator = new BlockIterator(comparer);
        iterator.Reset(block);
        for (iterator.SeekToFirst(); iterator.IsValid; iterator.Next()) { }
        for (iterator.SeekToLast(); iterator.IsValid; iterator.Prev()) { }
        iterator.SeekToFirst();
        if (iterator.IsValid) { byte[] key = iterator.Key.ToArray(); iterator.Seek(key); iterator.SeekForPrev(key); }
    }

    private static void DecodeFooter(ReadOnlySpan<byte> input)
    {
        if (input.Length < TableFormat.FooterSize)
        {
            throw new StratumCorruptionException("Footer input is truncated.", "fuzz", 0);
        }

        _ = TableFooter.Decode(input[^TableFormat.FooterSize..], input.Length, "fuzz");
    }

    private static void DecodeProperties(ReadOnlySpan<byte> input)
    {
        if (input.Length > TableFormat.MaxMetaBlockContents)
        {
            throw new StratumCorruptionException("Properties block exceeds limit.", "fuzz", 0);
        }

        _ = TableProperties.Decode(BlockReader.Open(input.ToArray(), "fuzz", 0));
    }

    private static void DecodeWal(ReadOnlySpan<byte> input)
    {
        using var file = new MemoryFile();
        file.Write(input, 0);
        using var reader = new LogReader(file, "fuzz");
        while (true)
        {
            LogReadResult result = reader.ReadRecord(out ReadOnlySpan<byte> record);
            if (result == LogReadResult.EndOfFile)
            {
                break;
            }

            if (result == LogReadResult.Record)
            {
                if (WriteBatchFormat.Validate(record, out _, out _) == WriteBatchStatus.Valid)
                {
                    DecodeBatch(record);
                }
            }
        }
    }

    private static void DecodeBatch(ReadOnlySpan<byte> payload)
    {
        var batch = new WriteBatchReader(payload);
        while (batch.TryReadNext(out _, out _, out _)) { }
    }

    private static void DecodeWalBatch(ReadOnlySpan<byte> input)
    {
        if (WriteBatchFormat.Validate(input, out _, out _) == WriteBatchStatus.Valid)
        {
            DecodeBatch(input);
        }
    }

    private static List<KeyValuePair<string, byte[]>> CreateVersionEditSeeds()
    {
        var snapshot = new VersionEdit { IsSnapshot = true, ComparerName = BytewiseKeyComparer.Instance.Name, LogNumber = 4, NextFileNumber = 9, LastSequence = 120, PrefixExtractorName = string.Empty };
        snapshot.AddNewFile(0, CreateFile(5, "apple", "melon", 1, 60));
        snapshot.AddNewFile(1, CreateFile(6, "alpha", "omega", 61, 120));
        snapshot.SetCompactPointer(1, Key("kiwi", 80));
        var incremental = new VersionEdit(); incremental.AddDeletedFile(0, 5); incremental.AddNewFile(2, CreateFile(8, "apple", "melon", 1, 60)); incremental.SetCompactPointer(0, Key("melon", 1));
        snapshot.AddNewFile(2, CreateFile(7, "pear", "plum", 121, 180));
        return [new("empty-edit", new VersionEdit().Encode()), new("incremental-edit", incremental.Encode()), new("snapshot-edit", snapshot.Encode())];
    }

    private static List<KeyValuePair<string, byte[]>> CreateBlockSeeds() => Enumerable.Range(1, 3).Select(interval =>
    {
        var builder = new BlockBuilder(interval);
        for (int i = 0; i < 24; i++)
        {
            string user = i < 12 ? "shared-prefix-" + i.ToString("D2", System.Globalization.CultureInfo.InvariantCulture) : "other-" + i.ToString("D2", System.Globalization.CultureInfo.InvariantCulture);
            builder.Add(Key(user, (ulong)i + 1), i % 7 == 0 ? [] : Encoding.UTF8.GetBytes("value-" + i.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }
        return new KeyValuePair<string, byte[]>("restart-" + interval, builder.Finish().ToArray());
    }).ToList();

    private static List<KeyValuePair<string, byte[]>> CreateFooterSeeds() => Enumerable.Range(1, 3).Select(i =>
    { byte[] bytes = new byte[TableFormat.FooterSize + 24]; new TableFooter(new((ulong)i, (ulong)i + 2), new((ulong)i + 3, (ulong)i + 4)).Encode(bytes.AsSpan(24)); return new KeyValuePair<string, byte[]>("footer-" + i, bytes); }).ToList();

    private static List<KeyValuePair<string, byte[]>> CreatePropertiesSeeds() => Enumerable.Range(1, 3).Select(i =>
    { byte[] k1 = Key("a" + i, 1), k2 = Key("z" + i, 2); var props = new TableProperties { ComparerName = BytewiseKeyComparer.Instance.Name, CreationTime = DateTimeOffset.UnixEpoch, Entries = 2, DataBlocks = 1, SmallestKey = k1, LargestKey = k2, SmallestSequence = 1, LargestSequence = 2 }; var b = new BlockBuilder(1); props.WriteTo(b); return new KeyValuePair<string, byte[]>("properties-" + i, b.Finish().ToArray()); }).ToList();

    private static List<KeyValuePair<string, byte[]>> CreateWalSeeds() => Enumerable.Range(1, 3).Select(i =>
    { byte[] payload = CreateBatchPayload(i); using var file = new MemoryFile(); using (var writer = new LogWriter(file)) { writer.AddRecord(payload); } return new KeyValuePair<string, byte[]>("record-" + i, file.ToArray()); }).ToList();

    private static List<KeyValuePair<string, byte[]>> CreateWalBatchSeeds() => Enumerable.Range(1, 3)
        .Select(i => new KeyValuePair<string, byte[]>("batch-" + i, CreateBatchPayload(i))).ToList();

    private static byte[] CreateBatchPayload(int index)
    {
        using var batch = new WriteBatch();
        batch.Put(Encoding.UTF8.GetBytes("key" + index), index == 3 ? new byte[40_000] : Encoding.UTF8.GetBytes("value" + index));
        byte[] payload = new byte[(int)batch.EncodedSize];
        batch.TryCopyTo(payload, out _, out _);
        WriteBatchFormat.WriteHeader(payload, (ulong)(index * 100), 1);
        return payload;
    }

    private static FileMetadata CreateFile(ulong number, string smallest, string largest, ulong smallestSequence, ulong largestSequence) => new(number, 4096, Key(smallest, largestSequence), Key(largest, smallestSequence), smallestSequence, largestSequence);
    private static byte[] Key(string userKey, ulong sequence) { byte[] user = Encoding.UTF8.GetBytes(userKey); byte[] key = new byte[InternalKey.GetEncodedLength(user.Length)]; InternalKey.Encode(key, user, sequence, EntryType.Put); return key; }

    private sealed class MemoryFile : IRandomAccessFile
    {
        private byte[] _bytes = [];
        public long Length => _bytes.Length;
        public int Read(Span<byte> destination, long offset) { if (offset < 0 || offset >= _bytes.Length) { return 0; } int count = Math.Min(destination.Length, _bytes.Length - (int)offset); _bytes.AsSpan((int)offset, count).CopyTo(destination); return count; }
        public void Write(ReadOnlySpan<byte> source, long offset) { int end = checked((int)offset + source.Length); if (end > _bytes.Length) { Array.Resize(ref _bytes, end); } source.CopyTo(_bytes.AsSpan((int)offset)); }
        public void SetLength(long length) => Array.Resize(ref _bytes, checked((int)length));
        public void FlushToDisk() { }
        public byte[] ToArray() => _bytes.ToArray();
        public void Dispose() { }
    }
}
