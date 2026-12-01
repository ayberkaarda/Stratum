using System.Diagnostics.Metrics;
using Stratum.Studio.Services.Engine;
using Stratum.Studio.Services.Sessions;
using Stratum.Studio.Services.Threading;

namespace Stratum.Studio.Services.Metrics;

internal sealed class MetricsService : IMetricsService, IDisposable
{
    private static readonly double[] Ranks = [0.5, 0.95, 0.99, 0.999];
    private static readonly string[] Names = ["stratum.write.operations", "stratum.read.operations", "stratum.iterator.entries", "stratum.write.user.bytes", "stratum.wal.bytes", "stratum.flush.bytes", "stratum.compaction.read.bytes", "stratum.compaction.write.bytes", "stratum.write.latency", "stratum.read.latency", "stratum.iterator.move.latency", "stratum.write.amplification", "stratum.read.amplification", "stratum.space.amplification", "stratum.cache.hit.ratio", "stratum.cache.resident.bytes", "stratum.cache.pinned.bytes", "stratum.bloom.useful.ratio", "stratum.bloom.checks", "stratum.l0.files", "stratum.compaction.pending.bytes", "stratum.memtable.bytes", "stratum.memtable.immutable.count", "stratum.write.queue.requests", "stratum.stall.duration", "stratum.cache.requests", "stratum.cache.hits", "stratum.bloom.useful"];
    private static readonly MetricKey[] GaugeKeys = [MetricKey.WriteAmplification, MetricKey.ReadAmplification, MetricKey.SpaceAmplification, MetricKey.CacheHitRatio, MetricKey.CacheResidentBytes, MetricKey.CachePinnedBytes, MetricKey.BloomUsefulRatio, MetricKey.BloomChecksPerSecond, MetricKey.L0Files, MetricKey.PendingCompactionBytes, MetricKey.MemTableBytes, MetricKey.ImmutableCount, MetricKey.WriteQueueRequests, MetricKey.StallSecondsTotal];
    private readonly IDatabaseSession _session;
    private readonly IDatabaseAccess _access;
    private readonly EngineEventHub _events;
    private readonly IUiDispatcher _dispatcher;
    private readonly TimeProvider _time;
    private readonly MetricSeries[] _series = Enum.GetValues<MetricKey>().Select(k => new MetricSeries(k, Unit(k), 3600)).ToArray();
    private sealed record ListenerState(long Id, string? Label)
    {
        public double[] Totals { get; } = new double[28];
        public LogHistogram[] Latencies { get; } = [new(), new(), new()];
    }
    private ListenerState _state = new(0, null);
    private double[] Totals => _state.Totals;
    private readonly double[] _previous = new double[28];
    private LogHistogram[] Latencies => _state.Latencies;
    private readonly List<StallInterval> _stalls = new(512);
    private readonly object _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _sampling;
    private MeterListener? _listener;
    private string? _label;
    private long _identity;
    private long _lastTicks;
    private int _pending;
    private bool _disposed;
    public TimeSpan SampleInterval => TimeSpan.FromSeconds(1);
    public TimeSpan Retention => TimeSpan.FromHours(1);
    public TimeSpan LatencyWindow => TimeSpan.FromSeconds(60);
    public string MeterName => "Stratum.Engine";
    public string MeterVersion => "1.0.0";
    public bool IsSampling => _identity != 0 && !IsPaused;
    public bool IsPaused { get; set; }
    public MetricSeries Series(MetricKey key) => _series[(int)key];
    public IReadOnlyList<StallInterval> Stalls { get; private set; } = [];
    public int? L0CompactionTrigger => _identity != 0 ? _session.Options.L0CompactionTrigger : null;
    public string? LastError { get; private set; }
    public MetricsSnapshot? Latest { get; private set; }
    public event EventHandler? Sampled;

    public MetricsService(IDatabaseSession session, IDatabaseAccess access, EngineEventHub events, IUiDispatcher dispatcher, TimeProvider time)
    {
        _session = session; _access = access; _events = events; _dispatcher = dispatcher; _time = time;
        session.StatusChanged += SessionChanged; events.Received += Received;
        SessionChanged(this, EventArgs.Empty);
        _sampling = SampleLoopAsync(_stop.Token);
    }
    private static string Unit(MetricKey key) => key is >= MetricKey.WriteLatencyP50 and <= MetricKey.IteratorLatencyP999 ? "s" : key.ToString().Contains("Bytes", StringComparison.Ordinal) ? "By" : "1";
    private void SessionChanged(object? sender, EventArgs args)
    {
        long id = _session.Status.IsOpen ? _session.Status.Session!.SessionId : 0;
        if (id == _identity) { return; }
        _listener?.Dispose(); _listener = null;
        lock (_gate)
        {
            _identity = id; _label = _session.Status.IsOpen ? _session.Status.Session!.MetricsLabel : null;
            _state = new(id, _label); Array.Clear(Totals); Array.Clear(_previous); foreach (LogHistogram histogram in Latencies) { histogram.Clear(); }
            _stalls.Clear(); _lastTicks = _time.GetUtcNow().UtcTicks;
        }
        foreach (MetricSeries series in _series) { series.Clear(); }
        LastError = null; Latest = null; Stalls = [];
        if (id != 0)
        {
            ListenerState captured = _state;
            MeterListener listener = new();
            listener.InstrumentPublished = (instrument, owner) =>
            {
                if (instrument.Meter.Name != MeterName) { return; }
                int index = Array.IndexOf(Names, instrument.Name);
                if (index >= 0) { owner.EnableMeasurementEvents(instrument, index); }
            };
            listener.SetMeasurementEventCallback<long>((instrument, value, tags, state) => Measure(instrument, value, tags, state, captured));
            listener.SetMeasurementEventCallback<double>((instrument, value, tags, state) => Measure(instrument, value, tags, state, captured));
            _listener = listener; listener.Start();
        }
        Sampled?.Invoke(this, EventArgs.Empty);
    }
    private void Measure(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state, ListenerState captured)
    {
        string? label = null;
        foreach (KeyValuePair<string, object?> tag in tags) { if (tag.Key == "stratum.database") { label = tag.Value as string; break; } }
        if (!ReferenceEquals(captured, Volatile.Read(ref _state)) || label != captured.Label || state is not int index) { return; }
        if (index is >= 8 and <= 10) { captured.Latencies[index - 8].Record(value, Environment.TickCount64 / 1000); }
        else if (instrument is Counter<long> or Counter<double>)
        {
            double current = Volatile.Read(ref captured.Totals[index]);
            while (true)
            {
                double observed = Interlocked.CompareExchange(ref captured.Totals[index], current + value, current);
                if (observed.Equals(current)) { break; }
                current = observed;
            }
        }
        else { Interlocked.Exchange(ref captured.Totals[index], value); }
    }

