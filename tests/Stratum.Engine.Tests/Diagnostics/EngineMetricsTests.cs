using System.Diagnostics.Metrics;
using Stratum.Engine.Diagnostics;

namespace Stratum.Engine.Tests.Diagnostics;

public sealed class EngineMetricsTests
{
    private static readonly (string Name, string Unit, string Kind)[] Expected =
    [
        ("stratum.write.latency", "s", "Histogram`1:Double"),
        ("stratum.read.latency", "s", "Histogram`1:Double"),
        ("stratum.iterator.move.latency", "s", "Histogram`1:Double"),
        ("stratum.write.operations", "{operation}", "Counter`1:Int64"),
        ("stratum.read.operations", "{operation}", "Counter`1:Int64"),
        ("stratum.iterator.entries", "{entry}", "Counter`1:Int64"),
        ("stratum.write.user.bytes", "By", "Counter`1:Int64"),
        ("stratum.wal.bytes", "By", "Counter`1:Int64"),
        ("stratum.flush.bytes", "By", "Counter`1:Int64"),
        ("stratum.compaction.read.bytes", "By", "Counter`1:Int64"),
        ("stratum.compaction.write.bytes", "By", "Counter`1:Int64"),
        ("stratum.write.amplification", "1", "ObservableGauge`1:Double"),
        ("stratum.read.amplification", "1", "ObservableGauge`1:Double"),
        ("stratum.space.amplification", "1", "ObservableGauge`1:Double"),
        ("stratum.cache.requests", "{request}", "ObservableCounter`1:Int64"),
        ("stratum.cache.hits", "{hit}", "ObservableCounter`1:Int64"),
        ("stratum.cache.hit.ratio", "1", "ObservableGauge`1:Double"),
        ("stratum.cache.resident.bytes", "By", "ObservableGauge`1:Int64"),
        ("stratum.cache.pinned.bytes", "By", "ObservableGauge`1:Int64"),
        ("stratum.table.cache.entries", "{entry}", "ObservableGauge`1:Int64"),
        ("stratum.table.cache.metadata.bytes", "By", "ObservableGauge`1:Int64"),
        ("stratum.bloom.checks", "{check}", "Counter`1:Int64"),
        ("stratum.bloom.useful", "{rejection}", "Counter`1:Int64"),
        ("stratum.bloom.useful.ratio", "1", "ObservableGauge`1:Double"),
        ("stratum.stall.duration", "s", "Counter`1:Double"),
        ("stratum.stall.transitions", "{transition}", "Counter`1:Int64"),
        ("stratum.l0.files", "{file}", "ObservableGauge`1:Int64"),
        ("stratum.compaction.pending.bytes", "By", "ObservableGauge`1:Int64"),
        ("stratum.memtable.bytes", "By", "ObservableGauge`1:Int64"),
        ("stratum.memtable.immutable.count", "{table}", "ObservableGauge`1:Int64"),
        ("stratum.write.queue.requests", "{request}", "ObservableGauge`1:Int64"),
        ("stratum.write.queue.bytes", "By", "ObservableGauge`1:Int64"),
        ("stratum.snapshots", "{snapshot}", "ObservableGauge`1:Int64"),
        ("stratum.versions.pinned", "{version}", "ObservableGauge`1:Int64"),
        ("stratum.events.dropped", "{event}", "Counter`1:Int64"),
        ("stratum.background.errors", "{error}", "Counter`1:Int64"),
    ];

