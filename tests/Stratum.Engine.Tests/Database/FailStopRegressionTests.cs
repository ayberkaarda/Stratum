using System.Buffers;
using System.Text;
using Stratum.Engine.IO;
using Stratum.Engine.Write;
using static Stratum.Engine.Tests.Database.DatabaseTestKit;

namespace Stratum.Engine.Tests.Database;

/// <summary>Fail-stop, publication, admission and snapshot races pinned deterministically with gates and hooks.</summary>
public sealed class FailStopRegressionTests
{
    private static readonly TimeSpan Prompt = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Write_ahead_log_failure_stops_a_flush_that_has_not_installed_yet()
    {
        var listener = new RecordingListener();
        using var gated = new GatedFileSystem(new InMemoryFileSystem(), IsTable);
        string path = NewPath();
        StratumDb db = await OpenAsync(gated, path, new StratumOptions { EventListener = listener });
        try
        {
            await PutAsync(db, "a", "1");
            gated.Close();
            Task flush = db.FlushAsync(Token).AsTask();
            await gated.WaitForBlockedWriteAsync();

            // The sealed MemTable's table write is held; the active log now fails its sync.
            gated.Inner.InjectFault(FileSystemOperation.Flush, pathPredicate: IsLog);
            StratumException walFailure = await Assert.ThrowsAsync<StratumException>(
                () => PutAsync(db, "b", "2", SyncMode.Always).AsTask());
            Assert.Equal(StratumErrorCode.Io, walFailure.Code);
            gated.Open();

            Assert.Equal(StratumErrorCode.BackgroundFailure, (await Assert.ThrowsAsync<StratumException>(() => flush)).Code);
            await WaitUntilAsync(() => listener.OfKind(EngineEventKind.FlushEnd).Length == 1, "the flush job ends");
            Assert.Equal(JobStatus.Failed, listener.OfKind(EngineEventKind.FlushEnd)[0].Job!.Status);
            Assert.Empty(db.DescribeCurrentVersion().Files);
            Assert.Equal("1", Get(db, "a"));
        }
        finally
        {
            gated.Open();
            await db.DisposeAsync();
        }

        await using StratumDb reopened = await OpenAsync(gated.Inner, path);
        Assert.Equal("1", Get(reopened, "a"));
    }

    [Fact]
    public async Task Failure_recorded_after_the_writer_check_still_keeps_the_group_invisible()
    {
        using var gated = new GatedFileSystem(new InMemoryFileSystem(), IsTable);
        string path = NewPath();
        StratumDb db = await OpenAsync(gated, path);
        using var publishing = new SemaphoreSlim(0);
        using var resume = new ManualResetEventSlim();
        try
        {
            await PutAsync(db, "a", "1");
            gated.Close();
            Task flush = db.FlushAsync(Token).AsTask();
            await gated.WaitForBlockedWriteAsync();
            db.Writer!.StageHook = stage =>
            {
                if (stage == WriteQueueStage.Publish)
                {
                    publishing.Release();
                    resume.Wait();
                }
            };

            Task put = PutAsync(db, "b", "2").AsTask();
            await publishing.WaitAsync(Token);

            // The writer found no failure; now the held flush fails before the group is published.
            gated.Inner.InjectFault(FileSystemOperation.Write, pathPredicate: IsTable);
            gated.Open();
            await Assert.ThrowsAsync<StratumException>(() => flush);
            await WaitUntilAsync(() => db.GetStats().IsFaulted, "the flush failure is recorded");
            resume.Set();

            StratumException failure = await Assert.ThrowsAsync<StratumException>(() => put);
            Assert.Equal(StratumErrorCode.BackgroundFailure, failure.Code);
            Assert.Equal(1UL, db.VisibleSequence);
            Assert.Null(Get(db, "b"));
        }
        finally
        {
            resume.Set();
            gated.Open();
            await db.DisposeAsync();
        }
    }

    [Fact]
    public async Task Background_failure_during_open_stops_writes()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        var relaxed = new StratumOptions { L0CompactionTrigger = 10, L0SlowdownTrigger = 11, L0StopTrigger = 12 };
        await using (StratumDb db = await OpenAsync(fileSystem, path, relaxed))
        {
            for (int index = 0; index < 3; index++)
            {
                await PutAsync(db, "k", "v" + index);
                await db.FlushAsync(Token);
            }
        }

