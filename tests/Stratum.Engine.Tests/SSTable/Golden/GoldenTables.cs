using System.Buffers;
using Stratum.Engine.IO;
using Stratum.Engine.Primitives;
using Stratum.Engine.Primitives.Comparers;
using Stratum.Engine.SSTable;
using static Stratum.Engine.Tests.SSTable.TableTestSupport;

namespace Stratum.Engine.Tests.SSTable.Golden;

internal static class GoldenTables
{
    internal const string DirectoryName = "SSTable/Golden";
    private static readonly KeyValuePair<byte[], byte[]>[] TwoEntries =
    [
        new(Key("apple", 1), "red"u8.ToArray()),
        new(Key("apricot", 2), "amber"u8.ToArray())
    ];

    internal static IReadOnlyList<(string Name, byte[] Bytes)> Fixtures =>
    [
        ("two-entries.sst", Build(TwoEntries)),
        ("two-entries-prefix.sst", Build(TwoEntries, Options(prefix: new Prefix()))),
        ("multi-block.sst", Build(MultiBlockEntries(), Options(target: 1)))
    ];

    internal static byte[] Build(IReadOnlyList<KeyValuePair<byte[], byte[]>> entries, TableBuilderOptions? options = null)
    {
        var fs = new InMemoryFileSystem();
        fs.CreateDirectory("golden");
        using IRandomAccessFile file = fs.CreateFile("golden/fixture.sst");
        using var builder = new TableBuilder(file, "fixture.sst", options ?? Options());
        foreach (KeyValuePair<byte[], byte[]> entry in entries)
        {
            builder.Add(entry.Key, entry.Value);
        }
        builder.Finish();
        byte[] bytes = new byte[(int)file.Length];
        Assert.Equal(bytes.Length, file.Read(bytes, 0));
        return bytes;
    }

    internal static IReadOnlyList<KeyValuePair<byte[], byte[]>> MultiBlockEntries() =>
    [
        new(Key("apple", 3), "new"u8.ToArray()),
        new(Key("apple", 2, EntryType.Delete), []),
        new(Key("apple", 1), "old"u8.ToArray()),
        new(Key("apricot", 1), "amber"u8.ToArray()),
        new(Key("banana", 1), "yellow"u8.ToArray())
    ];

    internal static void RegenerateIfRequested()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("STRATUM_REGENERATE_GOLDEN"), "1", StringComparison.Ordinal))
        {
            return;
        }
        string? directory = FindGoldenDirectory();
        if (directory is null)
        {
            throw new DirectoryNotFoundException("Could not locate the SSTable/Golden source directory.");
        }
        foreach ((string name, byte[] bytes) in Fixtures)
        {
            System.IO.File.WriteAllBytes(Path.Combine(directory, name), bytes);
        }
    }

    internal static string? FindGoldenDirectory()
    {
        DirectoryInfo? current = new(AppContext.BaseDirectory);
        while (current != null)
        {
            string candidate = Path.Combine(current.FullName, "tests", "Stratum.Engine.Tests", "SSTable", "Golden");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
            current = current.Parent;
        }
        return null;
    }
}

public sealed class GoldenTableTests
{
    public GoldenTableTests() => GoldenTables.RegenerateIfRequested();

