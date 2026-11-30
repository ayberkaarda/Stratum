namespace Stratum.Studio.Services.Engine;

/// <summary>Kind of a background job.</summary>
internal enum EngineJobKind
{
    /// <summary>Flush of an immutable MemTable to level 0.</summary>
    Flush,

    /// <summary>Compaction between levels.</summary>
    Compaction,
}

/// <summary>
/// A background job that has begun and not yet ended, derived from engine events. A flush has no
/// source level and targets level 0; a compaction reads <see cref="SourceLevel"/> and writes
/// <see cref="TargetLevel"/>.
/// </summary>
internal sealed record RunningJob(
    ulong JobId,
    EngineJobKind Kind,
    int? SourceLevel,
    int TargetLevel,
    DateTimeOffset StartedAt,
    long InputBytes);
