using Stratum.Engine.Cache;
using Stratum.Engine.Diagnostics;
using Stratum.Engine.IO;
using Stratum.Engine.Primitives.Comparers;
using Stratum.Engine.Read;
using Stratum.Engine.SSTable;
using Stratum.Engine.Version;

namespace Stratum.Engine.Tests.Version;

public sealed class ObsoleteFileCollectorTests
{
    private static string FilePath(string name) => Path.Combine(VersionSetTests.DirectoryName, name);
    private static void Create(InMemoryFileSystem fs, string name)
    {
        using IRandomAccessFile file = fs.CreateFile(FilePath(name));
        file.Write(new byte[] { 1, 2, 3 }, 0); file.FlushToDisk();
        fs.SyncDirectory(VersionSetTests.DirectoryName);
    }

    [Fact]
    public async Task CollectorHonorsVersionsPendingOutputsAndRecognizedNames()
    {
        var fs = new InMemoryFileSystem(); using VersionSet versions = VersionSetTests.Running(fs);
        using var cache = new TableCache(fs, VersionSetTests.DirectoryName, 10, InternalKeyComparer.Bytewise, null, null);
        var events = new EventSink();
        ulong table = versions.AllocatePendingFileNumber(); Create(fs, DatabaseFileNames.Table((long)table));
        var add = new VersionEdit(); add.AddNewFile(0, VersionTestKeys.File(table, "a", "z"));
        versions.LogAndApply(add, null); versions.ReleasePendingFileNumber(table);
        ReadView pinned = versions.AcquireView();
        var delete = new VersionEdit(); delete.AddDeletedFile(0, table); versions.LogAndApply(delete, null);
        ulong pending = versions.AllocatePendingFileNumber(); Create(fs, DatabaseFileNames.Table((long)pending));
        ulong temporary = versions.AllocatePendingFileNumber(); Create(fs, DatabaseFileNames.Temporary((long)temporary));
        ulong oldManifest = versions.ManifestNumber;
        versions.WriteSnapshotManifest();
        Create(fs, "000001.log"); Create(fs, "000099.log"); Create(fs, "000090.sst");
        Create(fs, "000091.dbtmp"); Create(fs, "LOCK"); Create(fs, "notes.txt");
        MemTableSegment old = versions.CurrentView.Active;
        versions.InstallActiveMemTable(VersionSetTests.Segment(versions.AllocateFileNumber()));
        versions.LogAndApply(new VersionEdit(), old);
        var collector = new ObsoleteFileCollector(fs, VersionSetTests.DirectoryName, versions, cache, events, TimeProvider.System);
        collector.CollectNow();
        Assert.True(fs.FileExists(FilePath(DatabaseFileNames.Table((long)table))));
        Assert.True(fs.FileExists(FilePath(DatabaseFileNames.Table((long)pending))));
        Assert.True(fs.FileExists(FilePath(DatabaseFileNames.Temporary((long)temporary))));
        Assert.True(fs.FileExists(FilePath("000099.log")));
        Assert.True(fs.FileExists(FilePath("LOCK"))); Assert.True(fs.FileExists(FilePath("CURRENT")));
        Assert.True(fs.FileExists(FilePath("notes.txt")));
        Assert.False(fs.FileExists(FilePath("000001.log"))); Assert.False(fs.FileExists(FilePath("000090.sst")));
        Assert.False(fs.FileExists(FilePath("000091.dbtmp")));
        Assert.False(fs.FileExists(FilePath(DatabaseFileNames.Manifest((long)oldManifest))));
        pinned.Release(); versions.ReleasePendingFileNumber(pending); versions.ReleasePendingFileNumber(temporary);
        collector.CollectNow();
        Assert.False(fs.FileExists(FilePath(DatabaseFileNames.Table((long)table))));
        Assert.False(fs.FileExists(FilePath(DatabaseFileNames.Table((long)pending))));
        Assert.False(fs.FileExists(FilePath(DatabaseFileNames.Temporary((long)temporary))));
        Assert.Empty(events.Errors);
        for (int i = 0; i < 50; i++) { collector.Schedule(); }
        await collector.DisposeAsync(); collector.Schedule(); collector.CollectNow();
        await collector.DisposeAsync();
    }

