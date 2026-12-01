using System.Text;
using System.Text.Json;
using Stratum.Studio.Services.Engine;
using Stratum.Studio.Services.Inspection;
using Stratum.Studio.Services.Lsm;
using Stratum.Studio.Services.Metrics;
using Stratum.Studio.Services.Navigation;
using Stratum.Studio.Services.Ui;
using Stratum.Studio.Services.Workloads;
using Stratum.Studio.Tests.Controls;
using Stratum.Studio.Tests.Lsm;

namespace Stratum.Studio.Tests.Views;

/// <summary>LSM projection double serving the design sample.</summary>
internal sealed class FakeLsmProjection : ILsmProjection
{
    public LsmTreeModel? Current { get; set; }

    public bool IsLive { get; set; } = true;

    public IReadOnlyList<JobSpan> History { get; set; } = [];

    public IReadOnlyList<EngineEventItem> RecentEvents { get; set; } = [];

    public long EventsObserved { get; set; }

    public long EventsDropped { get; set; }

    public event EventHandler? Changed;

    public static FakeLsmProjection Design()
    {
        DateTimeOffset now = LsmSamples.Now;
        List<JobSpan> history = [];
        foreach (double ago in new[] { 291, 249, 208, 167, 124, 85, 50.9 })
        {
            history.Add(new JobSpan(JobSpanKind.Flush, null, now - TimeSpan.FromSeconds(ago), now - TimeSpan.FromSeconds(ago - 1.4), JobStatus.Succeeded, "flush"));
        }

        foreach ((double ago, double seconds) in new[] { (284.0, 22.0), (240, 9), (226, 31), (150, 12), (120, 26), (78, 14), (43, 12.3) })
        {
            history.Add(new JobSpan(JobSpanKind.Compaction, null, now - TimeSpan.FromSeconds(ago), now - TimeSpan.FromSeconds(ago - seconds), JobStatus.Succeeded, "L1 → L2"));
        }

        history.Add(new JobSpan(JobSpanKind.Flush, 411, now - TimeSpan.FromSeconds(0.9), null, JobStatus.Running, "000133.log"));
        history.Add(new JobSpan(JobSpanKind.Compaction, 412, now - TimeSpan.FromSeconds(4.1), null, JobStatus.Running, "L1 → L2 · 12 inputs"));
        history.Add(new JobSpan(JobSpanKind.Slowdown, null, now - TimeSpan.FromSeconds(206.7), now - TimeSpan.FromSeconds(195.1), null, "L0 reached 8"));
        return new FakeLsmProjection
        {
            Current = LsmTreeModel.Create(LsmSamples.Design()),
            History = history,
            EventsObserved = 88_412,
            RecentEvents =
            [
                new EngineEventItem(88_412, now - TimeSpan.FromSeconds(1), EngineEventKind.FlushBegin, "job 411 · immutable 000133.log · 32.0 MiB"),
                new EngineEventItem(88_411, now - TimeSpan.FromSeconds(1), EngineEventKind.WalRolled, "000133 → 000135"),
                new EngineEventItem(88_410, now - TimeSpan.FromSeconds(4), EngineEventKind.CompactionBegin, "job 412 · L1→L2 · 12 inputs, 369.2 MiB"),
                new EngineEventItem(88_408, now - TimeSpan.FromSeconds(50), EngineEventKind.FlushEnd, "job 409 · 000134.sst · 30.4 MiB · 1.42 s · Succeeded"),
                new EngineEventItem(88_395, now - TimeSpan.FromSeconds(195), EngineEventKind.StallChanged, "Slowdown → Normal · L0 files 4 < 8"),
            ],
        };
    }

    public void Publish() => Changed?.Invoke(this, EventArgs.Empty);

    public Task RefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
}

/// <summary>Maintenance double that records calls.</summary>
internal sealed class FakeMaintenance : IEngineMaintenance
{
    public int Flushes { get; private set; }

    public int Compactions { get; private set; }

    public Task<MaintenanceOutcome> FlushAsync(CancellationToken cancellationToken = default)
    {
        Flushes++;
        return Task.FromResult(new MaintenanceOutcome(true, null));
    }

    public Task<MaintenanceOutcome> CompactRangeAsync(ReadOnlyMemory<byte>? start, ReadOnlyMemory<byte>? end, CancellationToken cancellationToken = default)
    {
        Compactions++;
        return Task.FromResult(new MaintenanceOutcome(true, null));
    }
}

