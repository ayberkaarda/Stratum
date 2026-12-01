using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Stratum.Studio.Services.Encoding;
using Stratum.Studio.Services.Engine;
using Stratum.Studio.Services.Formatting;

namespace Stratum.Studio.Services.Lsm;

/// <summary>One live table file placed on the shared key axis.</summary>
/// <param name="Number">File number.</param>
/// <param name="Level">Level 0 to 6.</param>
/// <param name="SizeBytes">Physical file size.</param>
/// <param name="KeyStart">Position of the smallest key on the key axis, 0 to 1.</param>
/// <param name="KeyEnd">Position of the largest key on the key axis, 0 to 1, never below <paramref name="KeyStart"/>.</param>
/// <param name="Lane">Row inside the level: level 0 files overlap and get one lane each, newest at 0; other levels use 0.</param>
/// <param name="SmallestKeyText">Smallest key as UTF-8 text, or hex when it is not valid UTF-8.</param>
/// <param name="LargestKeyText">Largest key as UTF-8 text, or hex when it is not valid UTF-8.</param>
/// <param name="SmallestSequence">Smallest sequence in the file.</param>
/// <param name="LargestSequence">Largest sequence in the file.</param>
/// <param name="TombstoneRatio">Tombstones divided by entries when known.</param>
/// <param name="CompactionJobId">The running compaction that reads this file, if any.</param>
internal sealed record LsmFile(
    ulong Number,
    int Level,
    long SizeBytes,
    double KeyStart,
    double KeyEnd,
    int Lane,
    string SmallestKeyText,
    string LargestKeyText,
    ulong SmallestSequence,
    ulong LargestSequence,
    double? TombstoneRatio,
    ulong? CompactionJobId)
{
    /// <summary>Tombstone ratio above which a file is hatched.</summary>
    public const double TombstoneHatchThreshold = 0.10;

    /// <summary>Gets the file name, for example <c>000082.sst</c>.</summary>
    public string FileName => DisplayName + ".sst";

    /// <summary>Gets the zero-padded file number, for example <c>000082</c>.</summary>
    public string DisplayName { get; } = Number.ToString("D6", CultureInfo.InvariantCulture);

    /// <summary>Gets the formatted size, for example <c>31.8 MiB</c>.</summary>
    public string SizeText { get; } = DisplayFormat.Bytes(SizeBytes);

    /// <summary>Gets whether the tombstone ratio is known and above <see cref="TombstoneHatchThreshold"/>.</summary>
    public bool HasManyTombstones => TombstoneRatio > TombstoneHatchThreshold;

    /// <summary>Gets whether a running compaction reads this file.</summary>
    public bool IsCompactionInput => CompactionJobId is not null;

    /// <summary>Returns the size relative to <paramref name="targetFileBytes"/>, clamped to 0..1.</summary>
    public double FillRatio(long targetFileBytes) =>
        targetFileBytes <= 0 ? 1 : Math.Clamp(SizeBytes / (double)targetFileBytes, 0, 1);
}

/// <summary>One level of the tree.</summary>
/// <param name="Number">Level number 0 to 6.</param>
/// <param name="Files">Files ordered by <see cref="LsmFile.KeyStart"/> (level 0: by lane).</param>
/// <param name="Bytes">Sum of the file sizes.</param>
/// <param name="TargetBytes">Byte target; null for level 0.</param>
/// <param name="Score">Level 0: files divided by the compaction trigger; other levels: bytes divided by the target.</param>
/// <param name="IsCompactionSource">Whether a running compaction picked this level as its source.</param>
/// <param name="LaneCount">Number of lanes the files use (level 0: one per file; others: 1 when not empty).</param>
internal sealed record LsmLevel(
    int Number,
    ImmutableArray<LsmFile> Files,
    long Bytes,
    long? TargetBytes,
    double Score,
    bool IsCompactionSource,
    int LaneCount)
{
    /// <summary>Gets the level name, for example <c>L2</c>.</summary>
    public string Name { get; } = "L" + Number.ToString(CultureInfo.InvariantCulture);

    /// <summary>Gets whether the level holds no file.</summary>
    public bool IsEmpty => Files.IsEmpty;
}

