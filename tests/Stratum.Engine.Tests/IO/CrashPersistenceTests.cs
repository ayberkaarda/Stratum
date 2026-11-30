using Stratum.Engine.IO;

namespace Stratum.Engine.Tests.IO;

public sealed class CrashPersistenceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Nested_directory_creation_keeps_after_fault_on_selected_scope(bool filterPath)
    {
        using var fixture = new FileSystemFixture();
        var fs = (InMemoryFileSystem)fixture.FileSystem;
        string target = fixture.PathFor(Path.Combine("parent", "child"));
        fs.InjectFault(FileSystemOperation.CreateDirectory, timing: FaultTiming.After, crash: true,
            pathPredicate: filterPath ? path => path == target : null);

        Assert.Throws<SimulatedCrashException>(() => fs.CreateDirectory(target));

        Assert.Empty(fs.ListFiles(target));
        Assert.Contains(new FileSystemBoundary(FileSystemOperation.CreateDirectory, FaultTiming.After, target), fs.Boundaries);
    }

    [Fact]
    public void Nested_directory_occurrence_selects_the_parent_scope()
    {
        using var fixture = new FileSystemFixture();
        var fs = (InMemoryFileSystem)fixture.FileSystem;
        string parent = fixture.PathFor("parent");
        string target = Path.Combine(parent, "child");
        fs.InjectFault(FileSystemOperation.CreateDirectory, occurrence: 2, timing: FaultTiming.After, crash: true);

        Assert.Throws<SimulatedCrashException>(() => fs.CreateDirectory(target));

        Assert.Empty(fs.ListFiles(parent));
        Assert.Throws<DirectoryNotFoundException>(() => fs.ListFiles(target));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Failed_flush_discards_only_the_open_node_after_namespace_changes(bool replace, bool after)
    {
        using var fixture = new FileSystemFixture();
        var fs = (InMemoryFileSystem)fixture.FileSystem;
        string path = fixture.PathFor("000001.log");
        using IRandomAccessFile original = fs.CreateFile(path);
        original.Write([1], 0);
        original.FlushToDisk();
        original.Write([3], 1);
        using IRandomAccessFile replacement = fs.CreateFile(fixture.PathFor("000002.log"));
        replacement.Write([2], 0);
        if (replace)
        {
            fs.RenameFile(fixture.PathFor("000002.log"), path, replace: true);
        }
        else
        {
            fs.DeleteFile(path);
        }

        fs.InjectFault(FileSystemOperation.Flush, timing: after ? FaultTiming.After : FaultTiming.Before,
            discardUnsyncedOnFlushFailure: true);
        IOException failure = Assert.Throws<IOException>(original.FlushToDisk);
        Assert.Equal("Injected storage failure.", failure.Message);
        byte[] bytes = new byte[2];
        Assert.Equal(after ? 2 : 1, original.Read(bytes, 0));
        Assert.Equal(after ? new byte[] { 1, 3 } : new byte[] { 1, 0 }, bytes);
        Assert.Equal(1, replacement.Read(bytes, 0));
        Assert.Equal(2, bytes[0]);
        original.FlushToDisk();
        Assert.Equal(after ? 2 : 1, original.Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Write_through_rename_commits_prior_namespace_changes_in_order(bool selectPending)
    {
        var fs = new InMemoryFileSystem { WriteThroughRenames = true };
        string directory = Path.Combine(Path.GetTempPath(), "stratum-rename-" + Guid.NewGuid().ToString("N"));
        fs.CreateDirectory(directory);
        string current = Path.Combine(directory, "CURRENT");
        string temporary = Path.Combine(directory, "000004.dbtmp");
        string obsolete = Path.Combine(directory, "000001.log");
        using (IRandomAccessFile file = fs.CreateFile(current)) { file.Write([1], 0); file.FlushToDisk(); }
        using (IRandomAccessFile file = fs.CreateFile(obsolete)) { file.FlushToDisk(); }
        fs.SyncDirectory(directory);
        using (IRandomAccessFile file = fs.CreateFile(temporary)) { file.Write([2], 0); file.FlushToDisk(); }
        fs.DeleteFile(obsolete);
        fs.RenameFile(temporary, current, replace: true);
        fs.Crash(new CrashOptions(DirectoryOperations: new Dictionary<string, IReadOnlySet<int>>
        {
            [directory] = selectPending ? new HashSet<int> { 0, 1 } : new HashSet<int>(),
        }));

        Assert.Equal(new byte[] { 2 }, ReadAll(fs, current));
        Assert.False(fs.FileExists(temporary));
        Assert.False(fs.FileExists(obsolete));
    }

    [Fact]
    public void Consecutive_seeds_cover_all_three_page_subsets()
    {
        var subsets = new HashSet<int>();
        for (int seed = 0; seed < 32; seed++)
        {
            using var fixture = new FileSystemFixture();
            var fs = (InMemoryFileSystem)fixture.FileSystem;
            string path = fixture.PathFor("000001.log");
            using IRandomAccessFile file = fs.CreateFile(path);
            file.Write([0, 0, 0], 0);
            file.FlushToDisk();
            fs.SyncDirectory(fixture.DirectoryPath);
            file.Write([1, 2, 4], 0);
            fs.Crash(new CrashOptions(ReorderUnsyncedPages: true, PageSize: 1, Seed: seed));
            byte[] recovered = ReadAll(fs, path);
            subsets.Add(recovered[0] | recovered[1] | recovered[2]);
        }

        Assert.Equal(8, subsets.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Memory_replacement_preserves_open_readers(bool inspection)
    {
        using var fixture = new FileSystemFixture();
        PhysicalFileSystemTests.AssertCurrentReplacement(fixture, inspection);
    }

    [Fact]
    public void Per_file_prefix_and_torn_write_survive_later_manifest_flush()
    {
        using var fixture = new FileSystemFixture();
        var fs = (InMemoryFileSystem)fixture.FileSystem;
        string wal = fixture.PathFor("000001.log");
        using IRandomAccessFile file = fs.CreateFile(wal);
        file.Write([1, 1, 1, 1], 0);
        file.Write([2, 2, 2, 2], 4);
        using IRandomAccessFile manifest = fs.CreateFile(fixture.PathFor("MANIFEST-000002"));
        manifest.Write([3], 0);
        manifest.FlushToDisk();
        fs.SyncDirectory(fixture.DirectoryPath);
        fs.Crash(new CrashOptions(Files: new Dictionary<string, FileCrashOptions>
        {
            [wal] = new(PersistedWrites: 1, TornWriteBytes: 2),
        }));
        Assert.Equal(new byte[] { 1, 1, 1, 1, 2, 2 }, ReadAll(fs, wal));
    }

    [Fact]
    public void Prefix_replays_truncation_before_zero_filled_torn_extent()
    {
        using var fixture = new FileSystemFixture();
        var fs = (InMemoryFileSystem)fixture.FileSystem;
        string path = fixture.PathFor("000001.log");
        using IRandomAccessFile file = fs.CreateFile(path);
        file.Write([1, 2, 3, 4], 0);
        file.FlushToDisk();
        fs.SyncDirectory(fixture.DirectoryPath);
        file.SetLength(1);
        file.Write([8, 9, 10], 2);
        fs.Crash(new CrashOptions(Files: new Dictionary<string, FileCrashOptions>
        {
            [path] = new(PersistedWrites: 1, TornWriteBytes: 1, ZeroFillExtent: true),
        }));
        Assert.Equal(new byte[] { 1, 0, 8, 0, 0 }, ReadAll(fs, path));
    }

    [Fact]
    public void Page_masks_select_any_subset_and_only_targeted_files()
    {
        using var fixture = new FileSystemFixture();
        var fs = (InMemoryFileSystem)fixture.FileSystem;
        string path = fixture.PathFor("000001.log");
        string other = fixture.PathFor("000002.log");
        using IRandomAccessFile file = fs.CreateFile(path);
        using IRandomAccessFile second = fs.CreateFile(other);
        fs.SyncDirectory(fixture.DirectoryPath);
        file.Write([1, 1, 2, 2, 3, 3], 0);
        second.Write([4, 4], 0);
        fs.Crash(new CrashOptions(PageSize: 2, Files: new Dictionary<string, FileCrashOptions>
        {
            [path] = new(Pages: new HashSet<int> { 0, 2 }),
        }));
        Assert.Equal(new byte[] { 1, 1, 0, 0, 3, 3 }, ReadAll(fs, path));
        Assert.Empty(ReadAll(fs, other));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Individual_namespace_operations_can_survive_or_be_lost(bool persistRename)
    {
        using var fixture = new FileSystemFixture();
        var fs = (InMemoryFileSystem)fixture.FileSystem;
        string old = fixture.PathFor("000001.log");
        string fresh = fixture.PathFor("CURRENT");
        using (IRandomAccessFile file = fs.CreateFile(old)) { file.FlushToDisk(); }
        fs.SyncDirectory(fixture.DirectoryPath);
        fs.RenameFile(old, fresh, replace: true);
        fs.DeleteFile(fresh);
        fs.Crash(new CrashOptions(DirectoryOperations: new Dictionary<string, IReadOnlySet<int>>
        {
            [fixture.DirectoryPath] = persistRename ? new HashSet<int> { 0 } : new HashSet<int> { 1 },
        }));
        Assert.Equal(persistRename, fs.FileExists(fresh));
        Assert.Equal(!persistRename, fs.FileExists(old));
    }

    [Fact]
    public void Windows_mode_persists_write_through_rename_immediately()
    {
        var fs = new InMemoryFileSystem { WriteThroughRenames = true };
        string directory = Path.Combine(Path.GetTempPath(), "stratum-rename-" + Guid.NewGuid().ToString("N"));
        fs.CreateDirectory(directory);
        string first = Path.Combine(directory, "000001.dbtmp");
        string current = Path.Combine(directory, "CURRENT");
        using (IRandomAccessFile file = fs.CreateFile(first)) { file.Write([7], 0); file.FlushToDisk(); }
        fs.RenameFile(first, current, replace: true);
        fs.Crash();
        Assert.Equal(new byte[] { 7 }, ReadAll(fs, current));
        Assert.False(fs.FileExists(first));
    }

    [Fact]
    public void Seeded_writeback_is_repeatable_and_varies_between_seeds()
    {
        byte[] first = Recover(17);
        Assert.Equal(first, Recover(17));
        Assert.NotEqual(first, Recover(29));

        static byte[] Recover(int seed)
        {
            using var fixture = new FileSystemFixture();
            var fs = (InMemoryFileSystem)fixture.FileSystem;
            string path = fixture.PathFor("000001.log");
            using IRandomAccessFile file = fs.CreateFile(path);
            fs.SyncDirectory(fixture.DirectoryPath);
            file.Write(Enumerable.Range(1, 64).Select(value => (byte)value).ToArray(), 0);
            fs.Crash(new CrashOptions(ReorderUnsyncedPages: true, PageSize: 2, Seed: seed));
            return ReadAll(fs, path);
        }
    }

    [Fact]
    public void Faults_match_paths_and_failed_after_operations_disarm_them()
    {
        using var fixture = new FileSystemFixture();
        var fs = (InMemoryFileSystem)fixture.FileSystem;
        string first = fixture.PathFor("000001.log");
        string second = fixture.PathFor("000002.log");
        fs.InjectFault(FileSystemOperation.Create, pathPredicate: path => path == second);
        using IRandomAccessFile file = fs.CreateFile(first);
        Assert.Throws<IOException>(() => fs.CreateFile(second));
        fs.InjectFault(FileSystemOperation.Create, timing: FaultTiming.After, crash: true);
        Assert.Throws<IOException>(() => fs.CreateFile(first));
        using IRandomAccessFile next = fs.CreateFile(second);
        Assert.Contains(new FileSystemBoundary(FileSystemOperation.Create, FaultTiming.After, second), fs.Boundaries);
        fs.ClearBoundaries();
        Assert.Empty(fs.Boundaries);
    }

    [Fact]
    public void Failed_flush_can_discard_dirty_bytes_before_an_incorrect_retry()
    {
        using var fixture = new FileSystemFixture();
        var fs = (InMemoryFileSystem)fixture.FileSystem;
        string path = fixture.PathFor("000001.log");
        using IRandomAccessFile file = fs.CreateFile(path);
        file.Write([1], 0);
        file.FlushToDisk();
        fs.SyncDirectory(fixture.DirectoryPath);
        file.Write([2], 1);
        fs.InjectFault(FileSystemOperation.Flush, discardUnsyncedOnFlushFailure: true);
        Assert.Throws<IOException>(file.FlushToDisk);
        file.FlushToDisk();
        fs.Crash();
        Assert.Equal(new byte[] { 1 }, ReadAll(fs, path));
    }

    [Fact]
    public void Closed_unlinked_nodes_are_pruned_after_the_directory_sync()
    {
        using var fixture = new FileSystemFixture();
        var fs = (InMemoryFileSystem)fixture.FileSystem;
        string path = fixture.PathFor("000001.log");
        using (IRandomAccessFile file = fs.CreateFile(path)) { file.Write([1], 0); }
        fs.DeleteFile(path);
        fs.SyncDirectory(fixture.DirectoryPath);
        Assert.Equal(0, fs.NodeCount);
    }

    [Fact]
    public void Crash_before_parent_sync_loses_new_directory()
    {
        using var fixture = new FileSystemFixture();
        var fs = (InMemoryFileSystem)fixture.FileSystem;
        string child = fixture.PathFor("child");
        fs.InjectFault(FileSystemOperation.SyncDirectory, crash: true, pathPredicate: path => path == fixture.DirectoryPath);
        Assert.Throws<SimulatedCrashException>(() => fs.CreateDirectory(child));
        Assert.Throws<DirectoryNotFoundException>(() => fs.ListFiles(child));
        fs.CreateDirectory(child);
        fs.Crash();
        Assert.Empty(fs.ListFiles(child));
    }

    [Fact]
    public void Namespace_creation_and_deletion_are_individually_selectable()
    {
        using var fixture = new FileSystemFixture();
        var fs = (InMemoryFileSystem)fixture.FileSystem;
        string old = fixture.PathFor("000001.log");
        string fresh = fixture.PathFor("000002.log");
        using (IRandomAccessFile file = fs.CreateFile(old)) { file.FlushToDisk(); }
        fs.SyncDirectory(fixture.DirectoryPath);
        using (IRandomAccessFile file = fs.CreateFile(fresh)) { file.Write([2], 0); file.FlushToDisk(); }
        fs.DeleteFile(old);
        fs.Crash(new CrashOptions(DirectoryOperations: new Dictionary<string, IReadOnlySet<int>>
        {
            [fixture.DirectoryPath] = new HashSet<int> { 0, 1 },
        }));
        Assert.False(fs.FileExists(old));
        Assert.Equal(new byte[] { 2 }, ReadAll(fs, fresh));
    }

    [Fact]
    public void Seeded_namespace_writeback_is_repeatable()
    {
        string[] first = Recover(7);
        Assert.Equal(first, Recover(7));
        Assert.NotEqual(first, Recover(13));

        static string[] Recover(int seed)
        {
            using var fixture = new FileSystemFixture();
            var fs = (InMemoryFileSystem)fixture.FileSystem;
            for (int index = 1; index <= 16; index++)
            {
                using IRandomAccessFile file = fs.CreateFile(fixture.PathFor(DatabaseFileNames.Log(index)));
                file.Write([(byte)index], 0);
                file.FlushToDisk();
            }

            fs.Crash(new CrashOptions(ReorderDirectoryOperations: true, Seed: seed));
            return fs.ListFiles(fixture.DirectoryPath).Select(path => Path.GetFileName(path)).ToArray();
        }
    }

    [Fact]
    public void Global_data_damage_can_target_one_file()
    {
        using var fixture = new FileSystemFixture();
        var fs = (InMemoryFileSystem)fixture.FileSystem;
        string first = fixture.PathFor("000001.log");
        string second = fixture.PathFor("000002.log");
        using IRandomAccessFile file = fs.CreateFile(first);
        using IRandomAccessFile other = fs.CreateFile(second);
        fs.SyncDirectory(fixture.DirectoryPath);
        file.Write([1, 2, 3], 0);
        other.Write([4, 5, 6], 0);
        fs.Crash(new CrashOptions(TornWriteBytes: 2, TargetPath: first));
        Assert.Equal(new byte[] { 1, 2 }, ReadAll(fs, first));
        Assert.Empty(ReadAll(fs, second));
    }

    private static byte[] ReadAll(InMemoryFileSystem fs, string path)
    {
        using IRandomAccessFile file = fs.OpenFile(path);
        byte[] bytes = new byte[checked((int)file.Length)];
        Assert.Equal(bytes.Length, file.Read(bytes, 0));
        return bytes;
    }
}