        // Reopening with a lower trigger starts a compaction at once; its output write fails.
        fileSystem.InjectFault(FileSystemOperation.Write, pathPredicate: IsTable);
        await using StratumDb reopened = await OpenAsync(fileSystem, path,
            new StratumOptions { L0CompactionTrigger = 2, L0SlowdownTrigger = 6, L0StopTrigger = 8 });
        await WaitUntilAsync(() => reopened.GetStats().IsFaulted, "the compaction failure is recorded");
        StratumException failure = await Assert.ThrowsAsync<StratumException>(() => PutAsync(reopened, "x", "1").AsTask());
        Assert.Equal(StratumErrorCode.BackgroundFailure, failure.Code);
        Assert.Equal("v2", Get(reopened, "k"));
    }

    [Fact]
    public async Task Slowdown_delay_ends_at_shutdown_and_the_write_is_drained()
    {
        // Compaction reads its inputs; flushes never read tables. Gating table reads holds compaction only.
        using var gated = new GatedFileSystem(new InMemoryFileSystem(), IsTable, gateReads: true);
        string path = NewPath();
        var options = new StratumOptions
        {
            L0CompactionTrigger = 1,
            L0SlowdownTrigger = 2,
            L0StopTrigger = 3,
            WriteSlowdown = TimeSpan.FromHours(1),
        };

        StratumDb db = await OpenAsync(gated, path, options);
        Task? delayed = null;
        try
        {
            gated.Close();
            // The first table moves to level 1 without reading; every later compaction overlaps it and must read.
            await PutAsync(db, "k", "v0");
            await db.FlushAsync(Token);
            await WaitUntilAsync(() => db.GetStats().L0FileCount == 0, "the first table moves to level 1");
            int flushed = 1;
            while (db.GetStats().L0FileCount < 2)
            {
                await PutAsync(db, "k", "v" + flushed++);
                await db.FlushAsync(Token);
            }

            delayed = PutAsync(db, "slow", "1").AsTask();
            await WaitUntilAsync(() => db.GetStats().CurrentStall == StallState.Slowdown, "writes slow down");
            Assert.False(delayed.IsCompleted);

            // Control work still runs during the delay.
            await db.FlushAsync(Token).AsTask().WaitAsync(Prompt, Token);
            Assert.False(delayed.IsCompleted);
            gated.Open();
            await db.DisposeAsync().AsTask().WaitAsync(Prompt, Token);
            await delayed;
        }
        finally
        {
            gated.Open();
            await db.DisposeAsync();
        }

        await using StratumDb reopened = await OpenAsync(gated.Inner, path);
        Assert.Equal("1", Get(reopened, "slow"));
    }

    [Fact]
    public async Task Barrier_cancellation_returns_while_the_writer_has_not_served_it()
    {
        using var gated = new GatedFileSystem(new InMemoryFileSystem());
        string path = NewPath();
        StratumDb db = await OpenAsync(gated, path);
        try
        {
            gated.Close();
            Task held = PutAsync(db, "a", "1").AsTask();
            await gated.WaitForBlockedWriteAsync();

            using var cancellation = new CancellationTokenSource();
            Task barrier = db.FlushAsync(cancellation.Token).AsTask();
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => barrier.WaitAsync(Prompt, Token));
            Assert.False(held.IsCompleted);
            gated.Open();
            await held;
            await db.FlushAsync(Token);
            Assert.Single(db.DescribeCurrentVersion().Files);
        }
        finally
        {
            gated.Open();
            await db.DisposeAsync();
        }
    }

    [Fact]
    public async Task Snapshot_read_keeps_its_view_when_the_snapshot_is_disposed_and_compacted_away()
    {
        await using StratumDb db = await OpenAsync(new InMemoryFileSystem(), NewPath());
        await PutAsync(db, "k", "old");
        Snapshot snapshot = db.AcquireSnapshot();
        await PutAsync(db, "k", "new");
        await db.FlushAsync(Token);
        db.SnapshotReadHook = () =>
        {
            db.SnapshotReadHook = null;
            snapshot.Dispose();
            db.CompactRangeAsync(null, null, Token).AsTask().GetAwaiter().GetResult();
        };

        var destination = new ArrayBufferWriter<byte>();
        Assert.True(db.TryGet(Bytes("k"), destination, new ReadOptions { Snapshot = snapshot }));
        Assert.Equal("old", Encoding.UTF8.GetString(destination.WrittenSpan));

        // The compaction really pruned the old value: it is gone for later readers.
        Assert.All(db.DescribeCurrentVersion().Files, file => Assert.Equal(6, file.Level));
        Assert.Equal("new", Get(db, "k"));
        Assert.Throws<ObjectDisposedException>(
            () => db.TryGet(Bytes("k"), destination, new ReadOptions { Snapshot = snapshot }));
    }

    private static bool IsTable(string path) => path.EndsWith(".sst", StringComparison.Ordinal);

    private static bool IsLog(string path) => path.EndsWith(".log", StringComparison.Ordinal);
}