/// <summary>Navigation double that records requests.</summary>
internal sealed class FakeNavigation : INavigationService
{
    public List<(PageKey Key, object? Parameter)> Requests { get; } = [];

    public PageViewModel? CurrentPage => null;

    public event EventHandler? Navigated;

    public event EventHandler? AvailabilityChanged;

    public bool CanNavigate(PageKey key) => true;

    public Task<bool> NavigateAsync(PageKey key, object? parameter = null, CancellationToken cancellationToken = default)
    {
        Requests.Add((key, parameter));
        Navigated?.Invoke(this, EventArgs.Empty);
        AvailabilityChanged?.Invoke(this, EventArgs.Empty);
        return Task.FromResult(true);
    }
}

/// <summary>File dialogs that answer with fixed results.</summary>
internal sealed class FakeFileDialogs : IFilePicker, IFileSaver
{
    public string? NextPath { get; set; }

    public MemoryStream Saved { get; } = new();

    public Task<string?> PickFileAsync(string title, IReadOnlyList<FileFilter> filters, CancellationToken cancellationToken = default) =>
        Task.FromResult(NextPath);

    public Task<Stream?> CreateAsync(string title, string suggestedName, FileFilter filter, CancellationToken cancellationToken = default) =>
        Task.FromResult<Stream?>(new NonClosingStream(Saved));

    private sealed class NonClosingStream(Stream inner) : Stream
    {
        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => inner.Length;

        public override long Position { get => inner.Position; set => inner.Position = value; }

        public override void Flush() => inner.Flush();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
    }
}

/// <summary>Metrics double holding the chart samples of the design.</summary>
internal sealed class FakeMetricsService : IMetricsService
{
    private readonly Dictionary<MetricKey, MetricSeries> _series = [];

    public FakeMetricsService()
    {
        foreach (MetricKey key in Enum.GetValues<MetricKey>())
        {
            _series[key] = new MetricSeries(key, "1", 3600);
        }
    }

    public TimeSpan SampleInterval => TimeSpan.FromSeconds(1);

    public TimeSpan Retention => TimeSpan.FromHours(1);

    public TimeSpan LatencyWindow => TimeSpan.FromSeconds(60);

    public string MeterName => "Stratum.Engine";

    public string MeterVersion => "1.0.0";

    public bool IsSampling => true;

    public bool IsPaused { get; set; }

    public IReadOnlyList<StallInterval> Stalls { get; private set; } = [];

    public MetricsSnapshot? Latest { get; private set; }

    public event EventHandler? Sampled;

    public MetricSeries Series(MetricKey key) => _series[key];

    /// <summary>Fills fifteen minutes of one-second samples shaped like the metrics design and raises <see cref="Sampled"/>.</summary>
    public void FillDesign()
    {
        (TestSeries writes, TestSeries reads) = ChartSamples.Throughput();
        TestSeries[] latency = ChartSamples.Latency();
        (TestSeries l0, TestSeries pending) = ChartSamples.Pressure();
        Copy(writes, MetricKey.WriteOpsPerSecond);
        Copy(reads, MetricKey.ReadOpsPerSecond);
        for (int index = 0; index < 4; index++)
        {
            Copy(latency[index], MetricKey.WriteLatencyP50 + index);
            Copy(latency[index], MetricKey.ReadLatencyP50 + index, 0.15);
            Copy(latency[index], MetricKey.IteratorLatencyP50 + index, 0.02);
        }

        Copy(l0, MetricKey.L0Files);
        Copy(pending, MetricKey.PendingCompactionBytes);
        Dictionary<MetricKey, double> latest = new()
        {
            [MetricKey.WriteOpsPerSecond] = 48_200,
            [MetricKey.ReadOpsPerSecond] = 112_600,
            [MetricKey.WriteLatencyP99] = 0.00284,
            [MetricKey.ReadLatencyP99] = 0.000412,
            [MetricKey.WriteAmplification] = 7.4,
            [MetricKey.ReadAmplification] = 2.1,
            [MetricKey.SpaceAmplification] = 1.18,
            [MetricKey.CacheHitRatio] = 0.934,
            [MetricKey.BloomUsefulRatio] = 0.978,
            [MetricKey.L0Files] = 4,
            [MetricKey.StallSecondsTotal] = 53.6,
            [MetricKey.PendingCompactionBytes] = 412.0 * 1024 * 1024,
        };
        Ramp(MetricKey.WriteAmplification, 7.1, 7.4, 0.05);
        Ramp(MetricKey.ReadAmplification, 2.2, 2.1, 0.06);
        Ramp(MetricKey.SpaceAmplification, 1.16, 1.18, 0.01);
        Latest = new MetricsSnapshot(1, ChartSamples.Now, latest, 2_587_000, 2_416_000, 2_410_000, 2_357_000, true, ChartSamples.Now - TimeSpan.FromHours(2));
        Stalls =
        [
            new StallInterval(ChartSamples.At(306), ChartSamples.At(329), StallState.Slowdown, "L0 reached 8"),
            new StallInterval(ChartSamples.At(329), ChartSamples.At(331), StallState.Stopped, "L0 reached 12"),
            new StallInterval(ChartSamples.At(331), ChartSamples.At(348), StallState.Slowdown, "L0 reached 8"),
            new StallInterval(ChartSamples.At(694), ChartSamples.At(706), StallState.Slowdown, "L0 reached 8"),
        ];
        Sampled?.Invoke(this, EventArgs.Empty);
    }

