using Stratum.Engine.Compaction;
using Stratum.Engine.IO;
using Stratum.Engine.MemTable;
using Stratum.Engine.SSTable;
using Stratum.Engine.Version;

namespace Stratum.Engine.Tests.Compaction;

public sealed class FlushJobTests
{
    private static TableBuilderOptions BuilderOptions(CompactionTestKit kit) =>
        TableBuilderOptions.From(kit.Options, CompactionTestKit.Time);

    private static Entry[] MixedEntries() =>
    [
        Entry.Put("apple", 3, "a3"),
        Entry.Put("apple", 1, "a1"),
        Entry.Delete("apple", 5),
        Entry.Put("banana", 2, "b2"),
        Entry.Delete("cherry", 4),
        Entry.Put("cherry", 6, ""),
    ];

    [Fact]
    public void Writes_every_version_and_tombstone_in_internal_order()
    {
        using var kit = new CompactionTestKit();
        Entry[] entries = MixedEntries();

        FileMetadata? meta = FlushJob.WriteLevel0Table(kit.FileSystem, kit.Directory, 7,
            CompactionTestKit.MemTable(entries), BuilderOptions(kit), CancellationToken.None);

        Assert.NotNull(meta);
        var expected = new List<Entry>(entries);
        expected.Sort(CompactionTestKit.CompareEntries);
        Assert.Equal(expected, kit.ReadTable(7));
        Assert.Equal(7UL, meta.Number);
        Assert.Equal("apple", CompactionTestKit.Text(meta.SmallestUserKey));
        Assert.Equal("cherry", CompactionTestKit.Text(meta.LargestUserKey));
        Assert.Equal(1UL, meta.SmallestSequence);
        Assert.Equal(6UL, meta.LargestSequence);
        Assert.Equal(kit.FileSystem.OpenFile(kit.PathOf(7)).Length, meta.Size);
    }

    [Fact]
    public void Output_bytes_are_deterministic()
    {
        using var first = new CompactionTestKit();
        using var second = new CompactionTestKit();

        FlushJob.WriteLevel0Table(first.FileSystem, first.Directory, 3, CompactionTestKit.MemTable(MixedEntries()),
            BuilderOptions(first), CancellationToken.None);
        FlushJob.WriteLevel0Table(second.FileSystem, second.Directory, 3, CompactionTestKit.MemTable(MixedEntries()),
            BuilderOptions(second), CancellationToken.None);

        Assert.Equal(ReadAll(first.FileSystem, first.PathOf(3)), ReadAll(second.FileSystem, second.PathOf(3)));
    }

    [Fact]
    public void Empty_table_returns_null_and_creates_no_file()
    {
        using var kit = new CompactionTestKit();
        kit.FileSystem.ClearBoundaries();

        FileMetadata? meta = FlushJob.WriteLevel0Table(kit.FileSystem, kit.Directory, 4,
            CompactionTestKit.MemTable(), BuilderOptions(kit), CancellationToken.None);

        Assert.Null(meta);
        Assert.False(kit.FileSystem.FileExists(kit.PathOf(4)));
        Assert.DoesNotContain(kit.FileSystem.Boundaries, b => b.Operation == FileSystemOperation.Create);
    }

    [Fact]
    public void Durability_order_is_write_flush_close_then_directory_sync()
    {
        using var kit = new CompactionTestKit();
        kit.FileSystem.ClearBoundaries();

        FlushJob.WriteLevel0Table(kit.FileSystem, kit.Directory, 5, CompactionTestKit.MemTable(MixedEntries()),
            BuilderOptions(kit), CancellationToken.None);

        FileSystemBoundary[] boundaries = Array.FindAll(kit.FileSystem.Boundaries, b => b.Timing == FaultTiming.After);
        Assert.Equal(FileSystemOperation.Create, boundaries[0].Operation);
        Assert.Equal(kit.PathOf(5), boundaries[0].Path);
        int flush = Array.FindIndex(boundaries, b => b.Operation == FileSystemOperation.Flush);
        int sync = Array.FindIndex(boundaries, b => b.Operation == FileSystemOperation.SyncDirectory);
        Assert.True(flush > 0 && sync > flush);
        Assert.Equal(sync, boundaries.Length - 1);
        Assert.DoesNotContain(boundaries, b => b.Operation == FileSystemOperation.Rename);
    }

