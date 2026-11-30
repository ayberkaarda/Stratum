using System.Buffers;
using System.Diagnostics.Metrics;
using Stratum.Engine.Diagnostics;
using Stratum.Engine.Read;

namespace Stratum.Engine.Tests.Read;

[Collection(AllocationTestGroup.Name)]
public sealed class ReadMetricsTests
{
    [Fact]
    public void CachedGetWithMetricsAllocatesZeroBytes()
    {
        using var fixture = new ReadFixture();
        fixture.Table(0, 1, new ReadFixture.Entry("k", 1, "v"));
        ReadView view = fixture.View();
        using var metrics = new EngineMetrics("allocation-tests", new Source(fixture, view));
        var reader = new PointReader(fixture.Tables, metrics);
        var destination = new ArrayBufferWriter<byte>(100);
        try
        {
            long allocated = AllocationMeter.MeasureSteadyState(_ =>
            {
                destination.Clear();
                if (!reader.TryGet(view, 1, "k"u8, destination, true))
                {
                    throw new InvalidOperationException("Cached lookup failed.");
                }
            }, 10000);
            Assert.Equal(0, allocated);
        }
        finally
        {
            view.Release();
        }
    }

    [Fact]
    public void PointReadRecordsChecksRejectionsProbesOperationsAndLatency()
    {
        using var fixture = new ReadFixture();
        fixture.Table(0, 1, new ReadFixture.Entry("aa", 1, "a"), new ReadFixture.Entry("zz", 2, "z"));
        ReadView view = fixture.View();
        using var metrics = new EngineMetrics("read-tests", new Source(fixture, view));
        using var recorder = new Recorder(metrics.Meter);
        var reader = new PointReader(fixture.Tables, metrics);
        var destination = new ArrayBufferWriter<byte>();
        try
        {
            Assert.True(reader.TryGet(view, 3, "aa"u8, destination, true));
            Assert.False(reader.TryGet(view, 3, "mm"u8, destination, true));
            Assert.False(reader.TryGet(view, 3, "outside"u8, destination, true));
            Assert.Equal(3, recorder.Count("stratum.read.latency"));
            Assert.Equal(3, recorder.Sum("stratum.read.operations"));
            Assert.Equal(3, recorder.Sum("stratum.bloom.checks", "key"));
            Assert.Equal(2, recorder.Sum("stratum.bloom.useful", "key"));
            Assert.Equal(1, metrics.DataBlockProbes);
            Assert.All(recorder.Latencies, static latency => Assert.True(latency >= 0));
        }
        finally
        {
            view.Release();
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void PrefixRejectionAvoidsEveryDataRead(int level)
    {
        using var fixture = new ReadFixture(new ReadFixture.FirstBytePrefix());
        fixture.Table(level, 1, new ReadFixture.Entry("aa", 1, "a"), new ReadFixture.Entry("zz", 2, "z"));
        ReadView view = fixture.View();
        using var metrics = new EngineMetrics("prefix-tests", new Source(fixture, view));
        using var recorder = new Recorder(metrics.Meter);
        try
        {
            using DbIterator iterator = fixture.Iterator(view, options: new ReadOptions { Prefix = "m"u8.ToArray() }, metrics: metrics);
            iterator.SeekToFirst();
            Assert.False(iterator.IsValid);
            iterator.SeekToLast();
            Assert.False(iterator.IsValid);
            iterator.Seek("mm"u8);
            iterator.SeekForPrev("mm"u8);
            Assert.False(iterator.IsValid);
            Assert.Equal(0, fixture.Blocks.Hits + fixture.Blocks.Misses);
            Assert.True(recorder.Sum("stratum.bloom.checks", "prefix") > 0);
            Assert.Equal(recorder.Sum("stratum.bloom.checks", "prefix"), recorder.Sum("stratum.bloom.useful", "prefix"));
            Assert.Equal(4, recorder.Count("stratum.iterator.move.latency"));
        }
        finally
        {
            view.Release();
        }
    }

    [Fact]
    public void PassingPrefixFilterRecordsChecksAndVisibleEntries()
    {
        using var fixture = new ReadFixture(new ReadFixture.FirstBytePrefix());
        fixture.Table(0, 1, new ReadFixture.Entry("aa", 1, "a"));
        fixture.Table(1, 2, new ReadFixture.Entry("ab", 2, "b"));
        ReadView view = fixture.View();
        using var metrics = new EngineMetrics("prefix-pass", new Source(fixture, view));
        using var recorder = new Recorder(metrics.Meter);
        try
        {
            using DbIterator iterator = fixture.Iterator(view, options: new ReadOptions { Prefix = "a"u8.ToArray() }, metrics: metrics);
            string[] expected = ["aa", "ab"];
            Assert.Equal(expected, DbIteratorTests.Forward(iterator));
            Assert.Equal(2, recorder.Sum("stratum.bloom.checks", "prefix"));
            Assert.Equal(0, recorder.Sum("stratum.bloom.useful", "prefix"));
            Assert.Equal(2, recorder.Sum("stratum.iterator.entries"));
            Assert.Equal(3, recorder.Count("stratum.iterator.move.latency"));
        }
        finally
        {
            view.Release();
        }
    }

    private sealed class Recorder : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly List<(string Name, double Value, string? Filter)> _measurements = [];
        public List<double> Latencies { get; } = [];

        public Recorder(Meter meter)
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (ReferenceEquals(instrument.Meter, meter))
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Add(instrument, value, tags));
            _listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Add(instrument, value, tags));
            _listener.Start();
        }

        private void Add(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            string? filter = null;
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                if (tag.Key == EngineMetrics.FilterTagName)
                {
                    filter = (string?)tag.Value;
                }
            }

            _measurements.Add((instrument.Name, value, filter));
            if (instrument.Name.EndsWith("latency", StringComparison.Ordinal))
            {
                Latencies.Add(value);
            }
        }

        public double Sum(string name, string? filter = null) => _measurements
            .Where(m => m.Name == name && (filter is null || m.Filter == filter)).Sum(static m => m.Value);
        public int Count(string name) => _measurements.Count(m => m.Name == name);
        public void Dispose() => _listener.Dispose();
    }

    private sealed class Source(ReadFixture fixture, ReadView view) : IEngineMetricsSource
    {
        public long CacheRequests => fixture.Blocks.Hits + fixture.Blocks.Misses;
        public long CacheHits => fixture.Blocks.Hits;
        public long CacheResidentBytes => fixture.Blocks.ResidentBytes;
        public long CachePinnedBytes => fixture.Blocks.PinnedBytes;
        public long TableCacheEntries => fixture.Tables.EntryCount;
        public long TableCacheMetadataBytes => fixture.Tables.MetadataBytes;
        public long L0FileCount => view.Version.GetFileCount(0);
        public long CompactionPendingBytes => 0;
        public long LiveTableBytes => view.Version.TotalBytes;
        public long MemTableBytes => view.ActiveMemTableBytes + view.ImmutableMemTableBytes;
        public long ImmutableMemTableCount => view.Immutables.Length;
        public long WriteQueueRequests => 0;
        public long WriteQueueBytes => 0;
        public long SnapshotCount => fixture.Registry.ExplicitCount;
        public long PinnedVersionCount => view.Version.ReferenceCount;
        public bool TryGetLogicalBytesEstimate(out long bytes)
        {
            bytes = 0;
            return false;
        }
    }
}
