using Stratum.Engine.IO;
using Stratum.Engine.Write;
using static Stratum.Engine.Tests.Database.DatabaseTestKit;
using static Stratum.Engine.Tests.Database.LsmTestSupport;

namespace Stratum.Engine.Tests.Database;

public sealed class StallAndFailureTests
{
    [Fact]
    public async Task Immutable_limit_stops_writes_until_the_flush_installs()
    {
        var listener = new RecordingListener();
        using var gated = new GatedFileSystem(new InMemoryFileSystem(), IsTable);
        string path = NewPath();
        var options = new StratumOptions { MemTableBytes = 4096, MaxImmutableMemTables = 1, EventListener = listener };
        StratumDb db = await OpenAsync(gated, path, options);
        try
        {
            gated.Close();
            // A 5 KiB write fills the 4 KiB MemTable, so it is sealed; its flush then waits at the gate.
            await PutAsync(db, "k", new string('v', 5000));
            await WaitUntilAsync(() => db.GetStats().ImmutableCount == 1, "the MemTable is sealed");

            await gated.WaitForBlockedWriteAsync();
            Task stalled = PutAsync(db, "stalled", "1").AsTask();
            await WaitUntilAsync(() => db.GetStats().CurrentStall == StallState.Stopped, "writes stop");
            Assert.False(stalled.IsCompleted);
            Assert.Equal(1, db.GetStats().PendingWriteRequests);

            gated.Open();
            await stalled;
            Assert.Equal("1", Get(db, "stalled"));
            Assert.Equal(StallState.Normal, db.GetStats().CurrentStall);
        }
        finally
        {
            gated.Open();
            await db.DisposeAsync();
        }

        EngineEvent[] stalls = listener.OfKind(EngineEventKind.StallChanged);
        Assert.Equal(new StallEventData(StallState.Normal, StallState.Stopped, WriteStallController.ReasonMemTableLimit),
            stalls[0].Stall);
        Assert.Equal(new StallEventData(StallState.Stopped, StallState.Normal, WriteStallController.ReasonCleared),
            stalls[1].Stall);
    }

    [Fact]
    public async Task Level_zero_stop_holds_writes_while_barriers_keep_running_until_compaction_catches_up()
    {
        var listener = new RecordingListener();
        // Compaction reads its inputs; flushes never read tables. Gating table reads holds compaction only.
        using var gated = new GatedFileSystem(new InMemoryFileSystem(), IsTable, gateReads: true);
        string path = NewPath();
        var options = new StratumOptions
        {
            L0CompactionTrigger = 1,
            L0SlowdownTrigger = 2,
            L0StopTrigger = 3,
            WriteSlowdown = TimeSpan.FromMilliseconds(1),
            EventListener = listener,
        };

        StratumDb db = await OpenAsync(gated, path, options);
        try
        {
            gated.Close();
            // One key in every table: after a possible trivial move of the first table, every compaction overlaps
            // and must read its inputs, so level 0 grows until writes stop.
            // The first table moves to level 1 without reading; every later compaction overlaps it and must read.
            await PutAsync(db, "k", "v0");
            await db.FlushAsync(Token);
            await WaitUntilAsync(() => db.GetStats().L0FileCount == 0, "the first table moves to level 1");
            int flushed = 1;
            while (db.GetStats().L0FileCount < 3)
            {
                await PutAsync(db, "k", "v" + flushed++);
                await db.FlushAsync(Token);
            }

            Assert.Equal(3, db.GetStats().L0FileCount);
            Task stalled = PutAsync(db, "late", "1").AsTask();
            await WaitUntilAsync(() => db.GetStats().CurrentStall == StallState.Stopped, "writes stop at level 0");
            // Control work runs during the stop: the barrier covers every acknowledged write, all installed already.
            await db.FlushAsync(Token).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Token);
            Assert.False(stalled.IsCompleted);

            gated.Open();
            await stalled;
            await db.FlushAsync(Token);
            await WaitUntilAsync(() => db.GetStats().L0FileCount < 2, "compaction catches up");
            await PutAsync(db, "after", "1");
            Assert.Equal(StallState.Normal, db.GetStats().CurrentStall);
            Assert.Equal("1", Get(db, "late"));
            Assert.Equal("v" + (flushed - 1), Get(db, "k"));
        }
        finally
        {
            gated.Open();
            await db.DisposeAsync();
        }