/// <summary>One immutable MemTable waiting for or being written by a flush.</summary>
/// <param name="WalNumber">WAL segment that holds its writes.</param>
/// <param name="Bytes">Arena charge (from the flush begin event when known, else an even share of the total).</param>
/// <param name="FlushJobId">Running flush writing it, if any.</param>
internal sealed record LsmImmutableMemTable(ulong WalNumber, long Bytes, ulong? FlushJobId)
{
    /// <summary>Gets the WAL file name, for example <c>000133.log</c>.</summary>
    public string WalFileName { get; } = WalNumber.ToString("D6", CultureInfo.InvariantCulture) + ".log";
}

/// <summary>MemTables and the write-stall gauge.</summary>
/// <param name="ActiveWalNumber">WAL segment of the active MemTable.</param>
/// <param name="ActiveBytes">Arena charge of the active MemTable.</param>
/// <param name="BudgetBytes">MemTable budget.</param>
/// <param name="Immutables">Immutable MemTables, oldest first.</param>
/// <param name="MaxImmutableCount">Immutable queue capacity.</param>
/// <param name="Stall">Current write-stall state.</param>
/// <param name="L0FileCount">Current level 0 file count.</param>
/// <param name="L0SlowdownTrigger">Level 0 count at which writes slow down.</param>
/// <param name="L0StopTrigger">Level 0 count at which writes stop.</param>
internal sealed record LsmMemory(
    ulong ActiveWalNumber,
    long ActiveBytes,
    long BudgetBytes,
    ImmutableArray<LsmImmutableMemTable> Immutables,
    int MaxImmutableCount,
    StallState Stall,
    int L0FileCount,
    int L0SlowdownTrigger,
    int L0StopTrigger)
{
    /// <summary>Gets the active WAL file name, for example <c>000135.log</c>.</summary>
    public string ActiveWalFileName { get; } = ActiveWalNumber.ToString("D6", CultureInfo.InvariantCulture) + ".log";

    /// <summary>Gets the active MemTable fill, 0 to 1.</summary>
    public double ActiveRatio => BudgetBytes <= 0 ? 0 : Math.Clamp(ActiveBytes / (double)BudgetBytes, 0, 1);
}

/// <summary>A running flush or compaction placed on the key axis.</summary>
/// <param name="JobId">Engine job id.</param>
/// <param name="Kind">Flush or compaction.</param>
/// <param name="SourceLevel">Lowest input level of a compaction; null for a flush.</param>
/// <param name="TargetLevel">Level the outputs are written to.</param>
/// <param name="InputFileNumbers">Table inputs of a compaction.</param>
/// <param name="InputBytes">Input bytes.</param>
/// <param name="InputWalNumber">WAL of the immutable MemTable a flush writes, when it could be matched.</param>
/// <param name="KeyStart">Start of the key span the outputs cover (a flush covers the whole axis).</param>
/// <param name="KeyEnd">End of that key span.</param>
/// <param name="StartedAt">Begin event time.</param>
/// <param name="ExpectedDuration">Expected duration from history, or null.</param>
internal sealed record LsmJob(
    ulong JobId,
    EngineJobKind Kind,
    int? SourceLevel,
    int TargetLevel,
    ImmutableArray<ulong> InputFileNumbers,
    long InputBytes,
    ulong? InputWalNumber,
    double KeyStart,
    double KeyEnd,
    DateTimeOffset StartedAt,
    TimeSpan? ExpectedDuration)
{
    /// <summary>Largest progress an estimate reports; the end event, not the clock, completes a job.</summary>
    public const double MaxEstimatedProgress = 0.97;

    /// <summary>
    /// Returns the elapsed share of <see cref="ExpectedDuration"/> at <paramref name="now"/>, at most
    /// <see cref="MaxEstimatedProgress"/>, or null without an expected duration. It drives the drawing only.
    /// </summary>
    public double? EstimatedProgress(DateTimeOffset now)
    {
        if (ExpectedDuration is not { } expected || expected <= TimeSpan.Zero)
        {
            return null;
        }

        double elapsed = (now - StartedAt).TotalSeconds;
        return Math.Clamp(elapsed / expected.TotalSeconds, 0, MaxEstimatedProgress);
    }
}