    private void Copy(TestSeries source, MetricKey key, double scale = 1)
    {
        MetricSeries target = _series[key];
        target.Clear();
        for (int index = 0; index < source.Count; index++)
        {
            target.Append(new MetricPoint(source.TicksAt(index), source.ValueAt(index) * scale));
        }
    }

    private void Ramp(MetricKey key, double from, double to, double jitter)
    {
        Random random = new((int)key);
        MetricSeries target = _series[key];
        target.Clear();
        for (int second = 0; second <= 900; second++)
        {
            double value = from + ((to - from) * second / 900) + ((random.NextDouble() - 0.5) * jitter);
            target.Append(new MetricPoint(ChartSamples.At(second).UtcTicks, second == 900 ? to : value));
        }
    }
}

/// <summary>SSTable inspector double serving one design-like table.</summary>
internal sealed class FakeSstInspector : ISstInspector
{
    public List<string> Opened { get; } = [];

    public static SstOverview DesignOverview(InspectionOrigin origin)
    {
        const long Bytes = 33_344_102;
        List<SstBlockInfo> blocks = new(30_475);
        Random random = new(18_208);
        long offset = 0;
        for (int index = 0; index < 30_471; index++)
        {
            bool raw = index == 18_209;
            long stored = raw ? 4_195 : 940 + random.Next(0, 230);
            long uncompressed = raw ? 4_195 : 4_150 + random.Next(0, 350);
            blocks.Add(new SstBlockInfo(index, new ByteRange(offset, stored), BlockKind.Data, raw ? BlockCompression.None : BlockCompression.Zstd,
                stored, uncompressed, index < 18_214 ? ChecksumStatus.Valid : ChecksumStatus.NotChecked));
            offset += stored + 5;
        }

        blocks.Add(new SstBlockInfo(30_471, new ByteRange(31_436_167, 387_056), BlockKind.KeyFilter, BlockCompression.None, 387_056, 387_056, ChecksumStatus.Valid));
        blocks.Add(new SstBlockInfo(30_472, new ByteRange(31_823_228, 412), BlockKind.Properties, BlockCompression.None, 412, 412, ChecksumStatus.Valid));
        blocks.Add(new SstBlockInfo(30_473, new ByteRange(31_823_645, 61), BlockKind.Metaindex, BlockCompression.None, 61, 61, ChecksumStatus.Valid));
        blocks.Add(new SstBlockInfo(30_474, new ByteRange(31_823_711, 1_520_334), BlockKind.Index, BlockCompression.None, 1_520_334, 1_520_334, ChecksumStatus.Valid));
        SstFooterInfo footer = new(1, 0x5453535441525453, true, new ByteRange(31_823_711, 1_520_334), new ByteRange(31_823_645, 61), new ByteRange(33_344_050, 52));
        SstPropertiesInfo properties = new(309_644, 6_812, Encoding.UTF8.GetBytes("evt/2026-11-14T03:22:08Z/dev-0193"),
            Encoding.UTF8.GetBytes("evt/2026-11-15T19:47:51Z/dev-0027"), 14_220_118, 15_031_442, 12_695_404, 118_710_144, "stratum.bytewise", "zstd",
            null, new DateTimeOffset(2026, 11, 29, 22, 41, 7, 312, TimeSpan.Zero), 30_471, 10, [], 14, 14);
        List<SstIndexEntryInfo> separators = [];
        for (int entry = 0; entry < 24; entry++)
        {
            separators.Add(new SstIndexEntryInfo(entry, Encoding.UTF8.GetBytes($"evt/2026-11-15T03:{entry:D2}:00Z/dev-0{entry:D3}"),
                new ByteRange(entry * 1100L, 1080), entry));
        }

        return new SstOverview(1, Path.Combine("stratum", "telemetry-db", "000082.sst"), "000082.sst", 82, 2, origin, Bytes, footer, properties,
            blocks, separators, new SstBloomInfo(3_096_440, 7, 0, 0, null, 0.0082));
    }

