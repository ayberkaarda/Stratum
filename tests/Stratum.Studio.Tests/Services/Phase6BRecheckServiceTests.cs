using System.Collections.Concurrent;
using Stratum.Studio.Services.Engine;
using Stratum.Studio.Services.Lsm;
using Stratum.Studio.Services.Metrics;
using Stratum.Studio.Services.Sessions;
using Stratum.Studio.Tests.Infrastructure;

namespace Stratum.Studio.Tests.Services;

public sealed class Phase6BRecheckServiceTests
{
    [Theory]
    [InlineData(false, JobStatus.Succeeded)]
    [InlineData(false, JobStatus.Failed)]
    [InlineData(true, JobStatus.Succeeded)]
    [InlineData(true, JobStatus.Failed)]
    public async Task Refresh_between_install_and_end_preserves_span_and_final_status(bool compaction, JobStatus status)
    {
        await using ServiceDatabase database = new(); await database.OpenAsync();
        TaskCompletionSource setupDelivered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int setupEnds = 0;
        void ObserveSetup(EngineEvent value)
        {
            if (value.Kind == EngineEventKind.FlushEnd && ++setupEnds == 2) { setupDelivered.TrySetResult(); }
        }
        database.Events.Received += ObserveSetup;
        try
        {
            await database.Session.RunAsync(async (db, ct) =>
            {
                for (int round = 0; round < 2; round++)
                {
                    await db.PutAsync("key"u8.ToArray(), new byte[100], ct: ct); await db.FlushAsync(ct);
                }
                return true;
            }, TestContext.Current.CancellationToken);
            // Operation completion does not drain the engine's asynchronous event dispatcher.
            await setupDelivered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        }
        finally { database.Events.Received -= ObserveSetup; }
        EngineEventHub events = new(); ConcurrentQueue<EngineEvent> ends = new();
        EngineEventKind endKind = compaction ? EngineEventKind.CompactionEnd : EngineEventKind.FlushEnd;
        object deliveryGate = new();
        ulong? installedVersion = null;
        TaskCompletionSource endsDelivered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        void Forward(EngineEvent value)
        {
            lock (deliveryGate)
            {
                if (value.Kind == endKind || !ends.IsEmpty) { ends.Enqueue(value); }
                else { events.OnEvent(value); }
                if (value.Kind == endKind && value.VersionId == installedVersion) { endsDelivered.TrySetResult(); }
            }
        }
        database.Events.Received += Forward;
        using LsmProjection projection = new(database.Session, events, database.Dispatcher, new FakeTimeProvider());
        try
        {
            ulong finalVersion = await database.Session.RunAsync(async (db, ct) =>
            {
                if (compaction) { await db.CompactRangeAsync(null, null, ct); }
                else { await db.PutAsync("other"u8.ToArray(), new byte[100], ct: ct); await db.FlushAsync(ct); }
                return db.DescribeCurrentVersion().Id;
            }, TestContext.Current.CancellationToken);
            lock (deliveryGate)
            {
                installedVersion = finalVersion;
                if (ends.Any(e => e.Kind == endKind && e.VersionId == finalVersion)) { endsDelivered.TrySetResult(); }
            }
            // Manual compaction can emit several ends. Wait through the installed final version,
            // so the held queue contains every target end, regardless of dispatcher scheduling.
            await endsDelivered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            EngineEvent[] pendingEnds = ends.Where(e => e.Kind == endKind).ToArray();
            Assert.NotEmpty(pendingEnds);
            // The engine has installed the version, but every target end event is held back.
            // RefreshAsync completes after the dispatcher publishes History and raises Changed.
            await projection.RefreshAsync(TestContext.Current.CancellationToken);
            JobSpan pending = Assert.Single(projection.History, s => s.JobId == pendingEnds[0].Job!.JobId);
            Assert.Null(pending.End); Assert.Null(pending.Status);
            await projection.RefreshAsync(TestContext.Current.CancellationToken);
            pending = Assert.Single(projection.History, s => s.JobId == pendingEnds[0].Job!.JobId);
            Assert.Null(pending.End); Assert.Null(pending.Status);
            foreach (EngineEvent end in ends) { events.OnEvent(end.Kind == endKind ? end with { Job = end.Job! with { Status = status } } : end); }
            await projection.RefreshAsync(TestContext.Current.CancellationToken);
            foreach (EngineEvent end in pendingEnds)
            {
                JobSpan span = Assert.Single(projection.History, s => s.JobId == end.Job!.JobId);
                Assert.Equal(end.Timestamp, span.End); Assert.Equal(status, span.Status);
            }
            Assert.Empty(projection.Current!.Jobs);
        }
        finally { database.Events.Received -= Forward; }
    }

    [Fact]
    public async Task Metrics_trigger_uses_interface_options_and_clears_on_close()
    {
        await using ServiceDatabase database = new();
        FakeDatabaseSession session = new();
        await session.OpenAsync(new("db", OpenMode.CreateNew, DatabaseOptionsModel.Default with { L0CompactionTrigger = 7 }), TestContext.Current.CancellationToken);
        using MetricsService metrics = new(session, database.Session, database.Events, database.Dispatcher, new FakeTimeProvider());
        Assert.Equal(7, metrics.L0CompactionTrigger);
        await session.CloseAsync(TestContext.Current.CancellationToken);
        Assert.Null(metrics.L0CompactionTrigger);
    }
}