    [Fact]
    public void Checked_in_tables_are_readable_and_builder_output_is_byte_stable()
    {
        foreach ((string name, byte[] rebuilt) in GoldenTables.Fixtures)
        {
            byte[] checkedIn = ReadFixture(name);
            Assert.Equal(checkedIn, rebuilt);
            using TableReader reader = OpenGolden(checkedIn, name);
            IReadOnlyList<KeyValuePair<byte[], byte[]>> expected = name == "multi-block.sst"
                ? GoldenTables.MultiBlockEntries()
                : [new(Key("apple", 1), "red"u8.ToArray()), new(Key("apricot", 2), "amber"u8.ToArray())];
            using TableIterator iterator = reader.CreateIterator();
            int index = 0;
            for (iterator.SeekToFirst(); iterator.IsValid; iterator.Next(), index++)
            {
                Assert.Equal(expected[index].Key, iterator.Key.ToArray());
                Assert.Equal(expected[index].Value, iterator.Value.ToArray());
            }
            Assert.Equal(expected.Count, index);
            index = expected.Count - 1;
            for (iterator.SeekToLast(); iterator.IsValid; iterator.Prev(), index--)
            {
                Assert.Equal(expected[index].Key, iterator.Key.ToArray());
                Assert.Equal(expected[index].Value, iterator.Value.ToArray());
            }
            Assert.Equal(-1, index);
            if (name == "multi-block.sst")
            {
                Assert.True(reader.DataBlockCount >= 3);
                Assert.Equal(1UL, reader.Properties.Tombstones);
                var destination = new ArrayBufferWriter<byte>();
                Assert.Equal(TableLookupResult.Found, reader.Get("apple"u8, 3, destination));
                Assert.Equal("new"u8.ToArray(), destination.WrittenSpan.ToArray());
                destination.Clear();
                Assert.Equal(TableLookupResult.Deleted, reader.Get("apple"u8, 2, destination));
                Assert.Equal(0, destination.WrittenCount);
                Assert.Equal(TableLookupResult.Found, reader.Get("apple"u8, 1, destination));
                Assert.Equal("old"u8.ToArray(), destination.WrittenSpan.ToArray());
                byte[][] keys = [Key("apple", 3), Key("apple", 2, EntryType.Delete), Key("apq", InternalKey.MaxSequence), Key("apricot", 1), Key("c", InternalKey.MaxSequence)];
                BlockIterator indexCursor = reader.CreateIndexIterator();
                int keyIndex = 0;
                for (indexCursor.SeekToFirst(); indexCursor.IsValid; indexCursor.Next(), keyIndex++)
                {
                    Assert.Equal(keys[keyIndex], indexCursor.Key.ToArray());
                }
                Assert.Equal(keys.Length, keyIndex);
            }
            if (name == "two-entries-prefix.sst")
            {
                Assert.True(reader.PrefixMayMatch("app"u8));
            }
        }
    }

    [Fact]
    public void Two_entry_table_contains_the_format_91_and_94_vectors()
    {
        byte[] bytes = ReadFixture("two-entries.sst");
        byte[] dataContents = Hex("00 0D 03 61 70 70 6C 65 01 01 00 00 00 00 00 00 72 65 64 02 0D 05 72 69 63 6F 74 01 02 00 00 00 00 00 00 61 6D 62 65 72 00 00 00 00 01 00 00 00");
        Assert.Equal(dataContents, bytes.AsSpan(0, dataContents.Length).ToArray());
        Assert.Equal(Convert.FromHexString("0072C12C8B"), bytes.AsSpan(dataContents.Length, 5).ToArray());

        using TableReader reader = OpenGolden(bytes, "two-entries.sst");
        TableBlockHandle filter = Assert.IsType<TableBlockHandle>(reader.KeyFilterHandle);
        Assert.Equal(new TableBlockHandle(53, 9), filter);
        Assert.Equal(Convert.FromHexString("0B6800068080302007"), ReadBlockContents(bytes, filter));
        Assert.Equal(Convert.FromHexString("000D807DEF"), bytes.AsSpan((int)(filter.Offset + filter.Size), 5).ToArray());
    }