    private void Received(EngineEvent value)
    {
        lock (_gate)
        {
            if (_identity == 0 || value.DatabaseLabel != _label || value.Stall is not { } stall) { return; }
            if (_stalls.Count > 0 && _stalls[^1].End is null) { _stalls[^1] = _stalls[^1] with { End = value.Timestamp }; }
            if (stall.Current != StallState.Normal)
            { if (_stalls.Count == 512) { _stalls.RemoveAt(0); } _stalls.Add(new(value.Timestamp, null, stall.Current, stall.Reason)); }
        }
    }
    private async Task SampleLoopAsync(CancellationToken ct)
    {
        using PeriodicTimer timer = new(SampleInterval, _time);
        try { while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false)) { await SampleAsync(ct).ConfigureAwait(false); } }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
    }
    internal async Task SampleAsync(CancellationToken ct = default)
    {
        long id = _identity;
        if (id == 0 || _disposed || Interlocked.CompareExchange(ref _pending, 1, 0) != 0) { return; }
        try
        {
            _listener?.RecordObservableInstruments();
            (bool Valid, DateTimeOffset? At) estimate = await _access.RunAsync((db, _) => { EngineStats s = db.GetStats(); return (s.LogicalBytesEstimateValid, s.LogicalBytesEstimatedAt); }, ct).ConfigureAwait(false);
            DateTimeOffset now = _time.GetUtcNow();
            Dictionary<MetricKey, double> values = new(_series.Length);
            long requests; long hits; long checks; long useful; StallInterval[] stalls;
            lock (_gate)
            {
                if (id != _identity) { return; }
                double elapsed = Math.Max(1e-9, (now.UtcTicks - _lastTicks) / (double)TimeSpan.TicksPerSecond);
                for (int i = 0; i < 8; i++) { values[(MetricKey)i] = Math.Max(0, Totals[i] - _previous[i]) / elapsed; }
                for (int kind = 0; kind < 3; kind++)
                {
                    for (int p = 0; p < 4; p++) { values[(MetricKey)(8 + kind * 4 + p)] = Latencies[kind].Percentile(Ranks[p], Environment.TickCount64 / 1000).Value; }
                }
                for (int i = 0; i < GaugeKeys.Length; i++) { int index = i + 11; values[GaugeKeys[i]] = index == 18 ? Math.Max(0, Totals[index] - _previous[index]) / elapsed : Totals[index]; }
                if (!estimate.Valid) { values[MetricKey.SpaceAmplification] = double.NaN; }
                requests = (long)Totals[25]; hits = (long)Totals[26]; checks = (long)Totals[18]; useful = (long)Totals[27];
                Array.Copy(Totals, _previous, Totals.Length); _lastTicks = now.UtcTicks;
                _stalls.RemoveAll(s => s.End < now - Retention); stalls = _stalls.ToArray();
            }
            await _dispatcher.InvokeAsync(() =>
            {
                if (_disposed || _identity != id || IsPaused) { return; }
                LastError = null;
                foreach (MetricSeries series in _series) { series.Append(new(now.UtcTicks, values[series.Key])); }
                Latest = new(id, now, values, requests, hits, checks, useful, estimate.Valid, estimate.At); Stalls = stalls;
                Sampled?.Invoke(this, EventArgs.Empty);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error) { LastError = error.Message; System.Diagnostics.Trace.TraceError(error.ToString()); try { await _dispatcher.InvokeAsync(() => Sampled?.Invoke(this, EventArgs.Empty)); } catch (Exception subscriberError) { System.Diagnostics.Trace.TraceError(subscriberError.ToString()); } }
        finally { Volatile.Write(ref _pending, 0); }
    }
    public void Dispose()
    {
        if (_disposed) { return; }
        _disposed = true; _session.StatusChanged -= SessionChanged; _events.Received -= Received; _listener?.Dispose(); _stop.Cancel();
        _ = _sampling.ContinueWith(_ => _stop.Dispose(), TaskScheduler.Default);
    }
}
