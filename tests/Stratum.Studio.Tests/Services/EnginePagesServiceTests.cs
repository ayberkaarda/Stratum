using System.Diagnostics.Metrics;
using Stratum.Studio.Services.Engine;
using Stratum.Studio.Services.Inspection;
using Stratum.Studio.Services.Lsm;
using Stratum.Studio.Services.Metrics;
using Stratum.Studio.Services.Sessions;
using Stratum.Studio.Services.Threading;

namespace Stratum.Studio.Tests.Services;

public sealed class EnginePagesServiceTests
{
    [Fact]
    public async Task Projection_coalesces_posts_and_discards_a_late_session_result()
    {
        await using ServiceDatabase database = new(); await database.OpenAsync();
        QueuedDispatcher dispatcher = new();
        using LsmProjection projection = new(database.Session, database.Events, dispatcher, new FakeTimeProvider());
        Task first = projection.RefreshAsync(TestContext.Current.CancellationToken);
        await dispatcher.Queued.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Task second = projection.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, dispatcher.Count);
        await database.Session.CloseAsync(TestContext.Current.CancellationToken);
        dispatcher.Drain(); await first; await second; Assert.Null(projection.Current);
        Assert.True((await database.OpenAsync(OpenMode.OpenExisting)).Succeeded);
        Task reopened = projection.RefreshAsync(TestContext.Current.CancellationToken);
        await WaitUntilAsync(() => dispatcher.Count == 1); dispatcher.Drain(); await reopened;
        Assert.Equal(database.Session.SessionId, projection.Current!.SessionId);
    }
    private static async Task WaitUntilAsync(Func<bool> predicate)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
        while (!predicate()) { await Task.Delay(5, timeout.Token); }
    }
    [Fact]
    public async Task Metrics_coalesces_ui_batches_and_rejects_a_closed_session()
    {
        await using ServiceDatabase database = new(); await database.OpenAsync();
        QueuedDispatcher dispatcher = new();
        using MetricsService metrics = new(database.Session, database.Session, database.Events, dispatcher, new FakeTimeProvider());
        Task first = metrics.SampleAsync(TestContext.Current.CancellationToken);
        await dispatcher.Queued.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await metrics.SampleAsync(TestContext.Current.CancellationToken); Assert.Equal(1, dispatcher.Count);
        await database.Session.CloseAsync(TestContext.Current.CancellationToken); dispatcher.Drain(); await first;
        Assert.Null(metrics.Latest); Assert.Equal(0, metrics.Series(MetricKey.L0Files).Count);
    }
    private sealed class QueuedDispatcher : IUiDispatcher
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<Action> _queue = new();
        public TaskCompletionSource Queued { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Count => _queue.Count;
        public bool CheckAccess() => false;
        public void Post(Action action) { _queue.Enqueue(action); Queued.TrySetResult(); }
        public Task InvokeAsync(Action action)
        {
            TaskCompletionSource done = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Post(() => { try { action(); done.SetResult(); } catch (Exception error) { done.SetException(error); } }); return done.Task;
        }
        public void Drain() { while (_queue.TryDequeue(out Action? action)) { action(); } }
    }
    [Fact]
    public void Ring_wrap_search_and_append_have_fixed_storage()
    {
        MetricSeries series = new(MetricKey.L0Files, "1", 3);
        for (int i = 0; i < 5; i++) { series.Append(new(i, i)); }
        Assert.Equal(3, series.Count); Assert.Equal(2, series[0].UtcTicks); Assert.Equal(4, series.Latest!.Value.UtcTicks);
        Assert.Equal(1, series.FirstIndexAtOrAfter(3)); Assert.Equal(3, series.FirstIndexAtOrAfter(5));
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 5; i < 10000; i++) { series.Append(new(i, i)); }
        Assert.Equal(allocated, GC.GetAllocatedBytesForCurrentThread());
        long version = series.Version; series.Clear(); Assert.Equal(0, series.Count); Assert.Equal(version + 1, series.Version);
    }
    [Fact]
    public void Histogram_uses_windowed_percentiles_and_expires_old_observations()
    {
        LogHistogram histogram = new();
        for (int i = 0; i < 99; i++) { histogram.Record(0.001, 100); }
        histogram.Record(1, 100);
        Assert.InRange(histogram.Percentile(0.5, 100).Value, 0.0008, 0.0011);
        Assert.InRange(histogram.Percentile(0.999, 100).Value, 0.8, 1.1);
        Assert.True(double.IsNaN(histogram.Percentile(0.99, 160).Value));
    }
    [Fact]
    public async Task Projection_tracks_real_flush_compaction_gap_pause_and_session_change()
    {
        await using ServiceDatabase database = new(); Assert.True((await database.OpenAsync()).Succeeded);
        using LsmProjection projection = new(database.Session, database.Events, database.Dispatcher, TimeProvider.System);
        EngineMaintenance maintenance = new(database.Session);
        // Engine events reach the hub on a background consumer after the maintenance call returns; the
        // projection subscribed first, so once this handler sees a succeeded end the projection has it too.
        TaskCompletionSource flushEnded = new(TaskCreationOptions.RunContinuationsAsynchronously), compactionEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);
        database.Events.Received += value =>
        {
            if (value.Job?.Status != JobStatus.Succeeded) { return; }
            if (value.Kind == EngineEventKind.FlushEnd) { flushEnded.TrySetResult(); } else if (value.Kind == EngineEventKind.CompactionEnd) { compactionEnded.TrySetResult(); }
        };
        for (int round = 0; round < 3; round++)
        {
            await database.Session.RunAsync(async (db, ct) => { for (int i = 0; i < 100; i++) { await db.PutAsync(BitConverter.GetBytes(i), new byte[100], ct: ct); } return true; }, TestContext.Current.CancellationToken);
            Assert.True((await maintenance.FlushAsync(TestContext.Current.CancellationToken)).Succeeded);
        }
        Assert.True((await maintenance.CompactRangeAsync(null, null, TestContext.Current.CancellationToken)).Succeeded);
        await Task.WhenAll(flushEnded.Task, compactionEnded.Task).WaitAsync(TestContext.Current.CancellationToken);
        await projection.RefreshAsync(TestContext.Current.CancellationToken); Assert.NotNull(projection.Current); Assert.True(projection.Current.FileCount > 0);
        Assert.Equal(await database.Session.RunAsync((db, _) => db.DescribeCurrentVersion().Id, TestContext.Current.CancellationToken), projection.Current.VersionId);
        projection.IsLive = false; LsmTreeModel frozen = projection.Current;
        database.Events.OnEvent(new(1000000, DateTimeOffset.UtcNow, database.Session.Options.MetricsLabel, frozen.VersionId, EngineEventKind.WalRolled, null, null, new(20, 21), null));
        await projection.RefreshAsync(TestContext.Current.CancellationToken); Assert.Same(frozen, projection.Current); Assert.True(projection.EventsDropped > 0); Assert.True(projection.EventsObserved > 0);
        Assert.Contains(projection.History, span => span.Kind == JobSpanKind.Flush && span.End is not null && span.Status == JobStatus.Succeeded);
        Assert.Contains(projection.History, span => span.Kind == JobSpanKind.Compaction && span.End is not null && span.Status == JobStatus.Succeeded);
        Assert.Empty(projection.Current.Jobs);
        await database.Session.CloseAsync(TestContext.Current.CancellationToken); Assert.Null(projection.Current); Assert.Empty(projection.RecentEvents);
        Assert.True((await database.OpenAsync(OpenMode.OpenExisting)).Succeeded); projection.IsLive = true; await projection.RefreshAsync(TestContext.Current.CancellationToken); Assert.NotEqual(frozen.SessionId, projection.Current!.SessionId);
    }
    [Fact]
    public async Task Projection_retires_an_installed_trivial_move_whose_end_event_has_not_arrived()
    {
        await using ServiceDatabase database = new(); Assert.True((await database.OpenAsync()).Succeeded);
        using LsmProjection projection = new(database.Session, database.Events, database.Dispatcher, TimeProvider.System);
        EngineMaintenance maintenance = new(database.Session);
        await database.Session.RunAsync(async (db, ct) => { for (int i = 0; i < 100; i++) { await db.PutAsync(BitConverter.GetBytes(i), new byte[100], ct: ct); } return true; }, TestContext.Current.CancellationToken);
        Assert.True((await maintenance.FlushAsync(TestContext.Current.CancellationToken)).Succeeded);
        FileDescription flushed = await database.Session.RunAsync((db, _) => db.DescribeCurrentVersion().Files.Single(), TestContext.Current.CancellationToken);
        DateTimeOffset started = DateTimeOffset.UtcNow;
        Assert.True((await maintenance.CompactRangeAsync(null, null, TestContext.Current.CancellationToken)).Succeeded);
        FileDescription moved = await database.Session.RunAsync((db, _) => db.DescribeCurrentVersion().Files.Single(), TestContext.Current.CancellationToken);
        Assert.Equal(flushed.Number, moved.Number); Assert.NotEqual(flushed.Level, moved.Level);
        // The begin event of a trivial move whose end event is still queued (or was dropped): the input
        // file keeps its number after install, so only its level shows that the job finished.
        database.Events.OnEvent(new(1000000, started, database.Session.Options.MetricsLabel, 0, EngineEventKind.CompactionBegin,
            new(999, JobStatus.Running, [flushed], [], flushed.SizeBytes, 0, TimeSpan.Zero), null, null, null));
        await projection.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Empty(projection.Current!.Jobs);
    }
    [Fact]
    public async Task Maintenance_refuses_read_only_session()
    {
        await using ServiceDatabase database = new(); await database.OpenAsync(); await database.Session.CloseAsync(TestContext.Current.CancellationToken);
        await database.OpenAsync(OpenMode.OpenExisting, DatabaseOptionsModel.Default with { ReadOnly = true });
        EngineMaintenance maintenance = new(database.Session);
        Assert.False((await maintenance.FlushAsync(TestContext.Current.CancellationToken)).Succeeded); Assert.False((await maintenance.CompactRangeAsync(null, null, TestContext.Current.CancellationToken)).Succeeded);
    }
    [Fact]
    public async Task Metrics_filter_labels_calculate_deltas_pause_and_clear_on_reopen()
    {
        await using ServiceDatabase database = new(); await database.OpenAsync(options: DatabaseOptionsModel.Default with { MetricsLabel = "metrics-window-test" });
        FakeTimeProvider time = new();
        using MetricsService service = new(database.Session, database.Session, database.Events, database.Dispatcher, time);
        using Meter meter = new("Stratum.Engine", "1.0.0");
        Counter<long> counter = meter.CreateCounter<long>("stratum.write.operations"); Histogram<double> histogram = meter.CreateHistogram<double>("stratum.write.latency");
        KeyValuePair<string, object?> tag = new("stratum.database", database.Session.Options.MetricsLabel);
        using Meter unrelated = new("Other.Engine");
        unrelated.CreateCounter<long>("stratum.write.operations").Add(12345, tag);
        counter.Add(20, tag); counter.Add(999, new KeyValuePair<string, object?>("stratum.database", "different"));
        for (int i = 0; i < 100; i++) { histogram.Record(0.001, tag); }
        await TickAsync(service, time);
        Assert.Equal(20, service.Series(MetricKey.WriteOpsPerSecond).Latest!.Value.Value, 6);
        Assert.InRange(service.Series(MetricKey.WriteLatencyP99).Latest!.Value.Value, 0.0008, 0.0011);
        counter.Add(5, tag); await TickAsync(service, time); Assert.Equal(5, service.Series(MetricKey.WriteOpsPerSecond).Latest!.Value.Value, 6);
        service.IsPaused = true; int count = service.Series(MetricKey.L0Files).Count; counter.Add(10, tag); time.Advance(TimeSpan.FromSeconds(1), false); await service.SampleAsync(TestContext.Current.CancellationToken); Assert.True(service.IsPaused); Assert.Equal(count, service.Series(MetricKey.L0Files).Count);
        service.IsPaused = false; await TickAsync(service, time); Assert.Equal(0, service.Series(MetricKey.WriteOpsPerSecond).Latest!.Value.Value);
        await database.Session.CloseAsync(TestContext.Current.CancellationToken); counter.Add(1000, tag); await service.SampleAsync(TestContext.Current.CancellationToken); Assert.Null(service.Latest); Assert.False(service.IsSampling); Assert.Equal(0, service.Series(MetricKey.L0Files).Count);
        await database.OpenAsync(OpenMode.OpenExisting); Assert.Equal(0, service.Series(MetricKey.WriteOpsPerSecond).Count);
    }
    private static async Task TickAsync(MetricsService service, FakeTimeProvider time)
    {
        time.Advance(TimeSpan.FromSeconds(1), false);
        await service.SampleAsync(TestContext.Current.CancellationToken);
    }
    [Fact]
    public async Task Sst_live_standalone_entries_verification_and_damage()
    {
        await using ServiceDatabase database = new(); await database.OpenAsync(options: DatabaseOptionsModel.Default with { MetricsLabel = "metrics-window-test" });
        ulong number = await database.Session.RunAsync(async (db, ct) => { for (int i = 0; i < 100; i++) { await db.PutAsync(BitConverter.GetBytes(i), new byte[100], ct: ct); } await db.FlushAsync(ct); return db.DescribeCurrentVersion().Files[0].Number; }, TestContext.Current.CancellationToken);
        SstInspector inspector = new(database.Session, database.Session); InspectionOutcome<ISstInspectionSession> opened = await inspector.OpenLiveAsync(number, TestContext.Current.CancellationToken); Assert.True(opened.Succeeded);
        ISstInspectionSession live = opened.Value!; Assert.Equal(InspectionOrigin.LiveFile, live.Overview.Origin);
        SstBlockInfo block = live.Overview.Blocks.First(b => b.Kind == BlockKind.Data);
        SstEntryPage page = await live.ReadBlockAsync(block.Ordinal, 1, TestContext.Current.CancellationToken); Assert.Single(page.Entries); Assert.False(page.IsComplete); Assert.True((await live.VerifyAsync(TestContext.Current.CancellationToken)).IsValid);
        string copy = Path.Combine(database.Root, "copy.sst"); File.Copy(live.Overview.FilePath, copy);
        await database.Session.CloseAsync(TestContext.Current.CancellationToken); await Assert.ThrowsAsync<ObjectDisposedException>(() => live.ReadBlockAsync(block.Ordinal, cancellationToken: TestContext.Current.CancellationToken));
        await using ISstInspectionSession standalone = (await inspector.OpenFileAsync(copy, TestContext.Current.CancellationToken)).Value!; Assert.Equal(InspectionOrigin.Standalone, standalone.Overview.Origin); Assert.True((await standalone.VerifyAsync(TestContext.Current.CancellationToken)).IsValid);
        await using (FileStream stream = new(copy, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete)) { stream.Position = block.Handle.Offset; int first = stream.ReadByte(); stream.Position--; stream.WriteByte((byte)(first ^ 1)); }
        VerifyResult damaged = await standalone.VerifyAsync(TestContext.Current.CancellationToken); Assert.False(damaged.IsValid); Assert.Contains(damaged.Findings, f => f.Severity == FindingSeverity.Error);
    }
    [Fact]
    public async Task Log_fragment_map_torn_tail_and_manifest_edit()
    {
        await using ServiceDatabase database = new(); await database.OpenAsync(options: DatabaseOptionsModel.Default with { MetricsLabel = "metrics-window-test" });
        await database.Session.RunAsync(async (db, ct) => { await db.PutAsync("key"u8.ToArray(), new byte[100000], ct: ct); return true; }, TestContext.Current.CancellationToken);
        LogInspector inspector = new(database.Session, database.Session, database.Events); IReadOnlyList<LogFileItem> files = await inspector.ListLiveAsync(TestContext.Current.CancellationToken);
        await using ILogInspectionSession wal = (await inspector.OpenLiveAsync(files.Single(f => f.Role == LogFileRole.ActiveWal), TestContext.Current.CancellationToken)).Value!;
        Assert.Contains(wal.Overview.Records, r => r.Fragments.Count > 1); Assert.All(wal.Overview.BlockMap, s => Assert.InRange(s.Start + s.Length, 0, 32768));
        LogRecordInfo record = wal.Overview.Records.Single(); Assert.Equal(FragmentKind.First, record.Fragments[0].Kind); Assert.Equal(FragmentKind.Last, record.Fragments[^1].Kind);
        Assert.Equal(record.PhysicalBytes, record.Fragments.Sum(f => (long)f.Length)); Assert.Single(await wal.ReadEntriesAsync(0, TestContext.Current.CancellationToken)); Assert.True((await wal.VerifyAsync(TestContext.Current.CancellationToken)).IsValid);
        await using ILogInspectionSession manifest = (await inspector.OpenLiveAsync(files.Single(f => f.Kind == LogKind.Manifest), TestContext.Current.CancellationToken)).Value!;
        Assert.NotNull(await manifest.ReadVersionEditAsync(0, TestContext.Current.CancellationToken));
        string copy = Path.Combine(database.Root, "truncated.log"); File.Copy(wal.Overview.File.FilePath, copy);
        using (FileStream stream = new(copy, FileMode.Open, FileAccess.Write)) { stream.SetLength(stream.Length - 10); }
        await using ILogInspectionSession torn = (await inspector.OpenFileAsync(copy, TestContext.Current.CancellationToken)).Value!;
        Assert.Contains(torn.Overview.Findings, f => f.Severity == FindingSeverity.Error);
        string manifestCopy = Path.Combine(database.Root, "MANIFEST-999999"); File.Copy(manifest.Overview.File.FilePath, manifestCopy);
        using (FileStream stream = new(manifestCopy, FileMode.Open, FileAccess.Write)) { stream.SetLength(stream.Length - 1); }
        await using ILogInspectionSession manifestTail = (await inspector.OpenFileAsync(manifestCopy, TestContext.Current.CancellationToken)).Value!;
        Assert.Contains(manifestTail.Overview.Records, r => r.TornTail); Assert.True(manifestTail.Overview.DiscardBytes > 0); Assert.NotNull(manifestTail.Overview.DiscardOffset);
    }
}