    [Theory]
    [InlineData((int)FileSystemOperation.Delete)]
    [InlineData((int)FileSystemOperation.List)]
    [InlineData((int)FileSystemOperation.SyncDirectory)]
    public async Task FailurePublishesEventAndRetriesUsingTimeProvider(int operation)
    {
        var fs = new InMemoryFileSystem(); using VersionSet versions = VersionSetTests.Running(fs);
        using var cache = new TableCache(fs, VersionSetTests.DirectoryName, 0, InternalKeyComparer.Bytewise, null, null);
        var events = new EventSink(); using var time = new ManualTimeProvider();
        var collector = new ObsoleteFileCollector(fs, VersionSetTests.DirectoryName, versions, cache, events, time);
        Create(fs, "000090.sst");
        fs.InjectFault((FileSystemOperation)operation);
        collector.CollectNow();
        Assert.Single(events.Errors); Assert.Null(versions.Failure);
        Assert.Equal("file-deletion", events.Errors[0].Operation); Assert.Equal("Io", events.Errors[0].Code);
        Assert.Equal(TimeSpan.FromMilliseconds(100), time.Timer.Due);
        if ((FileSystemOperation)operation == FileSystemOperation.Delete)
        {
            fs.InjectFault(FileSystemOperation.Delete); collector.CollectNow();
            Assert.Equal(TimeSpan.FromMilliseconds(200), time.Timer.Due);
            for (int i = 0; i < 10; i++) { fs.InjectFault(FileSystemOperation.Delete); collector.CollectNow(); }
            Assert.Equal(TimeSpan.FromSeconds(30), time.Timer.Due);
        }
        time.Timer.Fire();
        await collector.DisposeAsync();
        // Disposal may cancel a queued pass; a new collector completes the remaining cleanup.
        await using var final = new ObsoleteFileCollector(fs, VersionSetTests.DirectoryName, versions, cache, events, time);
        final.CollectNow(); Assert.False(fs.FileExists(FilePath("000090.sst")));
    }

    [Fact]
    public async Task CacheEvictionPrecedesDeletionAndLeasedReaderRemainsUsable()
    {
        var fs = new InMemoryFileSystem(); using VersionSet versions = VersionSetTests.Running(fs);
        const ulong Number = 90;
        string name = DatabaseFileNames.Table((long)Number);
        var options = new TableBuilderOptions(InternalKeyComparer.Bytewise, 4096, 10, null, 0,
            BlockCompression.None, 1, DateTimeOffset.UnixEpoch);
        using (IRandomAccessFile file = fs.CreateFile(FilePath(name)))
        {
            using var builder = new TableBuilder(file, name, options);
            builder.Add(VersionTestKeys.Key("apple"), "value"u8); builder.Finish();
        }
        fs.SyncDirectory(VersionSetTests.DirectoryName);
        using var cache = new TableCache(fs, VersionSetTests.DirectoryName, 10, InternalKeyComparer.Bytewise, null, null);
        using TableCacheLease lease = cache.Borrow(Number);
        Assert.Equal(1, cache.EntryCount);
        var events = new EventSink(); using var time = new ManualTimeProvider();
        await using var collector = new ObsoleteFileCollector(fs, VersionSetTests.DirectoryName, versions, cache, events, time);
        bool checkedOrder = false;
        fs.InjectFault(FileSystemOperation.Delete, pathPredicate: path =>
        {
            if (Path.GetFileName(path) != name) { return false; }
            Assert.Equal(0, cache.EntryCount); checkedOrder = true; return true;
        });
        collector.CollectNow();
        Assert.True(checkedOrder); Assert.Single(events.Errors);
        collector.CollectNow(); Assert.False(fs.FileExists(FilePath(name)));
        var destination = new System.Buffers.ArrayBufferWriter<byte>();
        Assert.Equal(TableLookupResult.Found, lease.Reader.Get("apple"u8, 10, destination, fillCache: false));
        Assert.Equal("value"u8.ToArray(), destination.WrittenSpan.ToArray());
    }

    [Fact]
    public async Task FailedManifestSyncPreservesUncertainOutputsAcrossReopen()
    {
        var fs = new InMemoryFileSystem();
        using VersionSet versions = VersionSetTests.Running(fs);
        using var cache = new TableCache(fs, VersionSetTests.DirectoryName, 10, InternalKeyComparer.Bytewise, null, null);
        await using var collector = new ObsoleteFileCollector(fs, VersionSetTests.DirectoryName, versions, cache, new EventSink(), TimeProvider.System);
        ulong table = versions.AllocatePendingFileNumber();
        string name = DatabaseFileNames.Table((long)table);
        Create(fs, name);
        var add = new VersionEdit(); add.AddNewFile(0, VersionTestKeys.File(table, "a", "z"));
        fs.InjectFault(FileSystemOperation.Flush, 1, FaultTiming.After);
        Assert.ThrowsAny<IOException>(() => versions.LogAndApply(add, null));
        fs.ClearFault();
        Create(fs, "000090.dbtmp");
        versions.ReleasePendingFileNumber(table);
        collector.CollectNow();
        collector.Schedule();
        await collector.DisposeAsync();
        Assert.True(fs.FileExists(FilePath("000090.dbtmp")));
        Assert.True(fs.FileExists(FilePath(name)));
        versions.Dispose();
        fs.Crash();
        using var recovered = VersionSet.Recover(fs, VersionSetTests.DirectoryName, new StratumOptions());
        Assert.True(recovered.CurrentVersion.ContainsFile(0, table));
        Assert.True(fs.FileExists(FilePath(name)));
    }