    [Fact]
    public void Canceled_token_creates_nothing()
    {
        using var kit = new CompactionTestKit();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.Throws<OperationCanceledException>(() => FlushJob.WriteLevel0Table(kit.FileSystem, kit.Directory, 4,
            CompactionTestKit.MemTable(MixedEntries()), BuilderOptions(kit), cts.Token));
        Assert.False(kit.FileSystem.FileExists(kit.PathOf(4)));
    }

    [Theory]
    [InlineData(10)]
    [InlineData(5000)]
    public void Cancellation_during_the_write_leaves_an_unreferenced_unsynced_output(int entryCount)
    {
        using var kit = new CompactionTestKit();
        using var cts = new CancellationTokenSource();
        var hooks = new HookFileSystem(kit.FileSystem)
        {
            Before = (operation, _) =>
            {
                if (operation == FileSystemOperation.Write)
                {
                    cts.Cancel();
                }
            },
        };
        var entries = new Entry[entryCount];
        for (int index = 0; index < entries.Length; index++)
        {
            entries[index] = Entry.Put($"key{index:D6}", (ulong)index + 1, new string('v', 40));
        }

        kit.FileSystem.ClearBoundaries();
        Assert.Throws<OperationCanceledException>(() => FlushJob.WriteLevel0Table(hooks, kit.Directory, 4,
            CompactionTestKit.MemTable(entries), BuilderOptions(kit), cts.Token));

        Assert.True(kit.FileSystem.FileExists(kit.PathOf(4)));
        Assert.DoesNotContain(kit.FileSystem.Boundaries, b => b.Operation == FileSystemOperation.SyncDirectory);
    }

    [Fact]
    public void Validates_arguments()
    {
        using var kit = new CompactionTestKit();
        SkipListMemTable table = CompactionTestKit.MemTable();
        TableBuilderOptions options = BuilderOptions(kit);
        CancellationToken none = CancellationToken.None;

        Assert.Throws<ArgumentNullException>(() => FlushJob.WriteLevel0Table(null!, kit.Directory, 1, table, options, none));
        Assert.Throws<ArgumentException>(() => FlushJob.WriteLevel0Table(kit.FileSystem, "", 1, table, options, none));
        Assert.Throws<ArgumentNullException>(() => FlushJob.WriteLevel0Table(kit.FileSystem, kit.Directory, 1, null!, options, none));
        Assert.Throws<ArgumentNullException>(() => FlushJob.WriteLevel0Table(kit.FileSystem, kit.Directory, 1, table, null!, none));
        Assert.Throws<ArgumentOutOfRangeException>(() => FlushJob.WriteLevel0Table(kit.FileSystem, kit.Directory, 0, table, options, none));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            FlushJob.WriteLevel0Table(kit.FileSystem, kit.Directory, FileMetadata.MaxFileNumber + 1, table, options, none));
    }

    [Fact]
    public void Long_user_keys_grow_the_key_buffer()
    {
        using var kit = new CompactionTestKit();
        string longKey = new('k', 3000);

        FlushJob.WriteLevel0Table(kit.FileSystem, kit.Directory, 9,
            CompactionTestKit.MemTable(Entry.Put(longKey, 1, "x"), Entry.Put("a", 2, "y")), BuilderOptions(kit),
            CancellationToken.None);

        Assert.Equal([Entry.Put("a", 2, "y"), Entry.Put(longKey, 1, "x")], kit.ReadTable(9));
    }

    internal static byte[] ReadAll(IFileSystem fileSystem, string path)
    {
        using IRandomAccessFile file = fileSystem.OpenFile(path);
        byte[] bytes = new byte[file.Length];
        Assert.Equal(bytes.Length, file.Read(bytes, 0));
        return bytes;
    }
}
