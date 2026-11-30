using Stratum.Engine.IO;

namespace Stratum.Engine.Tests.IO;

public sealed class InMemoryFileSystemTests
{
    [Fact]
    public async Task Crashed_session_rejects_namespace_operations_and_shutdown_after_recovery()
    {
        using var fixture = new FileSystemFixture();
        var storage = (InMemoryFileSystem)fixture.FileSystem;
        IFileSystem session = storage.CreateCrashSession();
        string path = fixture.PathFor("000001.log");
        using IRandomAccessFile file = session.CreateFile(path);
        file.Write([1], 0);
        file.FlushToDisk();
        session.SyncDirectory(fixture.DirectoryPath);
        using IDisposable held = session.AcquireLock(fixture.DirectoryPath);
        storage.Crash();
        storage.ClearFault();
        var operations = new Action[]
        {
            () => session.CreateDirectory(fixture.DirectoryPath),
            () => session.FileExists(path),
            () => session.CreateFile(fixture.PathFor("000002.log")),
            () => session.OpenFile(path),
            () => session.RenameFile(path, fixture.PathFor("000002.log")),
            () => session.DeleteFile(path),
            () => session.ListFiles(fixture.DirectoryPath),
            () => session.SyncDirectory(fixture.DirectoryPath),
            () => session.AcquireLock(fixture.DirectoryPath),
        };
        storage.ClearBoundaries();
        foreach (Action operation in operations) { Assert.Throws<SimulatedCrashException>(operation); }
        Assert.Throws<SimulatedCrashException>(() => file.Write([2], 0));
        Assert.Throws<SimulatedCrashException>(() => file.Read(new byte[1], 0));
        Assert.Throws<SimulatedCrashException>(() => file.SetLength(0));
        Assert.Throws<SimulatedCrashException>(file.FlushToDisk);
        Assert.Throws<SimulatedCrashException>(() => file.Length);
        Assert.Empty(storage.Boundaries);
        IFileSystem recovered = storage.CreateCrashSession();
        Assert.True(recovered.FileExists(path));
        string databasePath = fixture.PathFor("database");
        StratumDb database = await StratumDb.OpenAsync(databasePath, new StratumOptions(), storage.CreateCrashSession(),
            ct: TestContext.Current.CancellationToken);
        await database.PutAsync(new byte[] { 1 }, new byte[] { 2 }, ct: TestContext.Current.CancellationToken);
        storage.Crash();
        storage.ClearFault();
        storage.ClearBoundaries();
        Exception? failure = await Record.ExceptionAsync(() => database.DisposeAsync().AsTask());
        if (failure is not null) { Assert.IsType<SimulatedCrashException>(failure.GetBaseException()); }
        Assert.Empty(storage.Boundaries);
    }

    [Fact]
    public void File_flush_does_not_persist_a_new_name()
    {
        using var fixture = new FileSystemFixture();
        var fs = (InMemoryFileSystem)fixture.FileSystem;
        string path = fixture.PathFor("000001.log");
        using IRandomAccessFile file = fs.CreateFile(path);
        file.Write([1, 2, 3], 0);
        file.FlushToDisk();
        fs.Crash();
        Assert.False(fs.FileExists(path));
        Assert.Throws<ObjectDisposedException>(() => file.Read(new byte[3], 0));
    }

    [Fact]
    public void Directory_sync_does_not_persist_file_contents()
    {
        using var fixture = new FileSystemFixture();
        var fs = (InMemoryFileSystem)fixture.FileSystem;
        string path = fixture.PathFor("000001.log");
        using IRandomAccessFile file = fs.CreateFile(path);
        file.Write([1, 2, 3], 0);
        fs.SyncDirectory(fixture.DirectoryPath);
        fs.Crash();
        using IRandomAccessFile recovered = fs.OpenFile(path);
        Assert.Equal(0, recovered.Length);
    }

    [Fact]
    public void Crash_preserves_flushed_prefix_and_discards_unsynced_overwrites_and_truncation()
    {
        using var fixture = new FileSystemFixture();
        var fs = (InMemoryFileSystem)fixture.FileSystem;
        string path = fixture.PathFor("000001.log");
        using IRandomAccessFile file = fs.CreateFile(path);
        file.Write([1, 2, 3, 4], 0);
        file.FlushToDisk();
        fs.SyncDirectory(fixture.DirectoryPath);
        file.Write([9, 9], 0);
        file.SetLength(1);
        fs.Crash();
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, ReadAll(fs, path));
        using (IRandomAccessFile reopened = fs.OpenFile(path, writable: true))
        {
            reopened.SetLength(2);
            reopened.FlushToDisk();
        }

