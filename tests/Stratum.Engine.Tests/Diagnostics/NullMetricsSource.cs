using Stratum.Engine.Diagnostics;

namespace Stratum.Engine.Tests.Diagnostics;

/// <summary>A metrics source that reports zero for every reading, with optional pinned bytes.</summary>
internal sealed class NullMetricsSource(Func<long>? pinnedBytes = null) : IEngineMetricsSource
{
    public long CacheRequests => 0;

    public long CacheHits => 0;

    public long CacheResidentBytes => 0;

    public long CachePinnedBytes => pinnedBytes?.Invoke() ?? 0;

    public long TableCacheEntries => 0;

    public long TableCacheMetadataBytes => 0;

    public long L0FileCount => 0;

    public long CompactionPendingBytes => 0;

    public long LiveTableBytes => 0;

    public long MemTableBytes => 0;

    public long ImmutableMemTableCount => 0;

    public long WriteQueueRequests => 0;

    public long WriteQueueBytes => 0;

    public long SnapshotCount => 0;

    public long PinnedVersionCount => 0;

    public bool TryGetLogicalBytesEstimate(out long bytes)
    {
        bytes = 0;
        return false;
    }
}
