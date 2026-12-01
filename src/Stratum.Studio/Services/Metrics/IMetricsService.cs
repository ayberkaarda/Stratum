
namespace Stratum.Studio.Services.Metrics;

internal enum MetricKey
{
    WriteOpsPerSecond, ReadOpsPerSecond, IteratorEntriesPerSecond, UserBytesPerSecond, WalBytesPerSecond,
    FlushBytesPerSecond, CompactionReadBytesPerSecond, CompactionWriteBytesPerSecond,
    WriteLatencyP50, WriteLatencyP95, WriteLatencyP99, WriteLatencyP999,
    ReadLatencyP50, ReadLatencyP95, ReadLatencyP99, ReadLatencyP999,
    IteratorLatencyP50, IteratorLatencyP95, IteratorLatencyP99, IteratorLatencyP999,
    WriteAmplification, ReadAmplification, SpaceAmplification, CacheHitRatio, CacheResidentBytes, CachePinnedBytes,
    BloomUsefulRatio, BloomChecksPerSecond, L0Files, PendingCompactionBytes, MemTableBytes, ImmutableCount,
    WriteQueueRequests, StallSecondsTotal,
}
internal readonly record struct MetricPoint(long UtcTicks, double Value);
internal sealed record StallInterval(DateTimeOffset Start, DateTimeOffset? End, StallState State, string Reason);
// Cache counters and ratios are since database open; BloomChecks/BloomUseful count since the listener started.
internal sealed record MetricsSnapshot(long SessionId, DateTimeOffset At, IReadOnlyDictionary<MetricKey, double> Values,
    long CacheRequests, long CacheHits, long BloomChecks, long BloomUseful, bool SpaceEstimateValid, DateTimeOffset? SpaceEstimatedAt);
internal interface IMetricsService
{
    TimeSpan SampleInterval { get; }
    TimeSpan Retention { get; }
    TimeSpan LatencyWindow { get; }
    string MeterName { get; }
    string MeterVersion { get; }
    int? L0CompactionTrigger => null;
    string? LastError => null;
    bool IsSampling { get; }
    bool IsPaused { get; set; }
    MetricSeries Series(MetricKey key);
    IReadOnlyList<StallInterval> Stalls { get; }
    MetricsSnapshot? Latest { get; }
    event EventHandler? Sampled;
}