/// <summary>A labelled position on the key axis.</summary>
/// <param name="Position">0 to 1.</param>
/// <param name="Label">Shortened key text.</param>
internal sealed record LsmAxisTick(double Position, string Label);

/// <summary>
/// Immutable projection of the current version, MemTables and running jobs, shared by the LSM view
/// model and the <c>LsmTreeView</c> control. Every file sits on one shared key axis: positions follow
/// the sorted file boundaries, weighted by the bytes each file holds between them, so the deepest
/// level spans the width and upper levels line up above the keys they cover.
/// </summary>
internal sealed class LsmTreeModel
{
    /// <summary>Deepest level.</summary>
    public const int MaxLevel = 6;

    /// <summary>Number of levels, L0 to L6.</summary>
    public const int LevelCount = MaxLevel + 1;

    private readonly Dictionary<ulong, LsmFile> _files;
    private readonly Dictionary<ulong, LsmJob> _jobs;

    private LsmTreeModel(
        LsmSnapshotSource source,
        LsmMemory memory,
        ImmutableArray<LsmLevel> levels,
        ImmutableArray<LsmJob> jobs,
        ImmutableArray<LsmAxisTick> axis,
        Dictionary<ulong, LsmFile> files)
    {
        SessionId = source.SessionId;
        VersionId = source.VersionId;
        VisibleSequence = source.VisibleSequence;
        CapturedAt = source.CapturedAt;
        Shape = source.Shape;
        Memory = memory;
        Levels = levels;
        Jobs = jobs;
        Axis = axis;
        _files = files;
        _jobs = [];
        long total = 0;
        foreach (LsmLevel level in levels)
        {
            total += level.Bytes;
        }

        foreach (LsmJob job in jobs)
        {
            _jobs[job.JobId] = job;
        }

        TotalBytes = total;
    }

    /// <summary>Gets the session the model belongs to.</summary>
    public long SessionId { get; }

    /// <summary>Gets the version id.</summary>
    public ulong VersionId { get; }

    /// <summary>Gets the visible sequence at capture.</summary>
    public ulong VisibleSequence { get; }

    /// <summary>Gets the capture time.</summary>
    public DateTimeOffset CapturedAt { get; }

    /// <summary>Gets the level shape.</summary>
    public LsmShape Shape { get; }

    /// <summary>Gets the MemTable and stall state.</summary>
    public LsmMemory Memory { get; }

    /// <summary>Gets the seven levels, indexed by level number.</summary>
    public ImmutableArray<LsmLevel> Levels { get; }

    /// <summary>Gets the running jobs, ordered by job id.</summary>
    public ImmutableArray<LsmJob> Jobs { get; }

    /// <summary>Gets the key axis labels, ascending by position.</summary>
    public ImmutableArray<LsmAxisTick> Axis { get; }

    /// <summary>Gets the number of live files.</summary>
    public int FileCount => _files.Count;

    /// <summary>Gets the sum of the live file sizes.</summary>
    public long TotalBytes { get; }

    /// <summary>Finds a live file by number.</summary>
    public bool TryGetFile(ulong number, [NotNullWhen(true)] out LsmFile? file) => _files.TryGetValue(number, out file);

    /// <summary>Finds a running job by id.</summary>
    public bool TryGetJob(ulong jobId, [NotNullWhen(true)] out LsmJob? job) => _jobs.TryGetValue(jobId, out job);

    /// <summary>Returns whether <paramref name="number"/> is a live file of this model.</summary>
    public bool Contains(ulong number) => _files.ContainsKey(number);