    public Task<InspectionOutcome<ISstInspectionSession>> OpenLiveAsync(ulong fileNumber, CancellationToken cancellationToken = default)
    {
        Opened.Add("live " + fileNumber);
        return Task.FromResult(new InspectionOutcome<ISstInspectionSession>(new Session(DesignOverview(InspectionOrigin.LiveFile)), null));
    }

    public Task<InspectionOutcome<ISstInspectionSession>> OpenFileAsync(string path, CancellationToken cancellationToken = default)
    {
        Opened.Add(path);
        return Task.FromResult(new InspectionOutcome<ISstInspectionSession>(new Session(DesignOverview(InspectionOrigin.Standalone)), null));
    }

    private sealed class Session(SstOverview overview) : ISstInspectionSession
    {
        public SstOverview Overview { get; } = overview;

        public Task<SstEntryPage> ReadBlockAsync(int blockOrdinal, int maxEntries = 512, CancellationToken cancellationToken = default)
        {
            List<SstEntryInfo> entries = [];
            int[] devices = [198, 308, 548, 566, 692, 583, 690, 831, 902, 917, 940, 955, 971, 988, 993, 997, 999];
            for (int index = 0; index < devices.Length; index++)
            {
                bool delete = index == 5;
                entries.Add(new SstEntryInfo(index, Encoding.UTF8.GetBytes($"evt/2026-11-15T03:36:{(index < 5 ? 13 : 14)}Z/dev-0{devices[index]:D3}"),
                    delete ? ReadOnlyMemory<byte>.Empty : new byte[394 + (index * 3)], 14_889_546UL - ((ulong)index * 11_327), delete ? EntryType.Delete : EntryType.Put));
            }

            return Task.FromResult(new SstEntryPage(blockOrdinal, entries, true));
        }

        public Task<VerifyResult> VerifyAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new VerifyResult(true, true, 1, Overview.CapturedBytes, 0, []));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

/// <summary>Log inspector double: two live WALs, the manifest and a standalone segment with a torn tail.</summary>
internal sealed class FakeLogInspector : ILogInspector
{
    private const int Block = 32 * 1024;
    private const int Header = 7;

    public static IReadOnlyList<LogFileItem> Live { get; } =
    [
        new LogFileItem(Path.Combine("telemetry-db", "000135.log"), "000135.log", LogKind.Wal, LogFileRole.ActiveWal, 135, 14_890_000, null),
        new LogFileItem(Path.Combine("telemetry-db", "000133.log"), "000133.log", LogKind.Wal, LogFileRole.ImmutableWal, 133, 35_230_000, 411),
        new LogFileItem(Path.Combine("telemetry-db", "MANIFEST-000117"), "MANIFEST-000117", LogKind.Manifest, LogFileRole.Manifest, 117, 1_258_000, null),
    ];

    public Task<IReadOnlyList<LogFileItem>> ListLiveAsync(CancellationToken cancellationToken = default) => Task.FromResult(Live);

    public Task<InspectionOutcome<ILogInspectionSession>> OpenLiveAsync(LogFileItem file, CancellationToken cancellationToken = default) =>
        Task.FromResult(new InspectionOutcome<ILogInspectionSession>(new Session(Build(file, torn: false)), null));

    public Task<InspectionOutcome<ILogInspectionSession>> OpenFileAsync(string path, CancellationToken cancellationToken = default)
    {
        LogFileItem file = new(path, Path.GetFileName(path), LogKind.Wal, LogFileRole.Standalone, 98, 1_021_744, null);
        return Task.FromResult(new InspectionOutcome<ILogInspectionSession>(new Session(Build(file, torn: true)), null));
    }

