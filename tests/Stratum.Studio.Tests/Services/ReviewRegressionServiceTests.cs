using System.Diagnostics;
using Stratum.Studio.Services.Engine;
using Stratum.Studio.Services.Inspection;
using Stratum.Studio.Services.Lsm;
using Stratum.Studio.Services.Metrics;
using Stratum.Studio.Services.Sessions;
using Stratum.Studio.Services.Workloads;

namespace Stratum.Studio.Tests.Services;

public sealed class ReviewRegressionServiceTests
{
    private static WorkloadSpec Spec => new(WorkloadKind.FillRandom, 70, SizeDistribution.Fixed(8), SizeDistribution.Fixed(16), 100, 2, TimeSpan.FromSeconds(1), SyncMode.None, 42);
    [Fact]
    public async Task Workload_enforces_engine_boundaries_and_empty_reads_are_zero()
    {
        await using ServiceDatabase database = new(); await database.OpenAsync();
        using WorkloadRunner runner = new(database.Session, database.Session, database.Dispatcher, TimeProvider.System);
        Assert.Empty(runner.Validate(Spec with { KeySize = SizeDistribution.Fixed(1), ValueSize = SizeDistribution.Fixed(4194304) }, false));
        Assert.Empty(runner.Validate(Spec with { KeySize = SizeDistribution.Fixed(4096) }, false));
        foreach (int key in new[] { 0, 4097, 5000 })
        {
            WorkloadSpec invalid = Spec with { KeySize = SizeDistribution.Fixed(key) };
            Assert.Contains(runner.Validate(invalid, false), i => i.Field == "KeySize");
            await Assert.ThrowsAsync<ArgumentException>(() => runner.RunAsync(invalid, TestContext.Current.CancellationToken));
            Assert.Equal(WorkloadRunState.Idle, runner.State);
        }
        Assert.Contains(runner.Validate(Spec with { ValueSize = SizeDistribution.Fixed(4194305) }, false), i => i.Field == "ValueSize");
        WorkloadResult empty = await runner.RunAsync(Spec with { Kind = WorkloadKind.ReadSequential }, TestContext.Current.CancellationToken);
        Assert.Equal(0, empty.Reads); Assert.Equal(0, empty.Operations); Assert.Equal(0, empty.OpsPerSecond); Assert.Null(empty.Read);
    }
    [Fact]
    public async Task Worker_failure_returns_idle_allows_another_run_and_session_close()
    {
        await using ServiceDatabase database = new(); await database.OpenAsync();
        FailingAccess access = new(database.Session);
        using WorkloadRunner runner = new(access, database.Session, database.Dispatcher, TimeProvider.System);
        WorkloadResult failed = await runner.RunAsync(Spec, TestContext.Current.CancellationToken);
        Assert.Equal(WorkloadRunState.Failed, failed.State); Assert.Equal("worker probe", failed.Error);
        Assert.Equal(WorkloadRunState.Idle, runner.State); Assert.Single(runner.Results);
        access.Fail = false;
        WorkloadResult success = await runner.RunAsync(Spec, TestContext.Current.CancellationToken);
        Assert.Equal(WorkloadRunState.Succeeded, success.State); Assert.True(success.Operations > 0);
        await database.Session.CloseAsync(TestContext.Current.CancellationToken);
        Assert.False(database.Session.Status.IsOpen);
    }
    [Fact]
    public async Task Closing_a_running_workload_cancels_it_without_a_stale_cts()
    {
        await using ServiceDatabase database = new(); await database.OpenAsync();
        using WorkloadRunner runner = new(database.Session, database.Session, database.Dispatcher, TimeProvider.System);
        Task<WorkloadResult> run = runner.RunAsync(Spec with { Duration = TimeSpan.FromMinutes(1) }, TestContext.Current.CancellationToken);
        await database.Session.CloseAsync(TestContext.Current.CancellationToken);
        await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(WorkloadRunState.Idle, runner.State);
        Assert.True((await database.OpenAsync(OpenMode.OpenExisting)).Succeeded);
    }
    [Theory]
    [InlineData("tr-TR")]
    [InlineData("de-DE")]
    public async Task Dropped_end_events_reconcile_flush_compaction_and_stall_spans(string culture)
    {
        System.Globalization.CultureInfo previous = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo(culture);
            await using ServiceDatabase database = new(); await database.OpenAsync();
            using LsmProjection projection = new(database.Session, database.Events, database.Dispatcher, new FakeTimeProvider());
            string label = database.Session.Options.MetricsLabel; DateTimeOffset now = DateTimeOffset.UtcNow;
            database.Events.OnEvent(new(699, now, label, 1, EngineEventKind.WalRolled, null, null, new(133, 134), null));
            database.Events.OnEvent(new(700, now, label, 1, EngineEventKind.FlushBegin, new(777, JobStatus.Running, [], [], 33554432, 0, TimeSpan.Zero), null, null, null));
            Assert.Equal(0, projection.EventsDropped);
            database.Events.OnEvent(new(702, now, label, 1, EngineEventKind.CompactionBegin, new(778, JobStatus.Running, [new(999999, 1, 100, new byte[] { 1 }, new byte[] { 2 }, 1, 1)], [], 100, 0, TimeSpan.Zero), null, null, null));
            database.Events.OnEvent(new(703, now, label, 1, EngineEventKind.StallChanged, null, new(StallState.Normal, StallState.Slowdown, "probe"), null, null));
            await projection.RefreshAsync(TestContext.Current.CancellationToken);
            Assert.Equal(1, projection.EventsDropped); Assert.Empty(projection.Current!.Jobs);
            Assert.Equal(3, projection.History.Count); Assert.All(projection.History, span => { Assert.NotNull(span.End); Assert.Null(span.Status); });
            Assert.Equal("job 777 \u00b7 immutable 000133.log \u00b7 32 MiB", projection.RecentEvents.Single(e => e.Id == 700).Detail);
            Assert.Equal("L1 \u2192 L2 \u00b7 1 inputs", projection.RecentEvents.Single(e => e.Id == 702).Detail);
            Assert.Equal("Normal \u2192 Slowdown \u00b7 probe", projection.RecentEvents.Single(e => e.Id == 703).Detail);
            database.Events.OnEvent(new(704, now + TimeSpan.FromSeconds(1), label, 1, EngineEventKind.FlushEnd, new(777, JobStatus.Failed, [], [], 33554432, 0, TimeSpan.FromSeconds(1)), null, null, null));
            database.Events.OnEvent(new(705, now + TimeSpan.FromSeconds(1), label, 1, EngineEventKind.CompactionEnd, new(778, JobStatus.Succeeded, [], [], 100, 0, TimeSpan.FromSeconds(1)), null, null, null));
            await projection.RefreshAsync(TestContext.Current.CancellationToken);
            Assert.Equal(JobStatus.Failed, projection.History.Single(span => span.JobId == 777).Status);
            Assert.Equal(JobStatus.Succeeded, projection.History.Single(span => span.JobId == 778).Status);
            await database.Session.CloseAsync(TestContext.Current.CancellationToken); await database.OpenAsync(OpenMode.OpenExisting);
            database.Events.OnEvent(new(900, now, label, 1, EngineEventKind.WalRolled, null, null, new(1, 2), null));
            await projection.RefreshAsync(TestContext.Current.CancellationToken); Assert.Equal(0, projection.EventsDropped);
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = previous; }
    }
    [Fact]
    public async Task Access_denied_paths_are_inspection_outcomes()
    {
        await using ServiceDatabase database = new();
        SstInspector sst = new(database.Session, database.Session);
        LogInspector log = new(database.Session, database.Session, database.Events);
        string directory = Path.Combine(database.Root, "denied.log"); Directory.CreateDirectory(directory);
        Assert.Equal(InspectionFailureKind.Io, (await sst.OpenFileAsync(directory, TestContext.Current.CancellationToken)).Failure!.Kind);
        Assert.Equal(InspectionFailureKind.Io, (await log.OpenFileAsync(directory, TestContext.Current.CancellationToken)).Failure!.Kind);
        Assert.Equal(InspectionFailureKind.Io, InspectionMapping.Failure(new System.Security.SecurityException("denied")).Kind);
    }
    [Fact]
    public async Task Thirty_thousand_blocks_open_linearly_and_disposal_cancels_verification()
    {
        await using ServiceDatabase database = new();
        await database.OpenAsync(options: DatabaseOptionsModel.Default with { DataBlockBytes = 1, Compression = BlockCompression.None, MemTableBytes = 64 * 1024 * 1024 });
        ulong number = await database.Session.RunAsync(async (db, ct) =>
        {
            WriteBatch batch = new();
            for (int i = 0; i < 30000; i++) { batch.Put(System.Text.Encoding.UTF8.GetBytes(i.ToString("D8", System.Globalization.CultureInfo.InvariantCulture)), new byte[10]); }
            await db.WriteAsync(batch, ct: ct); await db.FlushAsync(ct);
            return db.DescribeCurrentVersion().Files.Single().Number;
        }, TestContext.Current.CancellationToken);
        SstInspector inspector = new(database.Session, database.Session);
        var timer = Stopwatch.StartNew();
        ISstInspectionSession inspection = (await inspector.OpenLiveAsync(number, TestContext.Current.CancellationToken)).Value!;
        timer.Stop();
        Assert.True(inspection.Overview.Index.Count >= 30000);
        TestContext.Current.TestOutputHelper!.WriteLine($"30k blocks opened in {timer.Elapsed.TotalMilliseconds:0.0} ms");
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(1), $"30k block open took {timer.Elapsed}");
        Assert.All(inspection.Overview.Index, entry => Assert.Equal(entry.Block, inspection.Overview.Blocks[entry.BlockOrdinal].Handle));
        Task<VerifyResult> verify = inspection.VerifyAsync(TestContext.Current.CancellationToken);
        await inspection.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        try { await verify; } catch (OperationCanceledException) { } catch (ObjectDisposedException) { }
        InspectionOutcome<ISstInspectionSession> reopened = await inspector.OpenLiveAsync(number, TestContext.Current.CancellationToken);
        Task<VerifyResult> closingVerify = reopened.Value!.VerifyAsync(TestContext.Current.CancellationToken);
        await database.Session.CloseAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        try { await closingVerify; } catch (OperationCanceledException) { } catch (ObjectDisposedException) { }
        Assert.False(database.Session.Status.IsOpen);
    }
    [Fact]
    public async Task Sampling_survives_a_throwing_subscriber_and_uses_configured_trigger()
    {
        await using ServiceDatabase database = new(); await database.OpenAsync(options: DatabaseOptionsModel.Default with { L0CompactionTrigger = 7 });
        using MetricsService metrics = new(database.Session, database.Session, database.Events, database.Dispatcher, new FakeTimeProvider());
        void Throw(object? sender, EventArgs args) => throw new NotSupportedException("subscriber probe");
        metrics.Sampled += Throw;
        await metrics.SampleAsync(TestContext.Current.CancellationToken);
        Assert.Equal("subscriber probe", metrics.LastError);
        metrics.Sampled -= Throw; await metrics.SampleAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, metrics.Series(MetricKey.L0Files).Count);
        Assert.Equal(7, metrics.L0CompactionTrigger);
    }
    [Fact]
    public async Task Workload_fills_every_elapsed_second_after_missed_timer_ticks()
    {
        await using ServiceDatabase database = new(); await database.OpenAsync();
        FakeTimeProvider time = new();
        using WorkloadRunner runner = new(database.Session, database.Session, database.Dispatcher, time);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        Task<WorkloadResult> run = runner.RunAsync(Spec with { Kind = WorkloadKind.ReadRandom, Duration = TimeSpan.FromHours(1) }, cancel.Token);
        await time.TimerCreated.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        time.Advance(TimeSpan.FromSeconds(3), false); cancel.Cancel();
        WorkloadResult result = await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(WorkloadRunState.Canceled, result.State);
        Assert.Equal(3, runner.Progress!.ThroughputPerSecond.Count);
        Assert.All(runner.Progress.ThroughputPerSecond, rate => Assert.True(double.IsFinite(rate) && rate >= 0));
    }
    private sealed class FailingAccess(IDatabaseAccess inner) : IDatabaseAccess
    {
        public bool Fail { get; set; } = true;
        public long SessionId => inner.SessionId;
        public bool IsReadOnly => inner.IsReadOnly;
        public Task<T> RunAsync<T>(Func<StratumDb, CancellationToken, T> work, CancellationToken cancellationToken = default) => inner.RunAsync(work, cancellationToken);
        public Task<T> RunAsync<T>(Func<StratumDb, CancellationToken, ValueTask<T>> work, CancellationToken cancellationToken = default) => Fail ? Task.FromException<T>(new NotSupportedException("worker probe")) : inner.RunAsync(work, cancellationToken);
        public void Register(IAsyncDisposable resource) => inner.Register(resource);
        public void Unregister(IAsyncDisposable resource) => inner.Unregister(resource);
    }
}