    /// <summary>
    /// Projects <paramref name="source"/>: places files on the key axis, assigns level 0 lanes, marks
    /// compaction inputs, matches running flushes to immutable MemTables (oldest first) and scores levels.
    /// </summary>
    /// <exception cref="ArgumentException">A file level is outside 0..6 or a file number repeats.</exception>
    public static LsmTreeModel Create(LsmSnapshotSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        IReadOnlyList<LsmFileSource> sources = source.Files;
        Dictionary<ulong, ulong> inputs = [];
        foreach (LsmJobSource job in source.Jobs)
        {
            if (job.Kind != EngineJobKind.Compaction)
            {
                continue;
            }

            foreach (ulong number in job.InputFileNumbers)
            {
                inputs.TryAdd(number, job.JobId);
            }
        }

        var axis = LsmKeyAxis.Build(sources);
        Dictionary<ulong, LsmFile> files = new(sources.Count);
        var perLevel = new List<LsmFile>[LevelCount];
        for (int level = 0; level < LevelCount; level++)
        {
            perLevel[level] = [];
        }

        for (int index = 0; index < sources.Count; index++)
        {
            LsmFileSource file = sources[index];
            if (file.Level is < 0 or > MaxLevel)
            {
                throw new ArgumentException($"File {file.Number} has level {file.Level}; levels are 0 to {MaxLevel}.", nameof(source));
            }

            (double start, double end) = axis.Span(index);
            LsmFile projected = new(
                file.Number,
                file.Level,
                Math.Max(0, file.SizeBytes),
                start,
                end,
                0,
                ByteText.Format(file.SmallestKey.Span, ByteEncoding.Utf8),
                ByteText.Format(file.LargestKey.Span, ByteEncoding.Utf8),
                file.SmallestSequence,
                file.LargestSequence,
                file.TombstoneRatio,
                inputs.TryGetValue(file.Number, out ulong jobId) ? jobId : null);
            if (!files.TryAdd(file.Number, projected))
            {
                throw new ArgumentException($"File {file.Number} appears more than once.", nameof(source));
            }

            perLevel[file.Level].Add(projected);
        }

        ImmutableArray<LsmJob> jobs = ProjectJobs(source, files);
        ImmutableArray<LsmLevel> levels = ProjectLevels(source.Shape, perLevel, jobs, files);
        LsmMemory memory = ProjectMemory(source.Memory, jobs, levels[0].Files.Length);
        return new LsmTreeModel(source, memory, levels, jobs, axis.Ticks(), files);
    }

    private static ImmutableArray<LsmJob> ProjectJobs(LsmSnapshotSource source, Dictionary<ulong, LsmFile> files)
    {
        ImmutableArray<LsmJob>.Builder jobs = ImmutableArray.CreateBuilder<LsmJob>(source.Jobs.Count);
        List<ulong> walQueue = [.. source.Memory.ImmutableWalNumbers];
        walQueue.Sort();
        int nextWal = 0;
        foreach (LsmJobSource job in source.Jobs.OrderBy(static j => j.JobId))
        {
            int target = Math.Clamp(job.TargetLevel, 0, MaxLevel);
            if (job.Kind == EngineJobKind.Flush)
            {
                ulong? wal = nextWal < walQueue.Count ? walQueue[nextWal++] : null;
                jobs.Add(new LsmJob(job.JobId, job.Kind, null, target, [], job.InputBytes, wal, 0, 1, job.StartedAt, job.ExpectedDuration));
                continue;
            }

            double start = 1;
            double end = 0;
            int? sourceLevel = null;
            ImmutableArray<ulong>.Builder inputs = ImmutableArray.CreateBuilder<ulong>(job.InputFileNumbers.Count);
            foreach (ulong number in job.InputFileNumbers)
            {
                inputs.Add(number);
                if (!files.TryGetValue(number, out LsmFile? file))
                {
                    continue;
                }

                start = Math.Min(start, file.KeyStart);
                end = Math.Max(end, file.KeyEnd);
                sourceLevel = sourceLevel is { } known ? Math.Min(known, file.Level) : file.Level;
            }

            if (end < start)
            {
                (start, end) = (0, 1);
            }

            jobs.Add(new LsmJob(job.JobId, job.Kind, sourceLevel, target, inputs.ToImmutable(), job.InputBytes, null, start, end,
                job.StartedAt, job.ExpectedDuration));
        }

        return jobs.ToImmutable();
    }

