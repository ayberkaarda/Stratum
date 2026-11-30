namespace Stratum.Engine.Diagnostics;

/// <summary>Current-state readings behind the observable instruments of <see cref="EngineMetrics"/>.</summary>
/// <remarks>Every member is thread-safe, cheap and lock-free or takes only a short snapshot; none performs file I/O
/// (ARCHITECTURE.md 13). The database assembles the implementation from its components.</remarks>
internal interface IEngineMetricsSource
{
    /// <summary>Gets the block-cache lookups since open.</summary>
    long CacheRequests { get; }

    /// <summary>Gets the block-cache hits since open.</summary>
    long CacheHits { get; }

    /// <summary>Gets the mapped block-cache charge in bytes.</summary>
    long CacheResidentBytes { get; }

    /// <summary>Gets the unique cached or transient block bytes that currently have pins.</summary>
    long CachePinnedBytes { get; }

    /// <summary>Gets the number of mapped open table readers.</summary>
    long TableCacheEntries { get; }

    /// <summary>Gets the resident index, filter and properties bytes of mapped table readers.</summary>
    long TableCacheMetadataBytes { get; }

    /// <summary>Gets the installed L0 file count.</summary>
    long L0FileCount { get; }

    /// <summary>Gets the bytes above the L1-L5 targets plus the L0 bytes once L0 is at its trigger.</summary>
    long CompactionPendingBytes { get; }

    /// <summary>Gets the total size of the tables in the current version.</summary>
    long LiveTableBytes { get; }

    /// <summary>Gets the active plus immutable MemTable charge.</summary>
    long MemTableBytes { get; }

    /// <summary>Gets the pending immutable MemTable count.</summary>
    long ImmutableMemTableCount { get; }

    /// <summary>Gets the admitted, not yet completed write requests.</summary>
    long WriteQueueRequests { get; }

    /// <summary>Gets the admission bytes currently reserved.</summary>
    long WriteQueueBytes { get; }

    /// <summary>Gets the explicit live snapshots.</summary>
    long SnapshotCount { get; }

    /// <summary>Gets the distinct live pinned versions.</summary>
    long PinnedVersionCount { get; }

    /// <summary>Gets the estimated logical visible key and value bytes.</summary>
    /// <param name="bytes">The estimate, or 0 when it is not valid.</param>
    /// <returns><see langword="true"/> when the estimate is valid.</returns>
    bool TryGetLogicalBytesEstimate(out long bytes);
}
