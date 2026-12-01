using Stratum.Studio.Services.Engine;

namespace Stratum.Studio.Services.Lsm;

/// <summary>Level shape of the open database, taken from its options.</summary>
/// <param name="TargetFileBytes">Target size of one table file; a block is full at this size.</param>
/// <param name="Level1Bytes">Byte target of level 1.</param>
/// <param name="LevelSizeMultiplier">Growth factor of each level target below level 1.</param>
/// <param name="L0CompactionTrigger">Level 0 file count that makes level 0 score 1.</param>
internal sealed record LsmShape(long TargetFileBytes, long Level1Bytes, int LevelSizeMultiplier, int L0CompactionTrigger)
{
    /// <summary>Gets the engine default shape: 32 MiB files, 256 MiB level 1, x10 per level, trigger 4.</summary>
    public static LsmShape Default { get; } = new(32L * 1024 * 1024, 256L * 1024 * 1024, 10, 4);

    /// <summary>Returns the byte target of <paramref name="level"/>, or null for level 0, which is scored by file count.</summary>
    public long? TargetBytes(int level)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(level);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(level, LsmTreeModel.MaxLevel);
        if (level == 0)
        {
            return null;
        }

        double target = Level1Bytes;
        for (int current = 1; current < level; current++)
        {
            target *= LevelSizeMultiplier;
        }

        return target >= long.MaxValue ? long.MaxValue : (long)target;
    }
}

/// <summary>One live table file as reported by the current version, before projection.</summary>
/// <param name="Number">File number; the file name is the zero-padded number plus <c>.sst</c>.</param>
/// <param name="Level">Level 0 to 6.</param>
/// <param name="SizeBytes">Physical file size.</param>
/// <param name="SmallestKey">Smallest user key in the file.</param>
/// <param name="LargestKey">Largest user key in the file.</param>
/// <param name="SmallestSequence">Smallest sequence in the file.</param>
/// <param name="LargestSequence">Largest sequence in the file.</param>
/// <param name="TombstoneRatio">Tombstones divided by entries when the file's properties are known, else null.</param>
internal readonly record struct LsmFileSource(
    ulong Number,
    int Level,
    long SizeBytes,
    ReadOnlyMemory<byte> SmallestKey,
    ReadOnlyMemory<byte> LargestKey,
    ulong SmallestSequence,
    ulong LargestSequence,
    double? TombstoneRatio = null);

/// <summary>MemTable and write-stall state, before projection.</summary>
/// <param name="ActiveWalNumber">WAL segment of the active MemTable (the highest live WAL number).</param>
/// <param name="ActiveBytes">Arena charge of the active MemTable.</param>
/// <param name="BudgetBytes">MemTable budget from the options.</param>
/// <param name="ImmutableWalNumbers">WAL segments of the immutable MemTables, oldest first.</param>
/// <param name="ImmutableBytes">Total arena charge of the immutable MemTables.</param>
/// <param name="MaxImmutableCount">Immutable queue capacity from the options.</param>
/// <param name="Stall">Current write-stall state.</param>
/// <param name="L0SlowdownTrigger">Level 0 file count at which writes slow down.</param>
/// <param name="L0StopTrigger">Level 0 file count at which writes stop.</param>
internal sealed record LsmMemorySource(
    ulong ActiveWalNumber,
    long ActiveBytes,
    long BudgetBytes,
    IReadOnlyList<ulong> ImmutableWalNumbers,
    long ImmutableBytes,
    int MaxImmutableCount,
    StallState Stall,
    int L0SlowdownTrigger,
    int L0StopTrigger);

/// <summary>A running flush or compaction, before projection.</summary>
/// <param name="JobId">Engine job id.</param>
/// <param name="Kind">Flush or compaction.</param>
/// <param name="InputFileNumbers">Table inputs of a compaction; empty for a flush.</param>
/// <param name="TargetLevel">Level the outputs are written to.</param>
/// <param name="InputBytes">Input bytes from the begin event (the immutable MemTable for a flush).</param>
/// <param name="StartedAt">Begin event time.</param>
/// <param name="ExpectedDuration">
/// Duration expected from the throughput of earlier completed jobs of the same kind, or null when there
/// is no history; it only drives the progress sweep of the drawing and is never shown as a measurement.
/// </param>
/// <param name="InputLevels">
/// Level of each entry of <paramref name="InputFileNumbers"/> at begin, or null when unknown. A trivial move keeps
/// the input file number, so only a level change shows that it was installed.
/// </param>
internal sealed record LsmJobSource(
    ulong JobId,
    EngineJobKind Kind,
    IReadOnlyList<ulong> InputFileNumbers,
    int TargetLevel,
    long InputBytes,
    DateTimeOffset StartedAt,
    TimeSpan? ExpectedDuration,
    IReadOnlyList<int>? InputLevels = null);

/// <summary>Everything the projection reads for one model, captured on a background task.</summary>
/// <param name="SessionId">Session the capture belongs to.</param>
/// <param name="VersionId">Current version id.</param>
/// <param name="VisibleSequence">Visible sequence at capture.</param>
/// <param name="CapturedAt">Capture time.</param>
/// <param name="Shape">Level shape from the options.</param>
/// <param name="Files">Live table files of the current version.</param>
/// <param name="Memory">MemTable and stall state.</param>
/// <param name="Jobs">Running jobs from the engine events.</param>
internal sealed record LsmSnapshotSource(
    long SessionId,
    ulong VersionId,
    ulong VisibleSequence,
    DateTimeOffset CapturedAt,
    LsmShape Shape,
    IReadOnlyList<LsmFileSource> Files,
    LsmMemorySource Memory,
    IReadOnlyList<LsmJobSource> Jobs);
