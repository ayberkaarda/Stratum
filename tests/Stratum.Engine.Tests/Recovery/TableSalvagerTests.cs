using Stratum.Engine.IO;
using Stratum.Engine.Primitives;
using Stratum.Engine.Primitives.Comparers;
using Stratum.Engine.Recovery;
using Stratum.Engine.SSTable;
using static Stratum.Engine.Tests.Database.DatabaseTestKit;
using static Stratum.Engine.Tests.Recovery.VerificationTestKit;

namespace Stratum.Engine.Tests.Recovery;

public sealed class TableSalvagerTests
{
    private static readonly InternalKeyComparer Comparer = new(BytewiseKeyComparer.Instance);

    private static (InMemoryFileSystem FileSystem, string Path) WriteCompressedTable()
    {
        var fileSystem = new InMemoryFileSystem();
        string directory = NewPath();
        fileSystem.CreateDirectory(directory);
        string path = Path.Combine(directory, "000005.sst");
        StratumOptions options = Quiet() with { Compression = BlockCompression.Zstd, DataBlockBytes = 1024 };
        using (IRandomAccessFile file = fileSystem.CreateFile(path))
        using (var builder = new TableBuilder(file, "000005.sst", TableBuilderOptions.From(options, DateTimeOffset.UnixEpoch)))
        {
            for (int index = 0; index < 200; index++)
            {
                byte[] user = Bytes("key-" + index.ToString("D5", System.Globalization.CultureInfo.InvariantCulture));
                byte[] key = new byte[InternalKey.GetEncodedLength(user.Length)];
                InternalKey.Encode(key, user, (ulong)index + 1, EntryType.Put);
                builder.Add(key, Bytes(new string('z', 64)));
            }

            builder.Finish();
        }

        return (fileSystem, path);
    }

    private static (int Blocks, List<string> Unreadable, string? Failure) Visit(InMemoryFileSystem fileSystem, string path)
    {
        int blocks = 0;
        var unreadable = new List<string>();
        using IRandomAccessFile file = fileSystem.OpenFile(path);
        string? failure = TableSalvager.VisitDataBlocks(file, "000005.sst", Comparer, (_, _) => blocks++,
            (_, reason) => unreadable.Add(reason));
        return (blocks, unreadable, failure);
    }

    [Fact]
    public async Task Compressed_blocks_with_a_valid_trailer_but_bad_contents_are_unreadable()
    {
        (InMemoryFileSystem fileSystem, string path) = WriteCompressedTable();
        (IReadOnlyList<BlockDescription> blocks, _) = await DescribeAsync(fileSystem, path);
        BlockDescription[] data = [.. blocks.Where(block => block.Kind == BlockKind.Data)];
        Assert.True(data.Length >= 3);
        Assert.All(data, block => Assert.Equal(BlockCompression.Zstd, block.Compression));
        (int healthy, List<string> none, string? ok) = Visit(fileSystem, path);
        Assert.Null(ok);
        Assert.Empty(none);
        Assert.Equal(data.Length, healthy);

        byte[] bytes = ReadFile(fileSystem, path);
        Reseal(bytes, data[0], stored => stored.Fill(0xFF));
        Reseal(bytes, data[1], stored => stored[^3..].Fill(0x11));
        Overwrite(fileSystem, path, 0, bytes);
        (int read, List<string> unreadable, string? failure) = Visit(fileSystem, path);
        Assert.Null(failure);
        Assert.Equal(data.Length - 2, read);
        Assert.Equal(2, unreadable.Count);
        Assert.Contains("size prefix", unreadable[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Unusable_footer_or_index_ends_the_salvage()
    {
        (InMemoryFileSystem fileSystem, string path) = WriteCompressedTable();
        (IReadOnlyList<BlockDescription> blocks, _) = await DescribeAsync(fileSystem, path);
        BlockDescription index = Block(blocks, BlockKind.Index);
        byte[] original = ReadFile(fileSystem, path);
        FlipByte(fileSystem, path, (long)index.Handle.Offset + 1);
        Assert.NotNull(Visit(fileSystem, path).Failure);

        Overwrite(fileSystem, path, 0, original);
        Truncate(fileSystem, path, 40);
        Assert.Equal("the table is shorter than its footer", Visit(fileSystem, path).Failure);
    }

    private static void Reseal(byte[] file, BlockDescription block, SpanAction change)
    {
        int offset = (int)block.Handle.Offset;
        int size = (int)block.Handle.Size;
        change(file.AsSpan(offset, size));
        BlockTrailer.Write(file.AsSpan(offset + size, 5), file.AsSpan(offset, size), BlockCompression.Zstd);
    }

    private delegate void SpanAction(Span<byte> stored);
}
