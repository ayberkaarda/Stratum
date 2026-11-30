using System.Text;
using Stratum.Engine.Diagnostics.Inspection;
using Stratum.Engine.IO;
using Stratum.Engine.Primitives;
using Stratum.Engine.SSTable;
using Stratum.Engine.Tests.SSTable;

namespace Stratum.Engine.Tests.Diagnostics.Inspection;

internal static class InspectionTestKit
{
    internal const string Folder = "inspect";

    internal static string TablePath { get; } = Path.Combine(Folder, TableTestSupport.FileName);

    internal static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal static InMemoryFileSystem Store(byte[] bytes, string? path = null)
    {
        var fs = new InMemoryFileSystem();
        fs.CreateDirectory(Folder);
        using IRandomAccessFile file = fs.CreateFile(path ?? TablePath);
        file.Write(bytes, 0);
        file.FlushToDisk();
        return fs;
    }

    internal static byte[] ReadAll(IFileSystem fs, string? path = null)
    {
        using IRandomAccessFile file = fs.OpenFile(path ?? TablePath);
        byte[] bytes = new byte[(int)file.Length];
        Assert.Equal(bytes.Length, file.Read(bytes, 0));
        return bytes;
    }

    internal static async Task<TableInspection> OpenAsync(byte[] bytes, InspectionOptions? options = null) =>
        (TableInspection)await StratumInspection.OpenSstAsync(TablePath, options, Store(bytes), Ct);

    /// <summary>Seeded entries: ascending user keys, one in seven a deletion, compressible values.</summary>
    internal static List<KeyValuePair<byte[], byte[]>> Entries(int count, int seed = 4711)
    {
        var random = new Random(seed);
        var entries = new List<KeyValuePair<byte[], byte[]>>(count);
        for (int i = 0; i < count; i++)
        {
            EntryType type = i % 7 == 3 ? EntryType.Delete : EntryType.Put;
            byte[] value = type == EntryType.Delete
                ? []
                : Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat($"value-{random.Next(100)}-", 6)));
            entries.Add(new(TableTestSupport.Key($"key-{i:D6}", (ulong)(i + 1), type), value));
        }

        return entries;
    }

    internal static byte[] Build(int count, BlockCompression compression = BlockCompression.None, int target = 4096,
        int bits = 10, IPrefixExtractor? prefix = null) =>
        TableTestSupport.Build(Entries(count), TableTestSupport.Options(target, compression, bits, prefix));

    internal static async Task<List<InspectedEntry>> ReadAllAsync(SstInspection inspection, BlockHandle handle)
    {
        var entries = new List<InspectedEntry>();
        await foreach (InspectedEntry entry in inspection.ReadBlockAsync(handle, Ct))
        {
            entries.Add(entry);
        }

        return entries;
    }

    internal static TableBlockHandle Internal(BlockHandle handle) => new(handle.Offset, handle.Size);

    internal static BlockDescription Single(SstInspection inspection, BlockKind kind)
    {
        BlockDescription? found = null;
        foreach (BlockDescription block in inspection.Blocks)
        {
            if (block.Kind == kind)
            {
                Assert.Null(found);
                found = block;
            }
        }

        return Assert.IsType<BlockDescription>(found);
    }

    internal static List<BlockDescription> OfKind(SstInspection inspection, BlockKind kind)
    {
        var result = new List<BlockDescription>();
        foreach (BlockDescription block in inspection.Blocks)
        {
            if (block.Kind == kind)
            {
                result.Add(block);
            }
        }

        return result;
    }

    internal static T WithReader<T>(byte[] table, Func<TableReader, T> read, IPrefixExtractor? prefix = null)
    {
        using TableReader reader = TableTestSupport.Open(table, prefix: prefix);
        return read(reader);
    }

    /// <summary>Overwrites a property value in place (same length) and repairs the properties trailer.</summary>
    internal static void TamperProperty(byte[] table, string name, Action<Span<byte>> mutate)
    {
        TableBlockHandle handle = WithReader(table, reader => reader.PropertiesHandle);
        var block = BlockReader.Open(table.AsMemory((int)handle.Offset, (int)handle.Size), TableTestSupport.FileName, (long)handle.Offset);
        var iterator = new BlockIterator(null);
        iterator.Reset(block);
        iterator.Seek(Encoding.ASCII.GetBytes(name));
        Assert.True(iterator.IsValid);
        Assert.Equal(name, Encoding.ASCII.GetString(iterator.Key));
        mutate(table.AsSpan((int)handle.Offset + iterator.ValueOffset, iterator.Value.Length));
        TableTestSupport.RepairTrailer(table, handle);
    }

    /// <summary>Replaces the index block (the last block before the footer) with new entries.</summary>
    internal static byte[] ReplaceIndex(byte[] table, IReadOnlyList<KeyValuePair<byte[], TableBlockHandle>> entries)
    {
        TableFooter footer = WithReader(table, reader => reader.Footer);
        var builder = new BlockBuilder(TableFormat.MetaRestartInterval);
        Span<byte> encoded = stackalloc byte[TableBlockHandle.MaxEncodedLength];
        foreach (KeyValuePair<byte[], TableBlockHandle> entry in entries)
        {
            int length = entry.Value.Encode(encoded);
            builder.Add(entry.Key, encoded[..length]);
        }

        byte[] contents = builder.Finish().ToArray();
        int start = (int)footer.Index.Offset;
        byte[] result = new byte[start + contents.Length + TableFormat.BlockTrailerSize + TableFormat.FooterSize];
        table.AsSpan(0, start).CopyTo(result);
        contents.CopyTo(result.AsSpan(start));
        BlockTrailer.Write(result.AsSpan(start + contents.Length, TableFormat.BlockTrailerSize), contents, BlockCompression.None);
        new TableFooter(footer.Metaindex, new TableBlockHandle((ulong)start, (ulong)contents.Length))
            .Encode(result.AsSpan(result.Length - TableFormat.FooterSize));
        return result;
    }

    internal static List<KeyValuePair<byte[], TableBlockHandle>> IndexEntries(byte[] table) => WithReader(table, reader =>
    {
        var entries = new List<KeyValuePair<byte[], TableBlockHandle>>();
        BlockIterator iterator = reader.CreateIndexIterator();
        for (iterator.SeekToFirst(); iterator.IsValid; iterator.Next())
        {
            entries.Add(new(iterator.Key.ToArray(), TableTestSupport.Handle(iterator.Value)));
        }

        return entries;
    });

    internal static byte[] UserKey(InspectedEntry entry) => entry.Key.ToArray();

    internal static byte[] InternalKeyOf(byte[] userKey, ulong sequence, EntryType type)
    {
        byte[] key = new byte[userKey.Length + InternalKey.TrailerSize];
        InternalKey.Encode(key, userKey, sequence, type);
        return key;
    }
}
