namespace Stratum;

/// <summary>
/// One sampled metric value.
/// </summary>
/// <param name="Name">The instrument name.</param>
/// <param name="Value">The sampled value.</param>
/// <param name="Unit">The instrument unit.</param>
public sealed record MetricSample(string Name, double Value, string Unit);

/// <summary>
/// Size of one level.
/// </summary>
/// <param name="Level">The level, 0..6.</param>
/// <param name="FileCount">The number of live files.</param>
/// <param name="Bytes">The total live file size in bytes.</param>
public sealed record LevelStats(int Level, int FileCount, long Bytes);

/// <summary>
/// An internally consistent metadata snapshot plus sampled cumulative counters.
/// </summary>
/// <param name="CapturedAt">The capture time.</param>
/// <param name="VisibleSequence">The visible sequence.</param>
/// <param name="CurrentStall">The current stall state.</param>
/// <param name="IsFaulted">Whether a background failure stopped writes.</param>
/// <param name="L0FileCount">The installed level-0 file count.</param>
/// <param name="Levels">Per-level sizes.</param>
/// <param name="ActiveMemTableBytes">The active MemTable charge in bytes.</param>
/// <param name="ImmutableMemTableBytes">The immutable MemTable charge in bytes.</param>
/// <param name="ImmutableCount">The number of immutable MemTables awaiting flush.</param>
/// <param name="PendingWriteRequests">The admitted, uncompleted write requests.</param>
/// <param name="PendingWriteBytes">The reserved admission bytes.</param>
/// <param name="SnapshotCount">The number of live explicit snapshots.</param>
/// <param name="OldestRetainedSequence">The oldest sequence retained for snapshots or iterators, if any.</param>
/// <param name="PinnedVersionCount">The number of distinct pinned versions.</param>
/// <param name="LogicalBytesEstimate">The estimated logical visible key and value bytes.</param>
/// <param name="LogicalBytesEstimateValid">Whether the logical byte estimate is valid.</param>
/// <param name="LogicalBytesEstimatedAt">The time of the last full estimate, if any.</param>
/// <param name="LastBackgroundError">The first preserved background failure, if any.</param>
/// <param name="LastListenerError">The last listener callback failure, if any.</param>
/// <param name="Metrics">Sampled cumulative metric values.</param>
public sealed record EngineStats(
    DateTimeOffset CapturedAt,
    ulong VisibleSequence,
    StallState CurrentStall,
    bool IsFaulted,
    int L0FileCount,
    IReadOnlyList<LevelStats> Levels,
    long ActiveMemTableBytes,
    long ImmutableMemTableBytes,
    int ImmutableCount,
    int PendingWriteRequests,
    long PendingWriteBytes,
    int SnapshotCount,
    ulong? OldestRetainedSequence,
    int PinnedVersionCount,
    long LogicalBytesEstimate,
    bool LogicalBytesEstimateValid,
    DateTimeOffset? LogicalBytesEstimatedAt,
    string? LastBackgroundError,
    string? LastListenerError,
    IReadOnlyList<MetricSample> Metrics);