        fs.Crash();
        Assert.Equal(new byte[] { 1, 2 }, ReadAll(fs, path));
    }

    [Fact]
    public void Unsynced_rename_and_delete_are_lost_and_synced_ones_survive()
    {
        using var fixture = new FileSystemFixture();
        var fs = (InMemoryFileSystem)fixture.FileSystem;
        string first = fixture.PathFor("000001.log");
        string second = fixture.PathFor("000002.log");
        Seed(fs, first, [1]);
        fs.SyncDirectory(fixture.DirectoryPath);
        fs.RenameFile(first, second);
        fs.Crash();
        Assert.True(fs.FileExists(first));
        Assert.False(fs.FileExists(second));
        fs.RenameFile(first, second);
        fs.SyncDirectory(fixture.DirectoryPath);
        fs.Crash();
        Assert.False(fs.FileExists(first));
        Assert.Equal(new byte[] { 1 }, ReadAll(fs, second));
        fs.DeleteFile(second);
        fs.Crash();
        Assert.True(fs.FileExists(second));
        fs.DeleteFile(second);
        fs.SyncDirectory(fixture.DirectoryPath);
        fs.Crash();
        Assert.False(fs.FileExists(second));
    }

    [Fact]
    public void Torn_write_persists_only_the_selected_prefix_of_the_last_write()
    {
        using var fixture = new FileSystemFixture();
        var fs = (InMemoryFileSystem)fixture.FileSystem;
        string first = fixture.PathFor("000001.log");
        string second = fixture.PathFor("000002.log");
        Seed(fs, first, [1, 2]);
        Seed(fs, second, [3, 4]);
        fs.SyncDirectory(fixture.DirectoryPath);
        using IRandomAccessFile earlier = fs.OpenFile(first, writable: true);
        using IRandomAccessFile last = fs.OpenFile(second, writable: true);
        earlier.Write([8, 8], 2);
        last.Write([5, 6, 7, 8], 2);
        fs.Crash(new CrashOptions(TornWriteBytes: 2));
        Assert.Equal(new byte[] { 1, 2, 8, 8 }, ReadAll(fs, first));
        Assert.Equal(new byte[] { 3, 4, 5, 6 }, ReadAll(fs, second));
    }

    [Fact]
    public void Reordered_writeback_never_loses_flushed_bytes()
    {
        using var fixture = new FileSystemFixture();
        var fs = (InMemoryFileSystem)fixture.FileSystem;
        string path = fixture.PathFor("000001.log");
        using IRandomAccessFile file = fs.CreateFile(path);
        file.Write([1, 2, 3, 4], 0);
        file.FlushToDisk();
        fs.SyncDirectory(fixture.DirectoryPath);
        file.Write([5, 6, 7, 8, 9, 10, 11, 12], 4);
        fs.Crash(new CrashOptions(PageSize: 4, Files: new Dictionary<string, FileCrashOptions> { [path] = new(Pages: new HashSet<int> { 1 }) }));
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }, ReadAll(fs, path));
    }

    [Fact]
    public void Reordering_can_persist_a_later_page_without_an_earlier_page()
    {
        using var fixture = new FileSystemFixture();
        var fs = (InMemoryFileSystem)fixture.FileSystem;
        string path = fixture.PathFor("000001.log");
        using IRandomAccessFile file = fs.CreateFile(path);
        fs.SyncDirectory(fixture.DirectoryPath);
        file.Write([1, 2, 3, 4, 5, 6, 7, 8], 0);
        fs.Crash(new CrashOptions(PageSize: 4, Files: new Dictionary<string, FileCrashOptions> { [path] = new(Pages: new HashSet<int> { 1 }) }));
        Assert.Equal(new byte[] { 0, 0, 0, 0, 5, 6, 7, 8 }, ReadAll(fs, path));
    }

    [Theory]
    [InlineData(FaultTiming.Before, false)]
    [InlineData(FaultTiming.After, false)]
    [InlineData(FaultTiming.Before, true)]
    [InlineData(FaultTiming.After, true)]
    public void Can_stop_at_each_write_boundary(object timingValue, bool crash)
    {
        var timing = (FaultTiming)timingValue;
        using var fixture = new FileSystemFixture();
        var fs = (InMemoryFileSystem)fixture.FileSystem;
        string path = fixture.PathFor("000001.log");
        using IRandomAccessFile file = fs.CreateFile(path);
        fs.SyncDirectory(fixture.DirectoryPath);
        fs.InjectFault(FileSystemOperation.Write, occurrence: 2, timing, crash, new CrashOptions(TornWriteBytes: 1));
        file.Write([1], 0);
        if (crash)
        {
            Assert.Throws<SimulatedCrashException>(() => file.Write([2, 3], 1));
            Assert.Equal(timing == FaultTiming.Before ? new byte[] { 1 } : new byte[] { 1, 2 }, ReadAll(fs, path));
        }
        else
        {
            Assert.Throws<IOException>(() => file.Write([2, 3], 1));
            Assert.Equal(timing == FaultTiming.Before ? 1 : 3, file.Length);
        }
    }

    [Theory]
    [InlineData(FileSystemOperation.Flush, FaultTiming.Before, false)]
    [InlineData(FileSystemOperation.Flush, FaultTiming.After, true)]
    [InlineData(FileSystemOperation.SyncDirectory, FaultTiming.Before, false)]
    [InlineData(FileSystemOperation.SyncDirectory, FaultTiming.After, true)]
    public void Can_crash_on_both_sides_of_sync_points(object operationValue, object timingValue, bool persisted)
    {
        var operation = (FileSystemOperation)operationValue;
        var timing = (FaultTiming)timingValue;
        using var fixture = new FileSystemFixture();
        var fs = (InMemoryFileSystem)fixture.FileSystem;
        string path = fixture.PathFor("000001.log");
        using IRandomAccessFile file = fs.CreateFile(path);
        file.Write([1], 0);
        if (operation == FileSystemOperation.Flush)
        {
            fs.SyncDirectory(fixture.DirectoryPath);
            fs.InjectFault(operation, timing: timing, crash: true);
            Assert.Throws<SimulatedCrashException>(() => file.FlushToDisk());
            Assert.Equal(persisted ? new byte[] { 1 } : [], ReadAll(fs, path));
        }
        else
        {
            file.FlushToDisk();
            fs.InjectFault(operation, timing: timing, crash: true);
            Assert.Throws<SimulatedCrashException>(() => fs.SyncDirectory(fixture.DirectoryPath));
            Assert.Equal(persisted, fs.FileExists(path));
        }
    }

    [Theory]
    [InlineData(FileSystemOperation.Write)]
    [InlineData(FileSystemOperation.Flush)]
    [InlineData(FileSystemOperation.Rename)]
    [InlineData(FileSystemOperation.SyncDirectory)]
    public void Current_crash_before_each_installation_boundary_preserves_old_pointer(object operationValue)
    {
        var operation = (FileSystemOperation)operationValue;
        using var fixture = new FileSystemFixture();
        var fs = (InMemoryFileSystem)fixture.FileSystem;
        Seed(fs, fixture.PathFor("MANIFEST-000001"), [1]);
        fs.SyncDirectory(fixture.DirectoryPath);
        CurrentFile.Replace(fs, fixture.DirectoryPath, 1, 2);
        Seed(fs, fixture.PathFor("MANIFEST-000003"), [2]);
        fs.SyncDirectory(fixture.DirectoryPath);
        fs.InjectFault(operation, crash: true);
        Assert.Throws<SimulatedCrashException>(() => CurrentFile.Replace(fs, fixture.DirectoryPath, 3, 4));
        Assert.Equal("MANIFEST-000001", CurrentFile.Read(fs, fixture.DirectoryPath));
        Assert.False(fs.FileExists(fixture.PathFor("000004.dbtmp")));
    }

    [Fact]
    public void Current_crash_after_directory_sync_preserves_new_pointer()
    {
        using var fixture = new FileSystemFixture();
        var fs = (InMemoryFileSystem)fixture.FileSystem;
        Seed(fs, fixture.PathFor("MANIFEST-000001"), [1]);
        fs.SyncDirectory(fixture.DirectoryPath);
        CurrentFile.Replace(fs, fixture.DirectoryPath, 1, 2);
        Seed(fs, fixture.PathFor("MANIFEST-000003"), [2]);
        fs.SyncDirectory(fixture.DirectoryPath);
        fs.InjectFault(FileSystemOperation.SyncDirectory, timing: FaultTiming.After, crash: true);
        Assert.Throws<SimulatedCrashException>(() => CurrentFile.Replace(fs, fixture.DirectoryPath, 3, 4));
        Assert.Equal("MANIFEST-000003", CurrentFile.Read(fs, fixture.DirectoryPath));
        Assert.False(fs.FileExists(fixture.PathFor("000004.dbtmp")));
    }

    [Theory]
    [InlineData(FileSystemOperation.Write)]
    [InlineData(FileSystemOperation.Flush)]
    [InlineData(FileSystemOperation.Rename)]
    [InlineData(FileSystemOperation.SyncDirectory)]
    public void Current_propagates_required_io_failure_without_retry(object operationValue)
    {
        var operation = (FileSystemOperation)operationValue;
        using var fixture = new FileSystemFixture();
        var fs = (InMemoryFileSystem)fixture.FileSystem;
        Seed(fs, fixture.PathFor("MANIFEST-000001"), [1]);
        fs.SyncDirectory(fixture.DirectoryPath);
        CurrentFile.Replace(fs, fixture.DirectoryPath, 1, 2);
        Seed(fs, fixture.PathFor("MANIFEST-000003"), [2]);
        fs.SyncDirectory(fixture.DirectoryPath);
        int previous = fs.Boundaries.Length;
        fs.InjectFault(operation);
        Assert.Throws<IOException>(() => CurrentFile.Replace(fs, fixture.DirectoryPath, 3, 4));
        FileSystemBoundary[] boundaries = fs.Boundaries;
        int attempts = 0;
        for (int index = previous; index < boundaries.Length; index++)
        {
            if (boundaries[index].Operation == operation && boundaries[index].Timing == FaultTiming.Before)
            {
                attempts++;
            }
        }

        Assert.Equal(1, attempts);
        fs.Crash();
        Assert.Equal("MANIFEST-000001", CurrentFile.Read(fs, fixture.DirectoryPath));
    }

    [Fact]
    public void Crash_releases_lock_and_old_disposal_cannot_release_new_lock()
    {
        using var fixture = new FileSystemFixture();
        var fs = (InMemoryFileSystem)fixture.FileSystem;
        using IDisposable old = fs.AcquireLock(fixture.DirectoryPath);
        fs.SyncDirectory(fixture.DirectoryPath);
        fs.Crash();
        using IDisposable fresh = fs.AcquireLock(fixture.DirectoryPath, readOnly: true);
        old.Dispose();
        Assert.Throws<DatabaseLockedException>(() => fs.AcquireLock(fixture.DirectoryPath));
    }

    [Fact]
    public void Failed_open_and_lock_do_not_leak_handles()
    {
        using var fixture = new FileSystemFixture();
        var fs = (InMemoryFileSystem)fixture.FileSystem;
        fs.InjectFault(FileSystemOperation.Lock, timing: FaultTiming.After);
        Assert.Throws<IOException>(() => fs.AcquireLock(fixture.DirectoryPath));
        using IDisposable held = fs.AcquireLock(fixture.DirectoryPath);
        string path = fixture.PathFor("000001.log");
        fs.InjectFault(FileSystemOperation.Create, timing: FaultTiming.After);
        Assert.Throws<IOException>(() => fs.CreateFile(path));
        using (IRandomAccessFile reopened = fs.OpenFile(path, writable: true))
        {
            reopened.FlushToDisk();
        }

        fs.InjectFault(FileSystemOperation.Open, timing: FaultTiming.After);
        Assert.Throws<IOException>(() => fs.OpenFile(path));
        using IRandomAccessFile writer = fs.OpenFile(path, writable: true);
        writer.Write([1], 0);
    }

    [Fact]
    public void Boundary_history_records_order_and_fault_can_be_cleared()
    {
        using var fixture = new FileSystemFixture();
        var fs = (InMemoryFileSystem)fixture.FileSystem;
        fs.InjectFault(FileSystemOperation.Create);
        fs.ClearFault();
        using IRandomAccessFile file = fs.CreateFile(fixture.PathFor("000001.log"));
        file.Write([1], 0);
        file.FlushToDisk();
        fs.SyncDirectory(fixture.DirectoryPath);
        FileSystemBoundary[] boundaries = fs.Boundaries;
        Assert.Equal(new FileSystemBoundary(FileSystemOperation.SyncDirectory, FaultTiming.Before, fixture.DirectoryPath), boundaries[^2]);
        Assert.Equal(new FileSystemBoundary(FileSystemOperation.SyncDirectory, FaultTiming.After, fixture.DirectoryPath), boundaries[^1]);
        Assert.Throws<ArgumentOutOfRangeException>(() => fs.InjectFault(FileSystemOperation.Write, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => fs.Crash(new CrashOptions(PageSize: 0)));
    }

    private static void Seed(InMemoryFileSystem fs, string path, ReadOnlySpan<byte> contents)
    {
        using IRandomAccessFile file = fs.CreateFile(path);
        file.Write(contents, 0);
        file.FlushToDisk();
    }

    private static byte[] ReadAll(InMemoryFileSystem fs, string path)
    {
        using IRandomAccessFile file = fs.OpenFile(path);
        byte[] bytes = new byte[checked((int)file.Length)];
        Assert.Equal(bytes.Length, file.Read(bytes, 0));
        return bytes;
    }
}