    private static ImmutableArray<LsmLevel> ProjectLevels(
        LsmShape shape, List<LsmFile>[] perLevel, ImmutableArray<LsmJob> jobs, Dictionary<ulong, LsmFile> files)
    {
        ImmutableArray<LsmLevel>.Builder levels = ImmutableArray.CreateBuilder<LsmLevel>(LevelCount);
        for (int number = 0; number < LevelCount; number++)
        {
            List<LsmFile> list = perLevel[number];
            if (number == 0)
            {
                // Newest file (highest number) on top; each overlapping level 0 file gets its own lane.
                list.Sort(static (a, b) => b.Number.CompareTo(a.Number));
                for (int lane = 0; lane < list.Count; lane++)
                {
                    LsmFile laned = list[lane] with { Lane = lane };
                    list[lane] = laned;
                    files[laned.Number] = laned;
                }
            }
            else
            {
                list.Sort(static (a, b) =>
                {
                    int byStart = a.KeyStart.CompareTo(b.KeyStart);
                    return byStart != 0 ? byStart : a.Number.CompareTo(b.Number);
                });
            }

            long bytes = 0;
            foreach (LsmFile file in list)
            {
                bytes += file.SizeBytes;
            }

            long? target = shape.TargetBytes(number);
            double score = number == 0
                ? (shape.L0CompactionTrigger <= 0 ? 0 : list.Count / (double)shape.L0CompactionTrigger)
                : (target is > 0 ? bytes / (double)target.Value : 0);
            bool picked = false;
            foreach (LsmJob job in jobs)
            {
                picked |= job.Kind == EngineJobKind.Compaction && job.SourceLevel == number;
            }

            int lanes = number == 0 ? list.Count : (list.Count == 0 ? 0 : 1);
            levels.Add(new LsmLevel(number, [.. list], bytes, target, score, picked, lanes));
        }

        return levels.MoveToImmutable();
    }

    private static LsmMemory ProjectMemory(LsmMemorySource memory, ImmutableArray<LsmJob> jobs, int l0Count)
    {
        List<ulong> wals = [.. memory.ImmutableWalNumbers];
        wals.Sort();
        Dictionary<ulong, LsmJob> flushByWal = [];
        foreach (LsmJob job in jobs)
        {
            if (job.InputWalNumber is { } wal)
            {
                flushByWal[wal] = job;
            }
        }

        long known = 0;
        int unknown = 0;
        foreach (ulong wal in wals)
        {
            if (flushByWal.TryGetValue(wal, out LsmJob? job))
            {
                known += job.InputBytes;
            }
            else
            {
                unknown++;
            }
        }

        long share = unknown == 0 ? 0 : Math.Max(0, memory.ImmutableBytes - known) / unknown;
        ImmutableArray<LsmImmutableMemTable>.Builder immutables = ImmutableArray.CreateBuilder<LsmImmutableMemTable>(wals.Count);
        foreach (ulong wal in wals)
        {
            immutables.Add(flushByWal.TryGetValue(wal, out LsmJob? job)
                ? new LsmImmutableMemTable(wal, job.InputBytes, job.JobId)
                : new LsmImmutableMemTable(wal, share, null));
        }

        return new LsmMemory(memory.ActiveWalNumber, Math.Max(0, memory.ActiveBytes), Math.Max(0, memory.BudgetBytes),
            immutables.MoveToImmutable(), Math.Max(0, memory.MaxImmutableCount), memory.Stall, l0Count,
            memory.L0SlowdownTrigger, memory.L0StopTrigger);
    }
}