    [Fact]
    public void Two_entry_metadata_matches_fixed_index_properties_and_metaindex_bytes()
    {
        byte[] bytes = ReadFixture("two-entries.sst");
        using TableReader reader = OpenGolden(bytes, "two-entries.sst");
        Assert.Equal(new TableBlockHandle(67, 416), reader.PropertiesHandle);
        Assert.Equal(new TableBlockHandle(488, 48), reader.Footer.Metaindex);
        Assert.Equal(new TableBlockHandle(541, 22), reader.Footer.Index);
        Assert.Equal(Hex("0009026201FFFFFFFFFFFFFF00300000000001000000"), ReadBlockContents(bytes, reader.Footer.Index));
        Assert.Equal(Hex("000F0266696C7465722E6B65792E787868333509000A0370726F7065727469657343A003000000001400000002000000"),
            ReadBlockContents(bytes, reader.Footer.Metaindex));
        byte[] properties = Hex(
            "0010107374726174756D2E636F6D70617265727374726174756D2E6279746577697365" +
            "0012047374726174756D2E636F6D70726573736F726E6F6E65" +
            "0018067374726174756D2E6372656174696F6E2E74696D652E6D7380D0EAB6B733" +
            "0013017374726174756D2E646174612E626C6F636B7301" +
            "000F017374726174756D2E656E747269657302" +
            "001B017374726174756D2E66696C7465722E626974732E7065722E6B65790A" +
            "00130F7374726174756D2E6C6172676573742E6B657961707269636F740102000000000000" +
            "0013017374726174756D2E6C6172676573742E73657102" +
            "0015017374726174756D2E7261772E6B65792E62797465731C" +
            "0017017374726174756D2E7261772E76616C75652E627974657308" +
            "00140D7374726174756D2E736D616C6C6573742E6B65796170706C650101000000000000" +
            "0014017374726174756D2E736D616C6C6573742E73657101" +
            "0012017374726174756D2E746F6D6273746F6E657300" +
            "00000000230000003C0000005D0000007400000087000000A6000000CB000000E2000000FB000000160100003A010000520100000D000000");
        Assert.Equal(properties, ReadBlockContents(bytes, reader.PropertiesHandle));
        Assert.Equal("stratum.bytewise", reader.Properties.ComparerName);
        Assert.Equal("none", reader.Properties.CompressorName);
        Assert.Equal(Time, reader.Properties.CreationTime);
        Assert.Equal(1UL, reader.Properties.DataBlocks);
        Assert.Equal(2UL, reader.Properties.Entries);
        Assert.Equal(28UL, reader.Properties.RawKeyBytes);
        Assert.Equal(8UL, reader.Properties.RawValueBytes);
        Assert.Equal(1UL, reader.Properties.SmallestSequence);
        Assert.Equal(2UL, reader.Properties.LargestSequence);
        Assert.Equal(Key("apple", 1), reader.Properties.SmallestKey);
        Assert.Equal(Key("apricot", 2), reader.Properties.LargestKey);
        Assert.Equal(10, reader.Properties.FilterBitsPerKey);
        Assert.Equal(0UL, reader.Properties.Tombstones);
        Assert.Null(reader.Properties.PrefixExtractorName);
        BlockIterator index = reader.CreateIndexIterator();
        index.SeekToFirst();
        Assert.Equal(Key("b", InternalKey.MaxSequence), index.Key.ToArray());
        Assert.Equal(new TableBlockHandle(0, 48), Handle(index.Value));
        index.Next();
        Assert.False(index.IsValid);
    }

    [Fact]
    public void Footer_matches_format_95_vector_and_checked_in_footer_round_trips()
    {
        Span<byte> expected = stackalloc byte[52];
        new TableFooter(new(4200, 61), new(4266, 25)).Encode(expected);
        byte[] vector = Convert.FromHexString("E8203DAA211900000000000000000000000000000000000000000000000000000000000000000000010000005354524154535354");
        Assert.Equal(vector, expected.ToArray());

        byte[] bytes = ReadFixture("two-entries.sst");
        ReadOnlySpan<byte> footerBytes = bytes.AsSpan(bytes.Length - 52);
        var footer = TableFooter.Decode(footerBytes, bytes.Length, "two-entries.sst");
        Span<byte> encoded = stackalloc byte[52];
        footer.Encode(encoded);
        Assert.Equal(footerBytes.ToArray(), encoded.ToArray());
    }

    private static byte[] ReadBlockContents(byte[] file, TableBlockHandle handle) => file.AsSpan((int)handle.Offset, (int)handle.Size).ToArray();

    private static byte[] Hex(string value) => Convert.FromHexString(value.Replace(" ", string.Empty, StringComparison.Ordinal));

    private static byte[] ReadFixture(string name)
    {
        string directory = GoldenTables.FindGoldenDirectory() ?? Path.Combine(AppContext.BaseDirectory, "SSTable", "Golden");
        return System.IO.File.ReadAllBytes(Path.Combine(directory, name));
    }

    private static TableReader OpenGolden(byte[] bytes, string name)
    {
        IRandomAccessFile file = File(bytes);
        try
        {
            return TableReader.Open(file, name, 0, InternalKeyComparer.Bytewise,
                name == "two-entries-prefix.sst" ? new Prefix() : null, null);
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }
}