    /// <summary>Lays out records with the framing of FORMAT 5.1: 32 KiB blocks, 7-byte headers, tails under 7 bytes padded.</summary>
    public static LogOverview Build(LogFileItem file, bool torn)
    {
        const long Capacity = 1_021_744;
        long tornAt = torn ? 1_019_734 : Capacity;
        Random random = new(98);
        List<LogRecordInfo> records = [];
        List<LogBlockSegment> segments = [];
        long position = 0;
        ulong sequence = 17_400_000;
        while (position < tornAt)
        {
            int ordinal = records.Count;
            bool big = ordinal == 420;
            long payload = big ? 70_000 : 900 + random.Next(0, 1_600);
            long start = position;
            List<LogFragment> fragments = [];
            long remaining = payload;
            bool first = true;
            while (remaining > 0 && position < tornAt)
            {
                long left = Block - (position % Block);
                if (left < Header)
                {
                    Add(segments, position, left, FragmentKind.Padding, null);
                    position += left;
                    continue;
                }

                long length = Math.Min(left - Header, remaining);
                remaining -= length;
                FragmentKind kind = first && remaining == 0 ? FragmentKind.Full : first ? FragmentKind.First : remaining == 0 ? FragmentKind.Last : FragmentKind.Middle;
                fragments.Add(new LogFragment(position, (int)(length + Header), kind));
                Add(segments, position, length + Header, kind, ordinal);
                position += length + Header;
                first = false;
            }

            int operations = big ? 168 : 2 + random.Next(0, 5);
            records.Add(new LogRecordInfo(ordinal, start, position - start, ChecksumStatus.Valid, false, sequence, operations, fragments, []));
            sequence += (ulong)operations;
        }

        List<FindingInfo> findings = [];
        if (torn)
        {
            Add(segments, tornAt, Capacity - tornAt, FragmentKind.TornTail, records.Count);
            records.Add(new LogRecordInfo(records.Count, tornAt, Capacity - tornAt, ChecksumStatus.Invalid, true, null, 0,
                [new LogFragment(tornAt, (int)(Capacity - tornAt), FragmentKind.TornTail)], []));
            findings.Add(new FindingInfo(FindingSeverity.Warning, "wal.torn-tail", file.FileName, tornAt, Capacity - tornAt,
                "The last record is incomplete; recovery stops before it."));
        }

        return new LogOverview(1, file, Capacity, records, segments, findings, torn ? tornAt : null, torn ? Capacity - tornAt : 0, false);
    }

    private static void Add(List<LogBlockSegment> segments, long offset, long length, FragmentKind kind, int? ordinal)
    {
        while (length > 0)
        {
            int block = (int)(offset / Block);
            int start = (int)(offset % Block);
            int take = (int)Math.Min(length, Block - start);
            segments.Add(new LogBlockSegment(block, start, take, kind, ordinal));
            offset += take;
            length -= take;
        }
    }

    private sealed class Session(LogOverview overview) : ILogInspectionSession
    {
        public LogOverview Overview { get; } = overview;

        public Task<IReadOnlyList<LogEntryInfo>> ReadEntriesAsync(int recordOrdinal, CancellationToken cancellationToken = default)
        {
            List<LogEntryInfo> entries = [];
            int[] devices = [244, 193, 882, 79, 37242, 370, 238, 267, 728, 49014, 872];
            for (int index = 0; index < devices.Length; index++)
            {
                bool delete = devices[index] > 10_000;
                byte[] key = Encoding.UTF8.GetBytes(delete ? $"sess/{devices[index]}/token" : $"evt/2026-11-28T22:58:4{2 + (index / 5)}Z/dev-0{devices[index]:D3}");
                entries.Add(new LogEntryInfo(index, delete ? EntryType.Delete : EntryType.Put, key, delete ? ReadOnlyMemory<byte>.Empty : new byte[380 + (index * 5)],
                    17_414_196UL + (ulong)index));
            }

            return Task.FromResult<IReadOnlyList<LogEntryInfo>>(entries);
        }

        public Task<VersionEditInfo?> ReadVersionEditAsync(int recordOrdinal, CancellationToken cancellationToken = default) =>
            Task.FromResult<VersionEditInfo?>(null);