    [Fact]
    public void PublishesEveryArchitectureInstrument()
    {
        using var metrics = new EngineMetrics("primary", new Source());
        using var recorder = new Recorder(metrics.Meter);

        Assert.Equal(EngineMetrics.MeterName, metrics.Meter.Name);
        Assert.Equal(EngineMetrics.MeterVersion, metrics.Meter.Version);
        Assert.Equal("primary", metrics.DatabaseLabel);
        Assert.Equal(
            Expected.Select(static item => $"{item.Name}|{item.Unit}|{item.Kind}").Order(StringComparer.Ordinal),
            recorder.Instruments.Select(Describe).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void CountersAndHistogramsCarryTheDatabaseTag()
    {
        using var metrics = new EngineMetrics("primary", new Source());
        using var recorder = new Recorder(metrics.Meter);

        metrics.RecordWrite(0.5, 3, 100);
        metrics.RecordWalBytes(140);
        metrics.RecordFlush(60);
        metrics.RecordCompaction(70, 40);
        metrics.RecordRead(0.25, 2);
        metrics.RecordRead(0.25, 0);
        metrics.RecordBloomCheck(BloomFilterKind.Key, useful: true);
        metrics.RecordBloomCheck(BloomFilterKind.Prefix, useful: false);
        metrics.RecordIteratorMove(0.1, producedEntry: true);
        metrics.RecordIteratorMove(0.1, producedEntry: false);
        metrics.RecordStallDuration(1.5);
        metrics.RecordStallTransition("l0-slowdown");
        metrics.RecordEventsDropped(4);
        metrics.RecordBackgroundError();
        metrics.RecordWalBytes(0);

        Assert.All(recorder.Measurements, static measurement =>
            Assert.Contains(new KeyValuePair<string, object?>(EngineMetrics.DatabaseTagName, "primary"), measurement.Tags));
        Assert.Equal(0.5, recorder.Sum("stratum.write.latency"));
        Assert.Equal(3, recorder.Sum("stratum.write.operations"));
        Assert.Equal(100, recorder.Sum("stratum.write.user.bytes"));
        Assert.Equal(140, recorder.Sum("stratum.wal.bytes"));
        Assert.Equal(60, recorder.Sum("stratum.flush.bytes"));
        Assert.Equal(70, recorder.Sum("stratum.compaction.read.bytes"));
        Assert.Equal(40, recorder.Sum("stratum.compaction.write.bytes"));
        Assert.Equal(2, recorder.Sum("stratum.read.operations"));
        Assert.Equal(2, recorder.Count("stratum.read.latency"));
        Assert.Equal(2, recorder.Sum("stratum.bloom.checks"));
        Assert.Equal(1, recorder.Sum("stratum.bloom.useful"));
        Assert.Contains(recorder.Measurements, static m => m.Name == "stratum.bloom.useful"
            && m.Tags.Contains(new KeyValuePair<string, object?>(EngineMetrics.FilterTagName, "key")));
        Assert.Contains(recorder.Measurements, static m => m.Name == "stratum.bloom.checks"
            && m.Tags.Contains(new KeyValuePair<string, object?>(EngineMetrics.FilterTagName, "prefix")));
        Assert.Equal(1, recorder.Sum("stratum.iterator.entries"));
        Assert.Equal(2, recorder.Count("stratum.iterator.move.latency"));
        Assert.Equal(1.5, recorder.Sum("stratum.stall.duration"));
        Assert.Contains(recorder.Measurements, static m => m.Name == "stratum.stall.transitions"
            && m.Tags.Contains(new KeyValuePair<string, object?>(EngineMetrics.ReasonTagName, "l0-slowdown")));
        Assert.Equal(4, recorder.Sum("stratum.events.dropped"));
        Assert.Equal(1, recorder.Sum("stratum.background.errors"));
        Assert.Equal(2, metrics.DataBlockProbes);
    }

    [Fact]
    public void GaugesDeriveRatiosAndReadTheSource()
    {
        var source = new Source
        {
            CacheRequests = 10,
            CacheHits = 4,
            CacheResidentBytes = 11,
            CachePinnedBytes = 12,
            TableCacheEntries = 13,
            TableCacheMetadataBytes = 14,
            L0FileCount = 15,
            CompactionPendingBytes = 16,
            LiveTableBytes = 300,
            MemTableBytes = 17,
            ImmutableMemTableCount = 18,
            WriteQueueRequests = 19,
            WriteQueueBytes = 20,
            SnapshotCount = 21,
            PinnedVersionCount = 22,
            LogicalBytes = 100,
        };
        using var metrics = new EngineMetrics("db", source);
        using var recorder = new Recorder(metrics.Meter);
        metrics.RecordWrite(0, 1, 50);
        metrics.RecordWalBytes(60);
        metrics.RecordFlush(30);
        metrics.RecordCompaction(0, 10);
        metrics.RecordRead(0, 3);
        metrics.RecordBloomCheck(BloomFilterKind.Key, useful: true);
        metrics.RecordBloomCheck(BloomFilterKind.Key, useful: false);

        recorder.Collect();

        Assert.Equal(2.0, recorder.Last("stratum.write.amplification"));
        Assert.Equal(3.0, recorder.Last("stratum.read.amplification"));
        Assert.Equal(3.0, recorder.Last("stratum.space.amplification"));
        Assert.Equal(10, recorder.Last("stratum.cache.requests"));
        Assert.Equal(4, recorder.Last("stratum.cache.hits"));
        Assert.Equal(0.4, recorder.Last("stratum.cache.hit.ratio"));
        Assert.Equal(11, recorder.Last("stratum.cache.resident.bytes"));
        Assert.Equal(12, recorder.Last("stratum.cache.pinned.bytes"));
        Assert.Equal(13, recorder.Last("stratum.table.cache.entries"));
        Assert.Equal(14, recorder.Last("stratum.table.cache.metadata.bytes"));
        Assert.Equal(0.5, recorder.Last("stratum.bloom.useful.ratio"));
        Assert.Equal(15, recorder.Last("stratum.l0.files"));
        Assert.Equal(16, recorder.Last("stratum.compaction.pending.bytes"));
        Assert.Equal(17, recorder.Last("stratum.memtable.bytes"));
        Assert.Equal(18, recorder.Last("stratum.memtable.immutable.count"));
        Assert.Equal(19, recorder.Last("stratum.write.queue.requests"));
        Assert.Equal(20, recorder.Last("stratum.write.queue.bytes"));
        Assert.Equal(21, recorder.Last("stratum.snapshots"));
        Assert.Equal(22, recorder.Last("stratum.versions.pinned"));

        IReadOnlyList<MetricSample> samples = metrics.Sample();
        Assert.Equal(33, samples.Count);
        Assert.Equal(2.0, samples.Single(static s => s.Name == "stratum.write.amplification").Value);
        Assert.Equal(50, samples.Single(static s => s.Name == "stratum.write.user.bytes").Value);
        Assert.Equal("By", samples.Single(static s => s.Name == "stratum.write.user.bytes").Unit);
        Assert.Equal(0, samples.Single(static s => s.Name == "stratum.stall.duration").Value);
        Assert.Equal(10, samples.Single(static s => s.Name == "stratum.cache.requests").Value);
    }

    [Fact]
    public void RatiosAreZeroWithoutADenominatorOrAValidEstimate()
    {
        using var metrics = new EngineMetrics("db", new Source { LiveTableBytes = 10, LogicalBytes = null });
        using var recorder = new Recorder(metrics.Meter);

        recorder.Collect();

        Assert.Equal(0.0, recorder.Last("stratum.write.amplification"));
        Assert.Equal(0.0, recorder.Last("stratum.read.amplification"));
        Assert.Equal(0.0, recorder.Last("stratum.space.amplification"));
        Assert.Equal(0.0, recorder.Last("stratum.cache.hit.ratio"));
        Assert.Equal(0.0, recorder.Last("stratum.bloom.useful.ratio"));
    }

    [Fact]
    public async Task ConcurrentRecordingKeepsExactTotals()
    {
        using var metrics = new EngineMetrics("db", new Source());
        var workers = new Task[8];
        for (int index = 0; index < workers.Length; index++)
        {
            workers[index] = Task.Run(() =>
            {
                for (int iteration = 0; iteration < 5000; iteration++)
                {
                    metrics.RecordRead(0, 1);
                    metrics.RecordStallDuration(0.5);
                }
            }, TestContext.Current.CancellationToken);
        }

        await Task.WhenAll(workers);

        Assert.Equal(40000, metrics.DataBlockProbes);
        Assert.Equal(40000, metrics.Sample().Single(static s => s.Name == "stratum.read.operations").Value);
        Assert.Equal(20000, metrics.Sample().Single(static s => s.Name == "stratum.stall.duration").Value);
    }

    [Fact]
    public void ArgumentsAreValidated()
    {
        Assert.Throws<ArgumentNullException>(() => new EngineMetrics(null!, new Source()));
        Assert.Throws<ArgumentNullException>(() => new EngineMetrics("db", null!));
        using var metrics = new EngineMetrics("db", new Source());
        Assert.Throws<ArgumentOutOfRangeException>(() => metrics.RecordStallDuration(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => metrics.RecordStallDuration(double.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => metrics.RecordWalBytes(-1));
        Assert.Throws<ArgumentException>(() => metrics.RecordStallTransition(string.Empty));
    }

    [Fact]
    public void TimestampsMeasureElapsedSeconds()
    {
        long start = EngineMetrics.GetTimestamp();

        Assert.True(EngineMetrics.ElapsedSeconds(start) >= 0);
    }

    [Fact]
    public void DisposedMeterIgnoresRecordings()
    {
        var metrics = new EngineMetrics("db", new Source());
        using var recorder = new Recorder(metrics.Meter);
        metrics.Dispose();

        metrics.RecordWalBytes(5);

        Assert.DoesNotContain(recorder.Measurements, static m => m.Name == "stratum.wal.bytes");
    }

    private static string Describe(Instrument instrument)
    {
        Type type = instrument.GetType();
        return $"{instrument.Name}|{instrument.Unit}|{type.Name}:{type.GetGenericArguments()[0].Name}";
    }

    private sealed record Measurement(string Name, double Value, KeyValuePair<string, object?>[] Tags);

    private sealed class Recorder : IDisposable
    {
        private readonly MeterListener _listener = new();

        public Recorder(Meter meter)
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (ReferenceEquals(instrument.Meter, meter))
                {
                    Instruments.Add(instrument);
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Add(instrument, value, tags));
            _listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Add(instrument, value, tags));
            _listener.Start();
        }

        public List<Instrument> Instruments { get; } = [];

        public List<Measurement> Measurements { get; } = [];

        public void Collect() => _listener.RecordObservableInstruments();

        public double Sum(string name) => Measurements.Where(m => m.Name == name).Sum(static m => m.Value);

        public int Count(string name) => Measurements.Count(m => m.Name == name);

        public double Last(string name) => Measurements.Last(m => m.Name == name).Value;

        public void Dispose() => _listener.Dispose();

        private void Add(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            lock (Measurements)
            {
                Measurements.Add(new Measurement(instrument.Name, value, tags.ToArray()));
            }
        }
    }

    private sealed class Source : IEngineMetricsSource
    {
        public long CacheRequests { get; init; }

        public long CacheHits { get; init; }

        public long CacheResidentBytes { get; init; }

        public long CachePinnedBytes { get; init; }

        public long TableCacheEntries { get; init; }

        public long TableCacheMetadataBytes { get; init; }

        public long L0FileCount { get; init; }

        public long CompactionPendingBytes { get; init; }

        public long LiveTableBytes { get; init; }

        public long MemTableBytes { get; init; }

        public long ImmutableMemTableCount { get; init; }

        public long WriteQueueRequests { get; init; }

        public long WriteQueueBytes { get; init; }

        public long SnapshotCount { get; init; }

        public long PinnedVersionCount { get; init; }

        public long? LogicalBytes { get; init; }

        public bool TryGetLogicalBytesEstimate(out long bytes)
        {
            bytes = LogicalBytes ?? 0;
            return LogicalBytes.HasValue;
        }
    }
}
