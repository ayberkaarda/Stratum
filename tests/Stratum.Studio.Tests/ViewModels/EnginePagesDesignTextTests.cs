using System.Globalization;
using Stratum.Studio.Controls;
using Stratum.Studio.Services.Engine;
using Stratum.Studio.Services.Inspection;
using Stratum.Studio.Services.Lsm;
using Stratum.Studio.Services.Metrics;
using Stratum.Studio.Services.Workloads;
using Stratum.Studio.Tests.Infrastructure;
using Stratum.Studio.ViewModels.Inspection;
using Stratum.Studio.ViewModels.Lsm;
using Stratum.Studio.ViewModels.Metrics;
using Stratum.Studio.ViewModels.Workloads;

namespace Stratum.Studio.Tests.ViewModels;

public sealed partial class EnginePagesViewModelTests
{
    [Theory]
    [InlineData("tr-TR")]
    [InlineData("de-DE")]
    public async Task Five_engine_pages_print_exact_design_text_in_every_culture(string culture)
    {
        CultureInfo previous = CultureInfo.CurrentCulture;
        CultureInfo previousUi = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            FakeDatabaseSession session = new(); session.OpenSession("database", "database");
            DesignInspection inspector = new();
            DateTimeOffset now = new(2026, 11, 29, 11, 47, 52, TimeSpan.Zero);
            ProjectionDouble projection = new()
            {
                Current = LsmTreeModel.Create(new(1, 1, 1, now, LsmShape.Default,
                    [new(1, 0, 100, "alpha"u8.ToArray(), "omega"u8.ToArray(), 14220118, 15031442)],
                    new(2, 0, 1024, [], 0, 2, StallState.Normal, 8, 12),
                    [new(411, EngineJobKind.Flush, [], 0, 33554432, now.AddSeconds(-0.9), null)])),
                History = [new(JobSpanKind.Slowdown, null, now.AddSeconds(-11.6), now, null, "L0 reached 8")],
                RecentEvents = [new(1, now.AddMilliseconds(123), EngineEventKind.FlushBegin, "flush")],
            };
            using LsmViewModel lsm = new(projection, new MaintenanceDouble(), inspector, session, new NavigationDouble(), new FixedTime(now));
            Assert.Equal("version 1 \u00b7 1 live files \u00b7 100 B \u00b7 bytewise comparer", lsm.Summary);
            Assert.Equal("0 observed \u00b7 0 dropped", lsm.EventsCaption);
            Assert.Equal("\u2013", Assert.Single(lsm.RunningJobs).Route);
            lsm.SelectedFileNumber = 1;
            Assert.Equal("14,220,118 \u2013 15,031,442", lsm.SelectedFile!.SequenceText);
            Assert.Equal("6,812 2.2%", lsm.SelectedFile.TombstonesText);
            Assert.Equal("Zstd 1 \u00b7 3.97\u00d7 data blocks", lsm.SelectedFile.CompressionText);
            Assert.Equal("32 MiB \u00b7 0.9 s", Assert.Single(lsm.RunningJobs).Detail);
            Assert.Equal("slowdown 11.6 s \u00b7 L0 reached 8", Assert.Single(lsm.Timeline.Stalls).Label);
            Assert.Equal("11:47:52", Assert.Single(lsm.Events).TimeText);

            MetricsDouble metrics = new(); metrics.Publish();
            Dictionary<MetricKey, double> values = new(metrics.Latest!.Values)
            {
                [MetricKey.WriteOpsPerSecond] = 48200,
                [MetricKey.ReadOpsPerSecond] = 112600,
                [MetricKey.WriteAmplification] = 3.64,
                [MetricKey.StallSecondsTotal] = 53.6,
            };
            metrics.Latest = metrics.Latest with { Values = values, CacheHits = 2416000, CacheRequests = 3000000, BloomUseful = 1234, BloomChecks = 5678 };
            FakeEngineMonitor monitor = new();
            monitor.Publish(new(1, now, 1, 1, StallState.Normal, false, null, 0, 1024, 0, 2, 4, 8, 12, 0, 0, 0, 0, 0, 0, 0, []));
            using MetricsViewModel dashboard = new(metrics, monitor, new FixedTime(now));
            Assert.Equal("Writes 48.2k/s \u00b7 reads 112.6k/s", dashboard.ThroughputHeadline);
            Assert.Equal("48.2k", dashboard.Tiles[0].Value);
            Assert.Equal("\u00d7", dashboard.Tiles[4].Unit);
            Assert.Equal("3.64", dashboard.Tiles[4].Value);
            Assert.Equal("53.6 s total", dashboard.StallTotalText);
            Assert.Equal("3.64\u00d7", dashboard.Amplification[0].Value);
            Assert.Equal("100%", dashboard.CacheHit.Value);
            metrics.Series(MetricKey.WriteLatencyP99).Append(new(now.UtcTicks, 0.00284));
            Assert.Equal("Write p99 2.84 ms", dashboard.LatencyHeadline);
            MetricSeries writes = metrics.Series(MetricKey.WriteOpsPerSecond);
            writes.Clear(); writes.Append(new(now.AddSeconds(-1).UtcTicks, 10)); writes.Append(new(now.UtcTicks, 0)); writes.Append(new(now.AddSeconds(2.1).UtcTicks, 0));
            metrics.Series(MetricKey.ReadOpsPerSecond).Clear();
            metrics.Latest = metrics.Latest with { At = now.AddSeconds(2.1) };
            Assert.Equal("Throughput fell to zero operations for 3.1 s at 11:47:52", dashboard.ThroughputHeadline);
            Assert.Equal("2,416,000 hits / 3,000,000 requests", dashboard.CacheHit.Detail);
            Assert.Equal("1,234 useful / 5,678 checks (since sampling started)", dashboard.BloomUseful.Detail);
            Assert.Collection(dashboard.PressureL0.Thresholds,
                t => Assert.Equal(new ChartThreshold(7, "7 trig", BadgeKind.Neutral), t),
                t => Assert.Equal(new ChartThreshold(8, "8 slow", BadgeKind.Slowdown), t),
                t => Assert.Equal(new ChartThreshold(12, "12 stop", BadgeKind.Stopped), t));
            Assert.True(dashboard.PressureL0.Lines[0].Stepped); Assert.True(dashboard.PressureL0.Lines[0].FillBelow);
            Assert.True(dashboard.PressureBytes.Lines[0].FillBelow); Assert.Equal(BadgeKind.Compaction, dashboard.PressureBytes.Lines[0].State);
            Assert.True(dashboard.PressureL0.ShowBands);

            await using SstInspectorViewModel sst = new(inspector, new FileDouble(), new NavigationDouble(), session);
            await sst.OnNavigatedToAsync(new SstTarget.Path("file.sst"), CancellationToken.None);
            Assert.Equal("33,344,102 bytes \u00b7 format version 1 \u00b7 blocks in write order, each followed by a 5-byte trailer", sst.LayoutCaption);
            Assert.Equal("378 KiB \u00b7 7 probes", sst.Bloom[0].Value);
            Assert.Equal("1.00 %", sst.Bloom[2].Value);
            Assert.Equal("alpha", sst.Properties.Single(p => p.Key == "Smallest key").Value);
            Assert.Equal("ff", sst.Properties.Single(p => p.Key == "Largest key").Value);
            Assert.Equal("31,823,228 + 1,024", sst.Footer.Single(p => p.Key == "Index").Value);
            Assert.Equal("3.97\u00d7", sst.Blocks[0].Ratio);
            Assert.Equal("data ratio 3.97\u00d7 \u00b7 1 block stored uncompressed", sst.BlocksCaption);
            Assert.Equal("data blocks 0 \u2013 30,470 \u00b7 29.98 MiB stored \u00b7 118.9 MiB uncompressed", Assert.Single(sst.Layout, s => s.Kind == FileLayoutKind.Data).Label);
            Assert.Equal("filter.key.xxh3 @31,436,167 \u00b7 387,056 B", sst.Layout.Single(s => s.Kind == FileLayoutKind.KeyFilter).Label);
            sst.SelectedBlock = sst.Blocks[1];
            Assert.Equal("data block 30,470", Assert.Single(sst.Layout, s => s.IsSelected).Label);
            Assert.Equal(2, sst.Layout.Count(s => s.Kind == FileLayoutKind.Data));
            Assert.Equal("alpha", sst.Entries[0].KeyText); Assert.Equal("ff", sst.Entries[1].KeyText);

            await using WalInspectorViewModel wal = new(inspector, new FileDouble(), new FileDouble(), session, new NavigationDouble());
            await wal.OnNavigatedToAsync(new LogTarget.Path("file.log"), CancellationToken.None);
            Assert.Equal("file.log", Assert.Single(wal.StandaloneFiles).Name);
            Assert.Equal("1 records captured", wal.Headline);
            Assert.Equal("1 records", wal.RecordsCaption);
            Assert.Equal("1 blocks \u00b7 0 fragments", wal.BlockMapCaption);
            wal.SelectedRecord = wal.Records[0];
            Assert.Equal("alpha", wal.Batch!.Entries[0].KeyText); Assert.Equal("403 B", wal.Batch.Entries[0].ValueText);
            Assert.Equal("ff", wal.Batch.Entries[1].KeyText);
            await wal.OnNavigatedToAsync(new LogTarget.Path("MANIFEST-000001"), CancellationToken.None);
            Assert.Equal("Valid", wal.StandaloneFiles[0].State.Text); Assert.Equal("Valid", wal.HeadlineBadge!.Text);
            await wal.OnNavigatedToAsync(new LogTarget.Path("file.log"), CancellationToken.None);
            Assert.Equal(2, wal.StandaloneFiles.Count);

            WorkloadDouble runner = new();
            WorkloadSpec spec = new(WorkloadKind.FillRandom, 70, SizeDistribution.Fixed(24), SizeDistribution.Fixed(100), 1000, 8, TimeSpan.FromSeconds(60), default, 42);
            await runner.RunAsync(spec, CancellationToken.None);
            runner.Progress = new(1, spec, TimeSpan.FromSeconds(10), 1843000, 1290000, 553000, 184300, null, null, 0.9, 4, 0, []);
            using WorkloadLabViewModel lab = new(runner, session, new NavigationDouble(), new FileDouble(), new FixedTime(now));
            Assert.Equal("Fill random", Assert.Single(lab.Results).Workload);
            Assert.Equal("1", lab.Results[0].OpsPerSecond);
            Assert.Equal("#1", lab.Results[0].Run);
            Assert.Equal("8", lab.Results[0].Workers);
            Assert.Equal("0:01", lab.Results[0].Duration);
            Assert.Equal("1", lab.Results[0].P99);
            Assert.Equal("1", lab.Results[0].P999);
            Assert.Equal("1", lab.Results[0].WriteAmp);
            Assert.Equal("0.0", lab.Results[0].Stall);
            await runner.RunAsync(spec, CancellationToken.None);
            Assert.Equal("1 versus 1 ops/s \u00b7 difference 0 ops/s", lab.ComparisonText);
            Assert.Equal("184.3k", lab.LiveTiles[0].Value); Assert.Equal("/s", lab.LiveTiles[0].Unit);
            Assert.Equal("129.0k reads \u00b7 55.3k writes", lab.LiveTiles[0].Detail);
            Assert.Equal("0.9", lab.LiveTiles[3].Value);
        }
        finally { CultureInfo.CurrentCulture = previous; CultureInfo.CurrentUICulture = previousUi; }
    }

    [Fact]
    public void Metric_series_chart_contract_tracks_wrapping_and_clear()
    {
        MetricSeries series = new(MetricKey.L0Files, "", 2); IChartSeries chart = Assert.IsAssignableFrom<IChartSeries>(series);
        series.Append(new(1, 4)); series.Append(new(2, 8)); series.Append(new(3, 12));
        Assert.Equal(2, chart.Count); Assert.Equal(3, chart.Version); Assert.Equal(2, chart.TicksAt(0)); Assert.Equal(12, chart.ValueAt(1));
        series.Clear(); Assert.Equal(0, chart.Count); Assert.Equal(4, chart.Version);
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class DesignInspection : ISstInspector, ILogInspector
    {
        public Task<InspectionOutcome<ISstInspectionSession>> OpenLiveAsync(ulong fileNumber, CancellationToken cancellationToken = default) => OpenFileAsync("file.sst", cancellationToken);
        public Task<InspectionOutcome<ISstInspectionSession>> OpenFileAsync(string path, CancellationToken cancellationToken = default) => Task.FromResult(new InspectionOutcome<ISstInspectionSession>(new DesignSst(), null));
        public Task<IReadOnlyList<LogFileItem>> ListLiveAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<LogFileItem>>([]);
        public Task<InspectionOutcome<ILogInspectionSession>> OpenLiveAsync(LogFileItem file, CancellationToken cancellationToken = default) => ((ILogInspector)this).OpenFileAsync(file.FilePath, cancellationToken);
        Task<InspectionOutcome<ILogInspectionSession>> ILogInspector.OpenFileAsync(string path, CancellationToken cancellationToken) => Task.FromResult(new InspectionOutcome<ILogInspectionSession>(new DesignLog(path), null));
    }

    private sealed class DesignSst : ISstInspectionSession
    {
        public SstOverview Overview { get; } = new(1, "file.sst", "file.sst", 1, 0, InspectionOrigin.Standalone, 33344102,
            new(1, 0, true, new(31823228, 1024), new(31824257, 512), new(33344054, 48)),
            new(309644, 6812, "alpha"u8.ToArray(), new byte[] { 255 }, 14220118, 15031442, 0, 0, "bytewise", "Zstd 1", null, DateTimeOffset.UnixEpoch, 30471, 10, [], 14, 14),
            [new(0, new(0, 31432066), BlockKind.Data, BlockCompression.Zstd, 31432066, 124670362, ChecksumStatus.Valid),
             new(30470, new(31432071, 4091), BlockKind.Data, BlockCompression.None, 4091, 4091, ChecksumStatus.Valid),
             new(30471, new(31436167, 387056), BlockKind.KeyFilter, BlockCompression.None, 387056, 387056, ChecksumStatus.Valid)], [], new(3096448, 7, 0, 0, null, 0.01));
        public Task<SstEntryPage> ReadBlockAsync(int blockOrdinal, int maxEntries = 512, CancellationToken cancellationToken = default) => Task.FromResult(new SstEntryPage(blockOrdinal, [new(0, "alpha"u8.ToArray(), new byte[403], 1, EntryType.Put), new(1, new byte[] { 255 }, ReadOnlyMemory<byte>.Empty, 2, EntryType.Delete)], true));
        public Task<VerifyResult> VerifyAsync(CancellationToken cancellationToken = default) => Task.FromResult(new VerifyResult(true, true, 1, 0, 0, []));
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class DesignLog(string path) : ILogInspectionSession
    {
        public LogOverview Overview { get; } = new(1, new(path, Path.GetFileName(path), path.StartsWith("MANIFEST", StringComparison.Ordinal) ? LogKind.Manifest : LogKind.Wal, LogFileRole.Standalone, null, 1000, null), 1000,
            [new(0, 0, 1000, ChecksumStatus.Valid, false, 1, 2, [], [])], [], [], null, 0, false);
        public Task<IReadOnlyList<LogEntryInfo>> ReadEntriesAsync(int recordOrdinal, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<LogEntryInfo>>([new(0, EntryType.Put, "alpha"u8.ToArray(), new byte[403], 1), new(1, EntryType.Delete, new byte[] { 255 }, ReadOnlyMemory<byte>.Empty, 2)]);
        public Task<VersionEditInfo?> ReadVersionEditAsync(int recordOrdinal, CancellationToken cancellationToken = default) => Task.FromResult<VersionEditInfo?>(null);
        public Task<VerifyResult> VerifyAsync(CancellationToken cancellationToken = default) => Task.FromResult(new VerifyResult(true, true, 1, 0, 0, []));
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}


