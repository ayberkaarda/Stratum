using Stratum.Engine.Cache;
using Stratum.Engine.Compaction;
using Stratum.Engine.Read;
using Stratum.Engine.Version;
using Stratum.Engine.Write;

namespace Stratum.Engine.Diagnostics;

/// <summary>
/// The current-state readings of one open database for the observable instruments of <see cref="EngineMetrics"/>.
/// </summary>
/// <remarks>
/// Cache readings are lock-free. Version and MemTable readings take a short snapshot under the version coordinator's
/// metadata lock and are zero until the database has published its first read view (<see cref="Activate"/>) and
/// again after <see cref="Deactivate"/>. No member performs file I/O. All members are thread-safe.
/// </remarks>
internal sealed class DatabaseMetricsSource : IEngineMetricsSource
{
    private readonly VersionSet _versions;
    private readonly BlockCache _blockCache;
    private readonly TableCache _tableCache;
    private readonly SnapshotRegistry _snapshots;
    private readonly LogicalBytesEstimator _estimator;
    private readonly CompactionPicker _picker;
    private WriteQueue? _writer;
    private int _active;

    /// <summary>Creates the source over the components of one database.</summary>
    /// <param name="versions">The version set.</param>
    /// <param name="blockCache">The block cache.</param>
    /// <param name="tableCache">The table cache.</param>
    /// <param name="snapshots">The snapshot registry.</param>
    /// <param name="estimator">The logical-bytes estimator.</param>
    /// <param name="picker">A compaction picker configured like the database's compaction worker.</param>
    public DatabaseMetricsSource(VersionSet versions, BlockCache blockCache, TableCache tableCache,
        SnapshotRegistry snapshots, LogicalBytesEstimator estimator, CompactionPicker picker)
    {
        ArgumentNullException.ThrowIfNull(versions);
        ArgumentNullException.ThrowIfNull(blockCache);
        ArgumentNullException.ThrowIfNull(tableCache);
        ArgumentNullException.ThrowIfNull(snapshots);
        ArgumentNullException.ThrowIfNull(estimator);
        ArgumentNullException.ThrowIfNull(picker);
        _versions = versions;
        _blockCache = blockCache;
        _tableCache = tableCache;
        _snapshots = snapshots;
        _estimator = estimator;
        _picker = picker;
    }

    /// <inheritdoc/>
    public long CacheRequests => _blockCache.Requests;

    /// <inheritdoc/>
    public long CacheHits => _blockCache.Hits;

    /// <inheritdoc/>
    public long CacheResidentBytes => _blockCache.ResidentBytes;

    /// <inheritdoc/>
    public long CachePinnedBytes => _blockCache.PinnedBytes;

    /// <inheritdoc/>
    public long TableCacheEntries => _tableCache.EntryCount;

    /// <inheritdoc/>
    public long TableCacheMetadataBytes => _tableCache.MetadataBytes;

    /// <inheritdoc/>
    public long L0FileCount => Read(static (_, view) => view.Version.GetFileCount(0));

    /// <inheritdoc/>
    public long CompactionPendingBytes => Read(static (source, view) => source._picker.GetPendingBytes(view.Version));

    /// <inheritdoc/>
    public long LiveTableBytes => Read(static (_, view) => view.Version.TotalBytes);

    /// <inheritdoc/>
    public long MemTableBytes => Read(static (_, view) => view.ActiveMemTableBytes + view.ImmutableMemTableBytes);

    /// <inheritdoc/>
    public long ImmutableMemTableCount => Read(static (_, view) => view.Immutables.Length);

    /// <inheritdoc/>
    public long WriteQueueRequests => Volatile.Read(ref _writer)?.PendingRequests ?? 0;

    /// <inheritdoc/>
    public long WriteQueueBytes => Volatile.Read(ref _writer)?.PendingBytes ?? 0;

    /// <inheritdoc/>
    public long SnapshotCount => _snapshots.ExplicitCount;

    /// <inheritdoc/>
    public long PinnedVersionCount => _versions.LiveVersionCount;

    /// <summary>Starts the version and MemTable readings once the version set has published its first view.</summary>
    /// <param name="writer">The write queue, or <see langword="null"/> for a read-only database.</param>
    public void Activate(WriteQueue? writer)
    {
        Volatile.Write(ref _writer, writer);
        Volatile.Write(ref _active, 1);
    }

    /// <summary>Stops the version, MemTable and queue readings before the components are released.</summary>
    public void Deactivate()
    {
        lock (_versions.MetadataLock)
        {
            Volatile.Write(ref _active, 0);
        }

        Volatile.Write(ref _writer, null);
    }

    /// <inheritdoc/>
    public bool TryGetLogicalBytesEstimate(out long bytes) => _estimator.TryGetEstimate(out bytes, out _);

    private long Read(Func<DatabaseMetricsSource, ReadView, long> reading)
    {
        lock (_versions.MetadataLock)
        {
            return Volatile.Read(ref _active) == 0 ? 0 : reading(this, _versions.CurrentView);
        }
    }
}
