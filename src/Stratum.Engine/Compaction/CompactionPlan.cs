using Stratum.Engine.Version;

namespace Stratum.Engine.Compaction;

/// <summary>The inputs of one compaction from <see cref="Level"/> to <see cref="OutputLevel"/>, chosen by the
/// <see cref="CompactionPicker"/> (ADR 0008).</summary>
/// <remarks>Immutable. The file lists are in level order; they reference metadata of the version the plan was
/// picked from, which the job keeps referenced until it ends.</remarks>
internal sealed class CompactionPlan
{
    internal CompactionPlan(int level, IReadOnlyList<FileMetadata> inputs, IReadOnlyList<FileMetadata> nextLevelInputs,
        IReadOnlyList<FileMetadata> grandparents, bool isTrivialMove, ReadOnlyMemory<byte> compactPointer)
    {
        Level = level;
        Inputs = inputs;
        NextLevelInputs = nextLevelInputs;
        Grandparents = grandparents;
        IsTrivialMove = isTrivialMove;
        CompactPointer = compactPointer;
    }

    /// <summary>Gets the source level, 0 to 5.</summary>
    public int Level { get; }

    /// <summary>Gets the output level, <see cref="Level"/> + 1.</summary>
    public int OutputLevel => Level + 1;

    /// <summary>Gets the source-level inputs.</summary>
    public IReadOnlyList<FileMetadata> Inputs { get; }

    /// <summary>Gets the output-level files overlapping the inputs.</summary>
    public IReadOnlyList<FileMetadata> NextLevelInputs { get; }

    /// <summary>Gets the files of <see cref="OutputLevel"/> + 1 overlapping the combined input range; empty when the
    /// output level is 6.</summary>
    public IReadOnlyList<FileMetadata> Grandparents { get; }

    /// <summary>Gets a value indicating whether the single input moves to the output level without a rewrite.
    /// </summary>
    public bool IsTrivialMove { get; }

    /// <summary>Gets the largest internal key of <see cref="Inputs"/>, the next compact pointer of
    /// <see cref="Level"/>.</summary>
    public ReadOnlyMemory<byte> CompactPointer { get; }
}