        string[] reasons = Array.ConvertAll(listener.OfKind(EngineEventKind.StallChanged), item => item.Stall!.Reason);
        Assert.Contains(WriteStallController.ReasonL0Slowdown, reasons);
        Assert.Contains(WriteStallController.ReasonL0Stop, reasons);
        Assert.Equal(WriteStallController.ReasonCleared, reasons[^1]);
    }

    [Fact]
    public async Task Flush_failure_fail_stops_writes_and_is_reported()
    {
        var listener = new RecordingListener();
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        StratumDb db = await OpenAsync(fileSystem, path, new StratumOptions { EventListener = listener });
        await PutAsync(db, "a", "1");
        fileSystem.InjectFault(FileSystemOperation.Write, pathPredicate: IsTable);

        StratumException failure = await Assert.ThrowsAsync<StratumException>(() => db.FlushAsync(Token).AsTask());
        Assert.Equal(StratumErrorCode.BackgroundFailure, failure.Code);
        Assert.IsType<IOException>(failure.InnerException);
        StratumException later = await Assert.ThrowsAsync<StratumException>(() => PutAsync(db, "b", "2").AsTask());
        Assert.Equal(StratumErrorCode.BackgroundFailure, later.Code);
        Assert.Same(failure.InnerException, later.InnerException);
        await Assert.ThrowsAsync<StratumException>(() => db.CompactRangeAsync(null, null, Token).AsTask());

        // Reads keep working on pinned data.
        Assert.Equal("1", Get(db, "a"));
        EngineStats stats = db.GetStats();
        Assert.True(stats.IsFaulted);
        Assert.Contains(nameof(IOException), stats.LastBackgroundError, StringComparison.Ordinal);
        await db.DisposeAsync();

        Assert.Contains(listener.OfKind(EngineEventKind.FlushEnd), item => item.Job!.Status == JobStatus.Failed);
        EngineEvent error = Assert.Single(listener.OfKind(EngineEventKind.BackgroundError));
        Assert.Equal(("flush", "Io"), (error.Error!.Operation, error.Error.Code));

        // The WAL stayed authoritative.
        await using StratumDb reopened = await OpenAsync(fileSystem, path);
        Assert.Equal("1", Get(reopened, "a"));
    }

    [Fact]
    public async Task Fresh_segment_failure_during_rotation_fail_stops_writes()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        StratumDb db = await OpenAsync(fileSystem, path);
        await PutAsync(db, "a", "1");
        fileSystem.InjectFault(FileSystemOperation.Create, pathPredicate: path => path.EndsWith(".log", StringComparison.Ordinal));

        StratumException failure = await Assert.ThrowsAsync<StratumException>(() => db.FlushAsync(Token).AsTask());
        Assert.Equal(StratumErrorCode.Io, failure.Code);
        StratumException later = await Assert.ThrowsAsync<StratumException>(() => PutAsync(db, "b", "2").AsTask());
        Assert.Equal(StratumErrorCode.BackgroundFailure, later.Code);
        StratumException barrier = await Assert.ThrowsAsync<StratumException>(() => db.FlushAsync(Token).AsTask());
        Assert.Equal(StratumErrorCode.BackgroundFailure, barrier.Code);
        Assert.Equal("1", Get(db, "a"));
        Assert.True(db.GetStats().IsFaulted);

        // The old segment was synced before the fresh one was requested; a faulted queue skips the final sync.
        await db.DisposeAsync();
        await using StratumDb reopened = await OpenAsync(fileSystem, path);
        Assert.Equal("1", Get(reopened, "a"));
    }

    private static bool IsTable(string path) => path.EndsWith(".sst", StringComparison.Ordinal);
}
