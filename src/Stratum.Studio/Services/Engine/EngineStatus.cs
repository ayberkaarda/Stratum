namespace Stratum.Studio.Services.Engine;

/// <summary>
/// One sample of engine state for the shell and the engine views, combining engine statistics, the
/// current version description, the open options and the running jobs seen through engine events.
/// </summary>
internal sealed record EngineStatus(
    long SessionId,
    DateTimeOffset CapturedAt,
    ulong VersionId,
    ulong VisibleSequence,
    StallState Stall,
    bool IsFaulted,
    string? LastBackgroundError,
    long ActiveMemTableBytes,
    long MemTableBudgetBytes,
    int ImmutableCount,
    int MaxImmutableCount,
    int L0FileCount,
    int L0SlowdownTrigger,
    int L0StopTrigger,
    long PendingCompactionBytes,
    int SnapshotCount,
    int PinnedVersionCount,
    int PendingWriteRequests,
    long PendingWriteBytes,
    long EventsObserved,
    long EventsDropped,
    IReadOnlyList<RunningJob> RunningJobs);