    [Fact]
    public async Task RecoveryRetainsWalUntilSnapshotAndCurrentAreDurable()
    {
        var fs = new InMemoryFileSystem();
        ulong wal;
        using (VersionSet initial = VersionSetTests.Running(fs)) { wal = initial.LogNumber; }
        string name = DatabaseFileNames.Log((long)wal);
        Create(fs, name);
        using var versions = VersionSet.Recover(fs, VersionSetTests.DirectoryName, new StratumOptions());
        using var cache = new TableCache(fs, VersionSetTests.DirectoryName, 10, InternalKeyComparer.Bytewise, null, null);
        await using var collector = new ObsoleteFileCollector(fs, VersionSetTests.DirectoryName, versions, cache, new EventSink(), TimeProvider.System);
        ulong next = versions.AllocateFileNumber();
        versions.ApplyRecovered(new VersionEdit { LogNumber = next });
        Assert.Equal(wal, versions.LogNumber);
        collector.CollectNow();
        Assert.True(fs.FileExists(FilePath(name)));
        using (var durable = VersionSet.Recover(fs, VersionSetTests.DirectoryName, new StratumOptions()))
        { Assert.Equal(wal, durable.LogNumber); }
        versions.WriteSnapshotManifest();
        Assert.Equal(next, versions.LogNumber);
        collector.CollectNow();
        Assert.False(fs.FileExists(FilePath(name)));
    }

    [Fact]
    public async Task WalAtDurableLogNumberIsNeverObsolete()
    {
        var fs = new InMemoryFileSystem(); using VersionSet versions = VersionSetTests.Running(fs);
        string name = DatabaseFileNames.Log((long)versions.LogNumber);
        Create(fs, name);
        using var cache = new TableCache(fs, VersionSetTests.DirectoryName, 10, InternalKeyComparer.Bytewise, null, null);
        await using var collector = new ObsoleteFileCollector(fs, VersionSetTests.DirectoryName, versions, cache, new EventSink(), TimeProvider.System);
        collector.CollectNow();
        Assert.False(versions.IsObsolete(DatabaseFileKind.Log, versions.LogNumber));
        Assert.True(fs.FileExists(FilePath(name)));
    }

    [Fact]
    public async Task LastVersionPinReleaseSchedulesCollectionWithoutExplicitPass()
    {
        var fs = new InMemoryFileSystem(); using VersionSet versions = VersionSetTests.Running(fs);
        ulong table = versions.AllocateFileNumber(); string name = DatabaseFileNames.Table((long)table);
        Create(fs, name);
        var add = new VersionEdit(); add.AddNewFile(0, VersionTestKeys.File(table, "a", "z"));
        versions.LogAndApply(add, null);
        ReadView pinned = versions.AcquireView();
        var remove = new VersionEdit(); remove.AddDeletedFile(0, table); versions.LogAndApply(remove, null);
        using var cache = new TableCache(fs, VersionSetTests.DirectoryName, 10, InternalKeyComparer.Bytewise, null, null);
        using var time = new ManualTimeProvider();
        await using var collector = new ObsoleteFileCollector(fs, VersionSetTests.DirectoryName, versions, cache, new EventSink(), time);
        Assert.Equal(1, time.CreatedTimers);
        Assert.Equal(Timeout.InfiniteTimeSpan, time.Timer.Due);
        var collected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fs.InjectFault(FileSystemOperation.SyncDirectory, pathPredicate: _ =>
        {
            if (!fs.FileExists(FilePath(name))) { collected.TrySetResult(); }
            return false;
        });
        Assert.True(fs.FileExists(FilePath(name)));
        pinned.Release();
        await collected.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.False(fs.FileExists(FilePath(name)));
    }

    private sealed class EventSink : IEngineEventSink
    {
        public List<ErrorEventData> Errors { get; } = [];
        public void Publish(EngineEventKind kind, JobEventData? job = null, StallEventData? stall = null,
            WalRollEventData? walRoll = null, ErrorEventData? error = null)
        {
            Assert.Equal(EngineEventKind.BackgroundError, kind);
            lock (Errors) { Errors.Add(Assert.IsType<ErrorEventData>(error)); }
        }
    }

    private sealed class ManualTimeProvider : TimeProvider, IDisposable
    {
        private ManualTimer? _timer;
        public int CreatedTimers { get; private set; }
        public ManualTimer Timer => _timer ?? throw new InvalidOperationException("No timer has been created.");
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        { CreatedTimers++; _timer = new ManualTimer(callback, state); _timer.Change(dueTime, period); return _timer; }
        public void Dispose() => _timer?.Dispose();
    }

    private sealed class ManualTimer(TimerCallback callback, object? state) : ITimer
    {
        public TimeSpan Due { get; private set; }
        public bool Change(TimeSpan dueTime, TimeSpan period) { Due = dueTime; return true; }
        public void Fire() => callback(state);
        public void Dispose() => Due = Timeout.InfiniteTimeSpan;
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}
