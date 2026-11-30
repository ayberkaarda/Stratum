using Stratum.Engine.IO;
using Stratum.Engine.MemTable;
using Stratum.Engine.Primitives.Comparers;
using Stratum.Engine.Read;
using Stratum.Engine.Recovery;
using Stratum.Engine.Tests.Compaction;
using Stratum.Engine.Tests.Database;
using Stratum.Engine.Version;
using Stratum.Engine.Wal;
using Stratum.Engine.Write;
using static Stratum.Engine.Tests.Database.DatabaseTestKit;

namespace Stratum.Engine.Tests.Write;

public sealed class WalBoundaryTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Sync_boundary_syncs_the_active_segment_through_its_appended_length_without_rotating()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        StratumDb db = await OpenAsync(fileSystem, path, new StratumOptions { SyncMode = SyncMode.None });
        await using var crashed = new CrashedDatabase(db);
        await PutAsync(db, "a", "1");
        await PutAsync(db, "b", "2");
        ulong active = db.DescribeCurrentVersion().LiveWalNumbers[^1];

        fileSystem.ClearBoundaries();
        WalBoundary boundary = await db.Writer!.SyncBoundaryAsync(Token);
        Assert.Equal(active, boundary.WalNumber);
        Assert.Equal(ReadFile(fileSystem, LogPath(path, (long)active)).Length, boundary.Length);
        Assert.True(HasBoundary(fileSystem, FileSystemOperation.Flush, LogPath(path, (long)active)));
        Assert.Equal(active, Assert.Single(db.DescribeCurrentVersion().LiveWalNumbers));

        // Nothing appended since: the same boundary, without another sync.
        fileSystem.ClearBoundaries();
        Assert.Equal(boundary, await db.Writer.SyncBoundaryAsync(Token));
        Assert.DoesNotContain(fileSystem.Boundaries, item => item.Operation == FileSystemOperation.Flush);

        fileSystem.Crash();
        await crashed.DisposeAsync();
        await using StratumDb reopened = await OpenAsync(fileSystem, path);
        Assert.Equal("1", Get(reopened, "a"));
        Assert.Equal("2", Get(reopened, "b"));
    }

    [Fact]
    public async Task Every_write_acknowledged_before_the_call_lies_in_complete_records_below_the_boundary()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        await using StratumDb db = await OpenAsync(fileSystem, path, new StratumOptions { SyncMode = SyncMode.None });
        using var stop = new CancellationTokenSource();
        int acknowledged = 0;
        var writers = Task.WhenAll(Enumerable.Range(0, 3).Select(writer => Task.Run(async () =>
        {
            for (int index = 0; !stop.IsCancellationRequested && index < 2000; index++)
            {
                await PutAsync(db, $"w{writer}-{index:D5}", "value");
                Interlocked.Increment(ref acknowledged);
            }
        }, Token)));

        for (int round = 0; round < 20; round++)
        {
            int before = Volatile.Read(ref acknowledged);
            ulong visible = db.VisibleSequence;
            WalBoundary boundary = await db.Writer!.SyncBoundaryAsync(Token);
            using var file = new CapturedFile(fileSystem.OpenFile(LogPath(path, (long)boundary.WalNumber), inspection: true),
                boundary.Length);
            using var reader = new LogReader(file, "boundary.log");
            ulong last = 0;
            while (true)
            {
                LogReadResult result = reader.ReadRecord(out ReadOnlySpan<byte> record);
                if (result == LogReadResult.EndOfFile)
                {
                    break;
                }

                Assert.Equal(LogReadResult.Record, result);
                WriteBatchFormat.ReadHeader(record, out ulong first, out uint count);
                last = first + count - 1;
            }

            Assert.True(last >= visible, $"round {round}: boundary ends at {last}, {visible} was visible before ({before} acks)");
        }

        await stop.CancelAsync();
        await writers;
    }

    [Fact]
    public async Task Sync_boundary_is_served_while_writes_are_stopped()
    {
        using var gated = new GatedFileSystem(new InMemoryFileSystem(), file => file.EndsWith(".sst", StringComparison.Ordinal));
        string path = NewPath();
        var options = new StratumOptions { MemTableBytes = 4096, MaxImmutableMemTables = 1, SyncMode = SyncMode.None };
        StratumDb db = await OpenAsync(gated, path, options);
        try
        {
            gated.Close();
            await PutAsync(db, "k", new string('v', 5000));
            await gated.WaitForBlockedWriteAsync();
            Task stalled = PutAsync(db, "stalled", "1").AsTask();
            await WaitUntilAsync(() => db.GetStats().CurrentStall == StallState.Stopped, "writes stop");

            WalBoundary boundary = await db.Writer!.SyncBoundaryAsync(Token).AsTask().WaitAsync(Deadline, Token);
            Assert.Equal(db.DescribeCurrentVersion().LiveWalNumbers[^1], boundary.WalNumber);
            Assert.Equal(0, boundary.Length);
            Assert.False(stalled.IsCompleted);
            gated.Open();
            await stalled;
        }
        finally
        {
            gated.Open();
            await db.DisposeAsync();
        }
    }

    [Fact]
    public async Task Sync_boundary_is_served_while_a_rotation_waits_for_a_free_slot()
    {
        var fileSystem = new InMemoryFileSystem();
        string directory = NewPath();
        fileSystem.CreateDirectory(directory);
        var options = new StratumOptions { MaxImmutableMemTables = 1, SyncMode = SyncMode.None };
        using var versions = VersionSet.CreateEmpty(fileSystem, directory, options);
        ulong sealedNumber = versions.AllocateFileNumber();
        ulong activeNumber = versions.AllocateFileNumber();
        versions.ApplyRecovered(new VersionEdit { LogNumber = sealedNumber });
        versions.WriteSnapshotManifest();
        var comparer = new InternalKeyComparer(options.Comparer);
        var immutable = new MemTableSegment(new SkipListMemTable(comparer, 1), sealedNumber);
        var active = new MemTableSegment(new SkipListMemTable(comparer, 2), activeNumber);
        versions.Start(active, [immutable], 0);
        IRandomAccessFile file = fileSystem.CreateFile(LogPath(directory, (long)activeNumber));
        var events = new RecordingEventSink();
        // The sample admits writes although the only immutable slot is taken, so the active MemTable fills while a
        // rotation cannot proceed.
        var stall = new WriteStallController(options, () => new StallInputs(0, 0, null), null, null, TimeProvider.System);
        var queue = new WriteQueue(options, fileSystem, directory, versions, active, file, 0, 0,
            new WriteQueueServices(stall, events, null, null, static () => { }, TimeProvider.System));
        try
        {
            await queue.SubmitAsync(EntryType.Put, Bytes("a"), Bytes("1"), SyncMode.None, Token);
            Task<ulong> barrier = queue.BarrierAsync(Token).AsTask();
            WalBoundary boundary = await queue.SyncBoundaryAsync(Token).AsTask().WaitAsync(Deadline, Token);
            Assert.Equal(activeNumber, boundary.WalNumber);
            Assert.Equal(ReadFile(fileSystem, LogPath(directory, (long)activeNumber)).Length, boundary.Length);
            Assert.True(boundary.Length > 0);
            Assert.False(barrier.IsCompleted);
            Assert.Empty(events.Of(EngineEventKind.WalRolled));
            versions.ReportFailure(new InvalidOperationException("Test shutdown."));
            StratumException failed = await Assert.ThrowsAsync<StratumException>(() => barrier);
            Assert.Equal(StratumErrorCode.BackgroundFailure, failed.Code);
        }
        finally
        {
            versions.ReportFailure(new InvalidOperationException("Test shutdown."));
            await queue.DisposeAsync();
        }
    }

    [Fact]
    public async Task Sync_boundary_fails_like_a_barrier()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        StratumDb db = await OpenAsync(fileSystem, path, new StratumOptions { SyncMode = SyncMode.None });
        await PutAsync(db, "a", "1");
        fileSystem.InjectFault(FileSystemOperation.Flush, pathPredicate: file => file.EndsWith(".log", StringComparison.Ordinal));
        StratumException io = await Assert.ThrowsAsync<StratumException>(() => db.Writer!.SyncBoundaryAsync(Token).AsTask());
        Assert.Equal(StratumErrorCode.Io, io.Code);
        StratumException later = await Assert.ThrowsAsync<StratumException>(() => db.Writer!.SyncBoundaryAsync(Token).AsTask());
        Assert.Equal(StratumErrorCode.BackgroundFailure, later.Code);
        Assert.Same(io.InnerException, later.InnerException);
        WriteQueue writer = db.Writer!;
        await db.DisposeAsync();
        StratumException disposed = await Assert.ThrowsAsync<StratumException>(() => writer.SyncBoundaryAsync(Token).AsTask());
        Assert.Equal(StratumErrorCode.Disposed, disposed.Code);
    }

    [Fact]
    public async Task Background_failure_recorded_before_the_request_fails_it()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        await using StratumDb db = await OpenAsync(fileSystem, path, new StratumOptions { SyncMode = SyncMode.None });
        var cause = new IOException("background");
        db.Writer!.RecordBackgroundFailure(cause);
        StratumException failure = await Assert.ThrowsAsync<StratumException>(() => db.Writer.SyncBoundaryAsync(Token).AsTask());
        Assert.Equal(StratumErrorCode.BackgroundFailure, failure.Code);
    }

    [Fact]
    public async Task Cancellation_abandons_only_the_wait()
    {
        using var gated = new GatedFileSystem(new InMemoryFileSystem(), file => file.EndsWith(".log", StringComparison.Ordinal));
        string path = NewPath();
        StratumDb db = await OpenAsync(gated, path, new StratumOptions { SyncMode = SyncMode.None });
        try
        {
            using var canceled = new CancellationTokenSource();
            await canceled.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => db.Writer!.SyncBoundaryAsync(canceled.Token).AsTask());

            gated.Close();
            Task held = PutAsync(db, "a", "1").AsTask();
            await gated.WaitForBlockedWriteAsync();
            using var cancellation = new CancellationTokenSource();
            Task<WalBoundary> waiting = db.Writer!.SyncBoundaryAsync(cancellation.Token).AsTask();
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(Deadline, Token));
            Assert.False(held.IsCompleted);
            gated.Open();
            await held;
            WalBoundary boundary = await db.Writer.SyncBoundaryAsync(Token);
            Assert.True(boundary.Length > 0);
        }
        finally
        {
            gated.Open();
            await db.DisposeAsync();
        }
    }
}
