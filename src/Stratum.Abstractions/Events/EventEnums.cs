namespace Stratum;

/// <summary>
/// Kind of an <see cref="EngineEvent"/>; it determines which payload is present.
/// </summary>
public enum EngineEventKind
{
    /// <summary>A flush started; <see cref="EngineEvent.Job"/> is present.</summary>
    FlushBegin,

    /// <summary>A flush ended; <see cref="EngineEvent.Job"/> is present.</summary>
    FlushEnd,

    /// <summary>A compaction started; <see cref="EngineEvent.Job"/> is present.</summary>
    CompactionBegin,

    /// <summary>A compaction ended; <see cref="EngineEvent.Job"/> is present.</summary>
    CompactionEnd,

    /// <summary>The write stall state changed; <see cref="EngineEvent.Stall"/> is present.</summary>
    StallChanged,

    /// <summary>The active write-ahead log segment changed; <see cref="EngineEvent.WalRoll"/> is present.</summary>
    WalRolled,

    /// <summary>A background operation or callback failed; <see cref="EngineEvent.Error"/> is present.</summary>
    BackgroundError,
}

/// <summary>
/// Write admission state driven by level-0 and immutable MemTable pressure.
/// </summary>
public enum StallState
{
    /// <summary>Writes are admitted without delay.</summary>
    Normal,

    /// <summary>Each write request is delayed once.</summary>
    Slowdown,

    /// <summary>Write dequeueing is blocked until background work makes progress.</summary>
    Stopped,
}

/// <summary>
/// Status of a flush or compaction job.
/// </summary>
public enum JobStatus
{
    /// <summary>The job has started and has not finished.</summary>
    Running,

    /// <summary>The job finished and its output was installed.</summary>
    Succeeded,

    /// <summary>The job was canceled before its installation boundary.</summary>
    Canceled,

    /// <summary>The job failed.</summary>
    Failed,
}
