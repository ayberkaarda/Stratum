using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Stratum.Studio.Controls;
using Stratum.Studio.Services.Engine;
using Stratum.Studio.Services.Metrics;
using Stratum.Studio.Services.Navigation;

namespace Stratum.Studio.ViewModels.Metrics;

internal sealed partial class MetricsViewModel : PageViewModel, IDisposable
{
    private readonly IMetricsService _metrics;
    private readonly IEngineMonitor _monitor;
    private readonly TimeProvider _time;
    public IReadOnlyList<TimeSpan> Windows { get; } = [TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15), TimeSpan.FromHours(1)];
    [ObservableProperty] public partial TimeSpan Window { get; set; } = TimeSpan.FromMinutes(15);
    [ObservableProperty] public partial bool IsPaused { get; set; }
    [ObservableProperty] public partial LatencyKind LatencyKind { get; set; }
    [ObservableProperty] public partial long Revision { get; private set; }
    public string Caption => $"Meter {_metrics.MeterName} {_metrics.MeterVersion} \u00b7 throughput from counter deltas \u00b7 percentiles over a 60 s histogram window";
    public DateTimeOffset? Now => _metrics.Latest?.At;
    public IReadOnlyList<StallInterval> Stalls => _metrics.Stalls;
    public string StatusText => IsPaused ? "paused" : _metrics.IsSampling ? "sampling every 1 s" : "open a database to sample";
    public ChartSpec Throughput { get; }
    public ChartSpec Latency => new(LatencyLines(), ChartScale.Logarithmic, ValueFormat.Seconds, null, null, [], true);
    public ChartSpec PressureL0 => new([Line(MetricKey.L0Files, "L0 files", true) with { FillBelow = true, Stepped = true }], ChartScale.Linear, ValueFormat.Count, 0, null, _monitor.Current is { } status ? [.. (_metrics.L0CompactionTrigger is { } trigger ? new ChartThreshold[] { new(trigger, $"{trigger} trig", BadgeKind.Neutral) } : []), new(status.L0SlowdownTrigger, $"{status.L0SlowdownTrigger} slow", BadgeKind.Slowdown), new(status.L0StopTrigger, $"{status.L0StopTrigger} stop", BadgeKind.Stopped)] : [], true);
    public ChartSpec PressureBytes => new([Line(MetricKey.PendingCompactionBytes, "Pending compaction", true) with { FillBelow = true, State = BadgeKind.Compaction }], ChartScale.Linear, ValueFormat.Bytes, 0, null, [], true);
    public string ThroughputHeadline => Headline(MetricKey.WriteOpsPerSecond, "operations");
    public string LatencyHeadline => _metrics.Series(LatencyKey() + 2).Latest is { } point ? $"{LatencyKind} p99 {Format(point.Value, "ms")} ms" : "No samples yet";
    public string StallTotalText => $"{Format(Value(MetricKey.StallSecondsTotal), "s")} s total";
    public IReadOnlyList<MetricTileViewModel> Tiles =>
    [Tile("Writes", MetricKey.WriteOpsPerSecond, "/s"), Tile("Reads", MetricKey.ReadOpsPerSecond, "/s"), Tile("Write p99", MetricKey.WriteLatencyP99, "ms"), Tile("Read p99", MetricKey.ReadLatencyP99, "ms"), Tile("Write amp", MetricKey.WriteAmplification, "\u00d7"), Tile("Read amp", MetricKey.ReadAmplification, "\u00d7"), Tile("Space amp", MetricKey.SpaceAmplification, "\u00d7"), Tile("Cache hit", MetricKey.CacheHitRatio, "%"), Tile("Bloom useful", MetricKey.BloomUsefulRatio, "%"), Tile("L0 files", MetricKey.L0Files, "")];
    public IReadOnlyList<AmplificationViewModel> Amplification => [Amp("Write", MetricKey.WriteAmplification, "physical bytes / user bytes"), Amp("Read", MetricKey.ReadAmplification, "data-block probes / reads"), Amp("Space", MetricKey.SpaceAmplification, _metrics.Latest?.SpaceEstimateValid == true ? "live SST bytes / logical estimate" : "estimate invalid")];
    public RatioViewModel CacheHit => new("Cache hit", RatioText(MetricKey.CacheHitRatio), FiniteRatio(MetricKey.CacheHitRatio), string.Create(CultureInfo.InvariantCulture, $"{_metrics.Latest?.CacheHits ?? 0:N0} hits / {_metrics.Latest?.CacheRequests ?? 0:N0} requests"));
    public RatioViewModel BloomUseful => new("Bloom useful", RatioText(MetricKey.BloomUsefulRatio), FiniteRatio(MetricKey.BloomUsefulRatio), string.Create(CultureInfo.InvariantCulture, $"{_metrics.Latest?.BloomUseful ?? 0:N0} useful / {_metrics.Latest?.BloomChecks ?? 0:N0} checks (since sampling started)"));
    public bool IsBusy => _monitor.Current is null && _metrics.IsSampling;
    public string? ErrorMessage => _metrics.LastError ?? _monitor.Current?.LastBackgroundError;
    public MetricsViewModel(IMetricsService metrics, IEngineMonitor monitor, TimeProvider time) : base(PageKey.Metrics)
    {
        _metrics = metrics; _monitor = monitor; _time = time; IsPaused = metrics.IsPaused;
        Throughput = new([Line(MetricKey.WriteOpsPerSecond, "Writes", true), Line(MetricKey.ReadOpsPerSecond, "Reads"), Line(MetricKey.IteratorEntriesPerSecond, "Iterator")], ChartScale.Linear, ValueFormat.Rate, 0, null, [], true);
        metrics.Sampled += Sampled; monitor.StatusChanged += MonitorChanged;
    }
    partial void OnIsPausedChanged(bool value) { _metrics.IsPaused = value; OnPropertyChanged(nameof(StatusText)); }
    partial void OnWindowChanged(TimeSpan value) => NotifyPresentation();
    partial void OnLatencyKindChanged(LatencyKind value) { OnPropertyChanged(nameof(Latency)); OnPropertyChanged(nameof(LatencyHeadline)); }
    private MetricKey LatencyKey() => LatencyKind switch { LatencyKind.Read => MetricKey.ReadLatencyP50, LatencyKind.Iterator => MetricKey.IteratorLatencyP50, _ => MetricKey.WriteLatencyP50 };
    private ChartLine[] LatencyLines() { MetricKey key = LatencyKey(); return [Line(key, "p50"), Line(key + 1, "p95"), Line(key + 2, "p99", true), Line(key + 3, "p99.9")]; }
    private ChartLine Line(MetricKey key, string label, bool primary = false) => new(_metrics.Series(key), label, primary ? ChartEmphasis.Primary : ChartEmphasis.Secondary);
    private double Value(MetricKey key) => _metrics.Latest?.Values.TryGetValue(key, out double value) == true ? value : double.NaN;
    private double FiniteRatio(MetricKey key) => double.IsFinite(Value(key)) ? Math.Clamp(Value(key), 0, 1) : 0;
    internal static string Format(double value, string unit) => !double.IsFinite(value) ? "\u2013" : unit == "/s" ? ChartValueText.Format(value, ValueFormat.Rate) : (unit == "ms" ? value * 1000 : unit == "%" ? value * 100 : value).ToString("0.##", CultureInfo.InvariantCulture);
    private MetricTileViewModel Tile(string title, MetricKey key, string unit)
    {
        MetricSeries series = _metrics.Series(key); long since = ((Now ?? _time.GetUtcNow()) - Window).UtcTicks; double sum = 0; int count = 0;
        for (int i = series.FirstIndexAtOrAfter(since); i < series.Count; i++) { if (double.IsFinite(series[i].Value)) { sum += series[i].Value; count++; } }
        return new(title, Format(Value(key), unit), unit, count == 0 ? "No samples yet" : $"avg {Format(sum / count, unit)}");
    }
    private string RatioText(MetricKey key) => double.IsFinite(Value(key)) ? Format(Value(key), "%") + "%" : "\u2013";
    private AmplificationViewModel Amp(string title, MetricKey key, string note) => new(title, double.IsFinite(Value(key)) ? Format(Value(key), "\u00d7") + "\u00d7" : "\u2013", note, _metrics.Series(key));
    private string Headline(MetricKey key, string label)
    {
        MetricSeries series = _metrics.Series(key); if (series.Count == 0) { return "No samples yet"; }
        MetricSeries reads = _metrics.Series(MetricKey.ReadOpsPerSecond);
        double Total(int i) => series[i].Value + (i < reads.Count && reads[i].UtcTicks == series[i].UtcTicks ? reads[i].Value : 0);
        int first = series.FirstIndexAtOrAfter(((Now ?? _time.GetUtcNow()) - Window).UtcTicks); int minimum = -1;
        for (int i = first; i < series.Count; i++) { if (double.IsFinite(series[i].Value) && (minimum < 0 || Total(i) < Total(minimum))) { minimum = i; } }
        if (minimum < 0) { return "No samples yet"; }
        if (Total(minimum) == 0 && Enumerable.Range(first, minimum - first).Any(i => Total(i) > 0))
        {
            int end = minimum; while (end + 1 < series.Count && Total(end + 1) == 0) { end++; }
            double duration = (series[end].UtcTicks - series[minimum].UtcTicks) / (double)TimeSpan.TicksPerSecond + _metrics.SampleInterval.TotalSeconds;
            return string.Create(CultureInfo.InvariantCulture, $"Throughput fell to zero {label} for {duration:0.0} s at {new DateTimeOffset(series[minimum].UtcTicks, TimeSpan.Zero):HH:mm:ss}");
        }
        return $"Writes {Format(Value(MetricKey.WriteOpsPerSecond), "/s")}/s \u00b7 reads {Format(Value(MetricKey.ReadOpsPerSecond), "/s")}/s";
    }
    private void Sampled(object? sender, EventArgs args) { OnPropertyChanged(nameof(ErrorMessage)); Revision++; NotifyPresentation(); }
    private void MonitorChanged(object? sender, EventArgs args) { OnPropertyChanged(nameof(PressureL0)); OnPropertyChanged(nameof(ErrorMessage)); }
    private void NotifyPresentation()
    {
        foreach (string property in new[] { nameof(Tiles), nameof(Amplification), nameof(CacheHit), nameof(BloomUseful), nameof(Now), nameof(Stalls), nameof(ThroughputHeadline), nameof(LatencyHeadline), nameof(StallTotalText), nameof(StatusText) }) { OnPropertyChanged(property); }
    }
    public void Dispose() { _metrics.Sampled -= Sampled; _monitor.StatusChanged -= MonitorChanged; }
}

