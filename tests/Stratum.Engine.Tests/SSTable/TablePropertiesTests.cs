using System.Buffers;
using System.Text;
using Stratum.Engine.Primitives;
using Stratum.Engine.SSTable;
using static Stratum.Engine.Tests.SSTable.TableTestSupport;

namespace Stratum.Engine.Tests.SSTable;

public sealed class TablePropertiesTests
{
    private static TableProperties Example() => new()
    {
        ComparerName = "stratum.bytewise",
        CompressorName = "none",
        CreationTime = Time,
        DataBlocks = 2,
        Entries = 3,
        FilterBitsPerKey = 10,
        LargestKey = Key("z", 8),
        LargestSequence = 8,
        PrefixExtractorName = "fixed-three",
        RawKeyBytes = 30,
        RawValueBytes = 50,
        SmallestKey = Key("a", 2),
        SmallestSequence = 2,
        Tombstones = 1,
    }
;
    private static byte[] Encode(TableProperties properties)
    {
        var builder = new BlockBuilder(1);
        properties.WriteTo(builder);
        return builder.Finish().ToArray();
    }

    private static byte[] Change(byte[] original, string name, byte[]? value, string? replacementName = null)
    {
        var properties = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        var iterator = new BlockIterator(null);
        iterator.Reset(BlockReader.Open(original, FileName, 42));
        for (iterator.SeekToFirst(); iterator.IsValid; iterator.Next())
        {
            string key = Encoding.UTF8.GetString(iterator.Key);
            if (!string.Equals(key, name, StringComparison.Ordinal))
            {
                properties.Add(key, iterator.Value.ToArray());
            }
        }
        if (value != null)
        {
            properties.Add(replacementName ?? name, value);
        }
        var builder = new BlockBuilder(1);
        foreach (KeyValuePair<string, byte[]> pair in properties)
        {
            builder.Add(Encoding.UTF8.GetBytes(pair.Key), pair.Value);
        }
        return builder.Finish().ToArray();
    }
    [Fact]
    public void All_properties_and_unknown_extensions_round_trip()
    {
        byte[] bytes = Encode(Example());
        var result = TableProperties.Decode(BlockReader.Open(bytes, FileName, 42));
        Assert.Equal("stratum.bytewise", result.ComparerName);
        Assert.Equal("none", result.CompressorName);
        Assert.Equal(Time, result.CreationTime);
        Assert.Equal(2UL, result.DataBlocks);
        Assert.Equal(3UL, result.Entries);
        Assert.Equal(10, result.FilterBitsPerKey);
        Assert.Equal(Key("z", 8), result.LargestKey);
        Assert.Equal(8UL, result.LargestSequence);
        Assert.Equal("fixed-three", result.PrefixExtractorName);
        Assert.Equal(30UL, result.RawKeyBytes);
        Assert.Equal(50UL, result.RawValueBytes);
        Assert.Equal(Key("a", 2), result.SmallestKey);
        Assert.Equal(2UL, result.SmallestSequence);
        Assert.Equal(1UL, result.Tombstones);
        Assert.Equal(14, result.RawProperties.Count);
        bytes = Change(bytes, "extension", [1, 2, 3]);
        result = TableProperties.Decode(BlockReader.Open(bytes, FileName, 42));
        Assert.Equal("extension", result.RawProperties[0].Key);
        Assert.Equal(new byte[]
       {
 1, 2, 3
       }
       , result.RawProperties[0].Value);
        bytes = Change(bytes, "stratum.prefix.extractor", null);
        result = TableProperties.Decode(BlockReader.Open(bytes, FileName, 42));
        Assert.Null(result.PrefixExtractorName);
        Assert.Throws<ArgumentException>(() => Example().WriteTo(new BlockBuilder(16)));
        var used = new BlockBuilder(1);
        used.Add("a"u8, []);
        Assert.Throws<ArgumentException>(() => Example().WriteTo(used));
    }
    [Fact]
    public void Every_required_property_is_checked_and_malformed_values_are_corruption()
    {
        byte[] original = Encode(Example());
        var valid = TableProperties.Decode(BlockReader.Open(original, FileName, 42));
        foreach (KeyValuePair<string, byte[]> property in valid.RawProperties)
        {
            if (string.Equals(property.Key, "stratum.prefix.extractor", StringComparison.Ordinal))
            {
                continue;
            }
            byte[] missing = Change(original, property.Key, null);
            StratumCorruptionException missingError = Assert.Throws<StratumCorruptionException>(() => TableProperties.Decode(BlockReader.Open(missing, FileName, 42)));
            Assert.Equal(42, missingError.Offset);
            Assert.Contains($"Missing required property {property.Key}", missingError.Message, StringComparison.Ordinal);
        }
        (string Name, byte[] Bytes)[] invalid =
        [
            ("stratum.comparer", []), ("stratum.comparer", [0xff]), ("stratum.comparer", new byte[256]),
            ("stratum.compressor", "other"u8.ToArray()), ("stratum.entries", [0x80]), ("stratum.entries", [1, 0]),
            ("stratum.filter.bits.per.key", [33]), ("stratum.filter.bits.per.key", [0x80, 0x80, 0x80, 0x80, 0x80, 0]), ("stratum.smallest.seq", [0]), ("stratum.largest.seq", [1]),
            ("stratum.smallest.key", [1]), ("stratum.largest.key", new byte[9]),
            ("stratum.creation.time.ms", [0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 1]),
        ];
        foreach ((string name, byte[] bytes) in invalid)
        {
            byte[] changed = Change(original, name, bytes);
            var cursor = new BlockIterator(null);
            cursor.Reset(BlockReader.Open(changed, FileName, 42));
            cursor.Seek(Encoding.UTF8.GetBytes(name));
            StratumCorruptionException error = Assert.Throws<StratumCorruptionException>(() => TableProperties.Decode(BlockReader.Open(changed, FileName, 42)));
            Assert.Equal(42, error.Offset);
            Assert.Contains(name, error.Message, StringComparison.Ordinal);
            Assert.Contains($"in-block offset {cursor.EntryOffset}.", error.Message, StringComparison.Ordinal);
        }
        var builder = new BlockBuilder(1);
        builder.Add([0xff], []);
        AssertCorrupt(() => TableProperties.Decode(BlockReader.Open(builder.Finish().ToArray(), FileName, 42)), 42);
    }
}