        public Task<VerifyResult> VerifyAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new VerifyResult(true, Overview.Findings.Count == 0, 1, Overview.CapturedBytes, Overview.DiscardBytes, Overview.Findings));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

/// <summary>Workload runner double with the runs of the design and a run in progress.</summary>
internal sealed class FakeWorkloadRunner : IWorkloadRunner
{
    private static readonly WorkloadSpec Mixed = new(WorkloadKind.Mixed, 70, SizeDistribution.Fixed(24),
        new SizeDistribution(SizeDistributionKind.Uniform, 100, 1024), 10_000_000, 8, TimeSpan.FromSeconds(60), SyncMode.Interval, 14);

    public WorkloadRunState State { get; set; } = WorkloadRunState.Idle;

    public WorkloadProgress? Progress { get; set; }

    public IReadOnlyList<WorkloadResult> Results { get; set; } = [];

    public event EventHandler? Changed;

    public int Drains { get; private set; }

    public void Design()
    {
        DateTimeOffset now = LsmSamples.Now;
        static LatencySummary Ms(double p50, double p99, double p999) => new(p50 / 1000, p99 / 1000, p999 / 1000, 1000);
        WorkloadSpec Spec(WorkloadKind kind, int workers, int seconds, int read = 0) => Mixed with { Kind = kind, Workers = workers, Duration = TimeSpan.FromSeconds(seconds), ReadPercent = read };
        Results =
        [
            new WorkloadResult(13, Spec(WorkloadKind.FillRandom, 8, 60), "lab-scratch", now - TimeSpan.FromMinutes(3), TimeSpan.FromSeconds(60), WorkloadRunState.Succeeded,
                3_684_120, 0, 3_684_120, 4_420_000_000, 61_402, null, Ms(0.31, 3.9, 11.2), 8.1, 4.2, null),
            new WorkloadResult(12, Spec(WorkloadKind.FillSequential, 8, 60), "lab-scratch", now - TimeSpan.FromMinutes(6), TimeSpan.FromSeconds(60), WorkloadRunState.Succeeded,
                8_550_000, 0, 8_550_000, 9_500_000_000, 142_800, null, Ms(0.2, 0.9, 2.4), 2.0, 0, null),
            new WorkloadResult(11, Spec(WorkloadKind.ReadRandom, 16, 60), "lab-scratch", now - TimeSpan.FromMinutes(9), TimeSpan.FromSeconds(60), WorkloadRunState.Succeeded,
                24_156_000, 24_156_000, 0, 0, 402_600, Ms(0.05, 0.21, 0.88), null, null, 0, null),
            new WorkloadResult(8, Spec(WorkloadKind.Mixed, 8, 60, 50), "lab-scratch", now - TimeSpan.FromMinutes(20), TimeSpan.FromSeconds(22), WorkloadRunState.Canceled,
                3_278_000, 1_639_000, 1_639_000, 1_100_000_000, 149_000, Ms(0.06, 0.4, 1.2), Ms(0.4, 2.6, 7.7), 5.8, 0, null),
        ];
        Random random = new(14);
        List<double> throughput = [];
        for (int second = 0; second < 41; second++)
        {
            throughput.Add(Math.Min(1, second / 4.0) * (176_000 + (random.NextDouble() * 14_000)));
        }

        Progress = new WorkloadProgress(14, Mixed, TimeSpan.FromSeconds(41), 7_556_300, 5_289_000, 2_267_300, 184_300, Ms(0.06, 0.52, 1.4),
            Ms(0.44, 3.1, 7.9), 0, 3, 0, throughput);
        State = WorkloadRunState.Running;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public IReadOnlyList<WorkloadIssue> Validate(WorkloadSpec spec, bool sessionIsReadOnly) => [];

    public Task<WorkloadResult> RunAsync(WorkloadSpec spec, CancellationToken cancellationToken = default) =>
        Task.FromResult(new WorkloadResult(15, spec, "lab-scratch", LsmSamples.Now, spec.Duration, WorkloadRunState.Succeeded, 0, 0, 0, 0, 0, null, null, null, 0, null));

    public void Drain() => Drains++;

    public void WriteJson(IReadOnlyList<WorkloadResult> results, Utf8JsonWriter writer)
    {
        ArgumentNullException.ThrowIfNull(results);
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteStartArray();
        foreach (WorkloadResult result in results)
        {
            writer.WriteStartObject();
            writer.WriteNumber("run", result.RunNumber);
            writer.WriteString("database", result.DatabaseName);
            writer.WriteNumber("opsPerSecond", result.OpsPerSecond);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }
}
