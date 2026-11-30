using Stratum.Engine.Primitives.Comparers;
using Stratum.Engine.Version;

namespace Stratum.Engine.Compaction;

/// <summary>
/// Leveled compaction selection (ADR 0008, ARCHITECTURE.md 8.2): level scores, compact-pointer rotation, level-0
/// overlap closure, expansion to a fixed point, grandparent overlap and trivial moves.
/// </summary>
/// <remarks>Stateless apart from the options; every method only reads the version it is given, so it is
/// thread-safe. The caller holds a reference on that version for as long as it uses a returned plan.</remarks>
internal sealed class CompactionPicker
{
    /// <summary>The grandparent overlap limit and the trivial-move bound, in target file sizes.</summary>
    internal const long GrandparentOverlapFactor = 10;

    private readonly StratumOptions _options;
    private readonly InternalKeyComparer _comparer;
    private readonly IKeyComparer _userComparer;

    /// <summary>Initializes a new picker.</summary>
    /// <param name="options">The database options.</param>
    /// <param name="comparer">The database internal key comparer.</param>
    public CompactionPicker(StratumOptions options, InternalKeyComparer comparer)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(comparer);
        _options = options;
        _comparer = comparer;
        _userComparer = comparer.UserComparer;
        MaxGrandparentOverlapBytes = SaturatingMultiply(options.TargetFileBytes, GrandparentOverlapFactor);
    }

    /// <summary>Gets ten target file sizes: the grandparent overlap that cuts an output early and the largest
    /// grandparent overlap a trivial move may keep.</summary>
    internal long MaxGrandparentOverlapBytes { get; }

    /// <summary>Gets the size target of a level: <c>Level1Bytes * LevelSizeMultiplier^(level - 1)</c>, saturated at
    /// <see cref="long.MaxValue"/>.</summary>
    /// <param name="options">The database options.</param>
    /// <param name="level">The level, 1 to 5.</param>
    /// <returns>The target in bytes.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="level"/> is not 1 to 5.</exception>
    public static long GetLevelTargetBytes(StratumOptions options, int level)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfLessThan(level, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(level, LsmVersion.MaxLevel - 1);
        long target = options.Level1Bytes;
        for (int current = 2; current <= level; current++)
        {
            target = SaturatingMultiply(target, options.LevelSizeMultiplier);
        }

        return target;
    }

    /// <summary>Gets the compaction score of a level: level-0 file count divided by
    /// <see cref="StratumOptions.L0CompactionTrigger"/>, level bytes divided by the target for levels 1 to 5, and 0
    /// for the terminal level 6.</summary>
    /// <param name="version">The version.</param>
    /// <param name="level">The level, 0 to 6.</param>
    /// <returns>The score; a level is eligible at 1 or more.</returns>
    public double GetScore(LsmVersion version, int level)
    {
        ArgumentNullException.ThrowIfNull(version);
        ArgumentOutOfRangeException.ThrowIfNegative(level);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(level, LsmVersion.MaxLevel);
        return level switch
        {
            0 => version.GetFileCount(0) / (double)_options.L0CompactionTrigger,
            LsmVersion.MaxLevel => 0,
            _ => version.GetLevelBytes(level) / (double)GetLevelTargetBytes(_options, level),
        };
    }

    /// <summary>Gets the estimated compaction debt: the bytes above target at levels 1 to 5 plus all level-0 bytes
    /// once the level-0 file count reaches the trigger.</summary>
    /// <param name="version">The version.</param>
    /// <returns>The pending bytes.</returns>
    public long GetPendingBytes(LsmVersion version)
    {
        ArgumentNullException.ThrowIfNull(version);
        long pending = version.GetFileCount(0) >= _options.L0CompactionTrigger ? version.GetLevelBytes(0) : 0;
        for (int level = 1; level < LsmVersion.MaxLevel; level++)
        {
            long excess = version.GetLevelBytes(level) - GetLevelTargetBytes(_options, level);
            if (excess > 0)
            {
                pending = SaturatingAdd(pending, excess);
            }
        }

        return pending;
    }

    /// <summary>Picks the automatic compaction of the highest-scoring eligible level (ties to the shallower level),
    /// starting at the first file after the level's compact pointer.</summary>
    /// <param name="version">The version.</param>
    /// <returns>The plan, or <see langword="null"/> when no level scores 1 or more.</returns>
    public CompactionPlan? PickAutomatic(LsmVersion version)
    {
        ArgumentNullException.ThrowIfNull(version);
        int best = -1;
        double bestScore = 0;
        for (int level = 0; level < LsmVersion.MaxLevel; level++)
        {
            double score = GetScore(version, level);
            if (score >= 1 && (best < 0 || score > bestScore))
            {
                best = level;
                bestScore = score;
            }
        }

        if (best < 0)
        {
            return null;
        }

        List<FileMetadata> inputs = [SelectSeed(version, best)];
        return Expand(version, best, inputs);
    }

    /// <summary>Picks the files of <paramref name="level"/> intersecting the half-open user-key range
    /// <c>[start, end)</c>, expanded like an automatic compaction.</summary>
    /// <param name="version">The version.</param>
    /// <param name="level">The source level, 0 to 5.</param>
    /// <param name="start">The inclusive lower end; empty means unbounded.</param>
    /// <param name="end">The exclusive upper end; empty means unbounded. A file whose smallest user key equals it does
    /// not intersect.</param>
    /// <returns>The plan, or <see langword="null"/> when no file of the level intersects.</returns>
    public CompactionPlan? PickRange(LsmVersion version, int level, ReadOnlySpan<byte> start, ReadOnlySpan<byte> end)
    {
        ArgumentNullException.ThrowIfNull(version);
        ArgumentOutOfRangeException.ThrowIfNegative(level);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(level, LsmVersion.MaxLevel - 1);
        var inputs = new List<FileMetadata>();
        foreach (FileMetadata file in version.GetFiles(level))
        {
            if ((start.IsEmpty || _userComparer.Compare(file.LargestUserKey, start) >= 0)
                && (end.IsEmpty || _userComparer.Compare(file.SmallestUserKey, end) < 0))
            {
                inputs.Add(file);
            }
        }

        return inputs.Count == 0 ? null : Expand(version, level, inputs);
    }

    /// <summary>Selects the first file of a level whose largest internal key orders after the level's compact
    /// pointer, ordering files by largest internal key and then file number, and wrapping to the first.</summary>
    /// <param name="version">The version.</param>
    /// <param name="level">A non-empty level.</param>
    /// <returns>The seed file.</returns>
    internal FileMetadata SelectSeed(LsmVersion version, int level)
    {
        bool hasPointer = version.TryGetCompactPointer(level, out ReadOnlySpan<byte> pointer);
        FileMetadata? first = null;
        FileMetadata? afterPointer = null;
        foreach (FileMetadata file in version.GetFiles(level))
        {
            if (first is null || CompareByLargest(file, first) < 0)
            {
                first = file;
            }

            if (hasPointer && _comparer.Compare(file.Largest, pointer) > 0
                && (afterPointer is null || CompareByLargest(file, afterPointer) < 0))
            {
                afterPointer = file;
            }
        }

        return afterPointer ?? first!;
    }

    private int CompareByLargest(FileMetadata left, FileMetadata right)
    {
        int order = _comparer.Compare(left.Largest, right.Largest);
        return order != 0 ? order : left.Number.CompareTo(right.Number);
    }

    private CompactionPlan Expand(LsmVersion version, int level, List<FileMetadata> inputs)
    {
        int outputLevel = level + 1;
        if (level == 0)
        {
            inputs = CloseLevel0(version, inputs);
        }

        var next = new List<FileMetadata>();
        while (true)
        {
            GetRange(inputs, null, out FileMetadata low, out FileMetadata high);
            next.Clear();
            version.GetOverlappingFiles(outputLevel, low.SmallestUserKey, high.LargestUserKey, next);
            GetRange(inputs, next, out low, out high);
            var expanded = new List<FileMetadata>();
            version.GetOverlappingFiles(level, low.SmallestUserKey, high.LargestUserKey, expanded);
            if (level == 0)
            {
                expanded = CloseLevel0(version, expanded);
            }

            if (expanded.Count == inputs.Count)
            {
                break;
            }

            inputs = expanded;
        }

        var grandparents = new List<FileMetadata>();
        if (outputLevel < LsmVersion.MaxLevel)
        {
            GetRange(inputs, next, out FileMetadata low, out FileMetadata high);
            version.GetOverlappingFiles(outputLevel + 1, low.SmallestUserKey, high.LargestUserKey, grandparents);
        }

        long grandparentBytes = 0;
        foreach (FileMetadata file in grandparents)
        {
            grandparentBytes = SaturatingAdd(grandparentBytes, file.Size);
        }

        FileMetadata largest = inputs[0];
        foreach (FileMetadata file in inputs)
        {
            if (_comparer.Compare(file.Largest, largest.Largest) > 0)
            {
                largest = file;
            }
        }

        bool trivial = inputs.Count == 1 && next.Count == 0 && grandparentBytes <= MaxGrandparentOverlapBytes;
        return new CompactionPlan(level, inputs, next, grandparents, trivial, largest.LargestMemory);
    }

    private List<FileMetadata> CloseLevel0(LsmVersion version, List<FileMetadata> files)
    {
        while (true)
        {
            GetRange(files, null, out FileMetadata low, out FileMetadata high);
            var closure = new List<FileMetadata>();
            version.GetOverlappingFiles(0, low.SmallestUserKey, high.LargestUserKey, closure);
            if (closure.Count == files.Count)
            {
                return closure;
            }

            files = closure;
        }
    }

    private void GetRange(List<FileMetadata> first, List<FileMetadata>? second, out FileMetadata low,
        out FileMetadata high)
    {
        low = first[0];
        high = first[0];
        Widen(first, ref low, ref high);
        if (second is not null)
        {
            Widen(second, ref low, ref high);
        }
    }

    private void Widen(List<FileMetadata> files, ref FileMetadata low, ref FileMetadata high)
    {
        foreach (FileMetadata file in files)
        {
            if (_userComparer.Compare(file.SmallestUserKey, low.SmallestUserKey) < 0)
            {
                low = file;
            }

            if (_userComparer.Compare(file.LargestUserKey, high.LargestUserKey) > 0)
            {
                high = file;
            }
        }
    }

    private static long SaturatingMultiply(long value, long factor) =>
        value > long.MaxValue / factor ? long.MaxValue : value * factor;

    private static long SaturatingAdd(long left, long right) =>
        left > long.MaxValue - right ? long.MaxValue : left + right;
}
