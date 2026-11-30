using Stratum.Engine.IO;
using Stratum.Engine.Primitives.Comparers;
using Stratum.Engine.Read;
using Stratum.Engine.Version;
using Stratum.Engine.Wal;

namespace Stratum.Engine.Tests.Compaction;

/// <summary>One coordinator operation and the number of file-system boundaries recorded before it.</summary>
internal readonly record struct CoordinatorOperation(string Name, ulong Number, int Boundary);

/// <summary>The state recovered from the test manifest.</summary>
internal sealed record RecoveredState(List<FileMetadata>[] Levels, byte[]?[] CompactPointers, ulong? LogNumber, int EditCount)
{
    public bool Contains(int level, ulong number) => Levels[level].Exists(file => file.Number == number);
}

/// <summary>
/// A test double of the version layer seam: validates and persists edits in a manifest on the database file system,
/// serializes installations behind a private installer gate, publishes versions and views like the real installer
/// (the published view is rebuilt from the latest view, so concurrent rotations survive), and records the order of
/// its operations.
/// </summary>
internal sealed class TestVersionCoordinator : IVersionCoordinator, IDisposable
{
    public const string ManifestName = "MANIFEST-000001";

    private readonly CompactionTestKit _kit;
    private readonly InternalKeyComparer _comparer;
    private readonly IRandomAccessFile _manifestFile;
    private readonly LogWriter _manifest;
    private readonly HashSet<ulong> _pending = [];
    private readonly Lock _installer = new();
    private readonly List<CoordinatorOperation> _operations = [];
    private LsmVersion _version;
    private ReadView _view;
    private ulong _logNumber;
    private ulong _nextFileNumber;
    private Exception? _failure;

    public TestVersionCoordinator(CompactionTestKit kit, IReadOnlyList<FileMetadata>[]? levels = null,
        byte[]?[]? compactPointers = null, MemTableSegment? active = null, IReadOnlyList<MemTableSegment>? immutables = null,
        ulong nextFileNumber = 100, ulong visibleSequence = 1_000_000)
    {
        _kit = kit;
        _comparer = kit.Comparer;
        levels ??= Levels();
        compactPointers ??= new byte[]?[LsmVersion.LevelCount];
        active ??= CompactionTestKit.Segment(90);
        immutables ??= [];
        _nextFileNumber = nextFileNumber;
        _logNumber = immutables.Count > 0 ? immutables[^1].WalNumber : active.WalNumber;
        var initial = new VersionEdit { LogNumber = _logNumber };
        for (int level = 0; level < LsmVersion.LevelCount; level++)
        {
            foreach (FileMetadata file in levels[level])
            {
                initial.AddNewFile(level, file);
            }

            if (compactPointers[level] is { } pointer)
            {
                initial.SetCompactPointer(level, pointer);
            }
        }

        _manifestFile = kit.FileSystem.CreateFile(Path.Combine(kit.Directory, ManifestName));
        _manifest = new LogWriter(_manifestFile);
        _manifest.AddRecord(initial.Encode());
        _manifest.Sync();
        kit.FileSystem.SyncDirectory(kit.Directory);
        _version = new LsmVersion(1, _comparer, levels, compactPointers);
        _view = new ReadView(active, immutables, _version, visibleSequence);
        VisibleSequence = visibleSequence;
    }

    public Lock MetadataLock { get; } = new();

    public LsmVersion CurrentVersion => _version;

    public ReadView CurrentView => _view;

    public ulong VisibleSequence { get; }

    public ulong LogNumber => Volatile.Read(ref _logNumber);

    public ChangeSignal Changed { get; } = new();

    public Exception? Failure => Volatile.Read(ref _failure);

    /// <summary>Runs on the calling thread before the installer gate is taken.</summary>
    public Action? EnteringLogAndApply { get; set; }

    /// <summary>Runs on the installing thread, inside the installer gate, after validation and before the manifest
    /// append.</summary>
    public Action<VersionEdit>? BeforeAppend { get; set; }

    public List<VersionEdit> Edits { get; } = [];

    public CoordinatorOperation[] Operations
    {
        get
        {
            lock (_operations)
            {
                return [.. _operations];
            }
        }
    }

    public int PendingCount
    {
        get
        {
            lock (_pending)
            {
                return _pending.Count;
            }
        }
    }

    public static IReadOnlyList<FileMetadata>[] Levels(params (int Level, FileMetadata File)[] files)
    {
        var levels = new List<FileMetadata>[LsmVersion.LevelCount];
        for (int level = 0; level < levels.Length; level++)
        {
            levels[level] = [];
        }

        foreach ((int level, FileMetadata file) in files)
        {
            levels[level].Add(file);
        }

        return levels;
    }

    public ulong AllocatePendingFileNumber()
    {
        if (Failure is { } failure)
        {
            throw new StratumException(StratumErrorCode.BackgroundFailure, "The coordinator is faulted.", failure);
        }

        ulong number = Interlocked.Increment(ref _nextFileNumber) - 1;
        lock (_pending)
        {
            _pending.Add(number);
        }

        Record("allocate", number);
        return number;
    }

    public void ReleasePendingFileNumber(ulong number)
    {
        lock (_pending)
        {
            _pending.Remove(number);
        }

        Record("release", number);
    }

    public LsmVersion LogAndApply(VersionEdit edit, MemTableSegment? flushedMemTable)
    {
        EnteringLogAndApply?.Invoke();
        lock (_installer)
        {
            return LogAndApplyCore(edit, flushedMemTable);
        }
    }

    private LsmVersion LogAndApplyCore(VersionEdit edit, MemTableSegment? flushedMemTable)
    {
        if (Failure is { } failure)
        {
            throw new StratumException(StratumErrorCode.BackgroundFailure, "The coordinator is faulted.", failure);
        }

        ReadView current;
        LsmVersion next;
        ulong logNumber;
        lock (MetadataLock)
        {
            current = _view;
            if (edit.LogNumber is not null || edit.NextFileNumber is not null || edit.LastSequence is not null
                || edit.ComparerName is not null || edit.PrefixExtractorName is not null || edit.IsSnapshot)
            {
                throw new ArgumentException("The edit sets a coordinator-owned field.", nameof(edit));
            }

            if (flushedMemTable is not null
                && (current.Immutables.IsEmpty || !ReferenceEquals(current.Immutables[^1], flushedMemTable)))
            {
                throw new ArgumentException("Not the oldest immutable MemTable.", nameof(flushedMemTable));
            }

            var levels = new List<FileMetadata>[LsmVersion.LevelCount];
            byte[]?[] pointers = new byte[]?[LsmVersion.LevelCount];
            for (int level = 0; level < levels.Length; level++)
            {
                levels[level] = [.. _version.GetFiles(level)];
                pointers[level] = _version.TryGetCompactPointer(level, out ReadOnlySpan<byte> pointer) ? pointer.ToArray() : null;
            }

            foreach (DeletedFileEntry deleted in edit.DeletedFiles)
            {
                if (levels[deleted.Level].RemoveAll(file => file.Number == deleted.Number) != 1)
                {
                    throw new InvalidOperationException($"File {deleted.Number} is absent from level {deleted.Level}.");
                }
            }

            foreach (NewFileEntry added in edit.NewFiles)
            {
                if (_version.ContainsFile(added.Level, added.File.Number)
                    || Array.Exists(levels, files => files.Exists(file => file.Number == added.File.Number)))
                {
                    throw new InvalidOperationException($"File {added.File.Number} is already present.");
                }

                levels[added.Level].Add(added.File);
            }

            foreach (CompactPointerEntry entry in edit.CompactPointers)
            {
                pointers[entry.Level] = entry.InternalKey.ToArray();
            }

            next = new LsmVersion(_version.Id + 1, _comparer, levels, pointers);
            logNumber = flushedMemTable is null
                ? _logNumber
                : current.Immutables.Length > 1 ? current.Immutables[^2].WalNumber : current.Active.WalNumber;
        }

        edit.LogNumber = logNumber;
        BeforeAppend?.Invoke(edit);
        try
        {
            _manifest.AddRecord(edit.Encode());
            Record("append", 0);
            _manifest.Sync();
            Record("sync", 0);
        }
        catch (Exception error)
        {
            Volatile.Write(ref _failure, error);
            next.Release();
            Changed.Pulse();
            throw;
        }

        lock (MetadataLock)
        {
            // Publication rebuilds the view from the latest one: a rotation during the append must survive.
            ReadView latest = _view;
            ReadOnlySpan<MemTableSegment> immutables = latest.Immutables;
            if (flushedMemTable is not null)
            {
                Assert.Same(flushedMemTable, immutables[^1]);
                immutables = immutables[..^1];
            }

            ReadView view = new(latest.Active, immutables.ToArray(), next, latest.Ceiling);
            ReadView previousView = _view;
            LsmVersion previousVersion = _version;
            _view = view;
            _version = next;
            Volatile.Write(ref _logNumber, logNumber);
            Edits.Add(edit);
            Record("publish", 0);
            previousView.Release();
            previousVersion.Release();
        }

        Changed.Pulse();
        return next;
    }

    /// <summary>Installs a new active MemTable; the previous one becomes the newest immutable.</summary>
    public void Rotate(MemTableSegment next)
    {
        lock (MetadataLock)
        {
            ReadView current = _view;
            var immutables = new List<MemTableSegment> { current.Active };
            immutables.AddRange(current.Immutables.ToArray());
            _view = new ReadView(next, immutables, _version, current.Ceiling);
            current.Release();
        }

        Changed.Pulse();
    }

    /// <summary>Replays the test manifest from the file system, ignoring a damaged tail.</summary>
    public static RecoveredState Recover(IFileSystem fileSystem, string directory)
    {
        var levels = new List<FileMetadata>[LsmVersion.LevelCount];
        for (int level = 0; level < levels.Length; level++)
        {
            levels[level] = [];
        }

        byte[]?[] pointers = new byte[]?[LsmVersion.LevelCount];
        ulong? logNumber = null;
        int edits = 0;
        using IRandomAccessFile file = fileSystem.OpenFile(Path.Combine(directory, ManifestName));
        using var reader = new LogReader(file, ManifestName);
        while (reader.ReadRecord(out ReadOnlySpan<byte> record) == LogReadResult.Record)
        {
            var edit = VersionEdit.Decode(record, ManifestName, reader.RecordOffset);
            foreach (DeletedFileEntry deleted in edit.DeletedFiles)
            {
                Assert.Equal(1, levels[deleted.Level].RemoveAll(meta => meta.Number == deleted.Number));
            }

            foreach (NewFileEntry added in edit.NewFiles)
            {
                levels[added.Level].Add(added.File);
            }

            foreach (CompactPointerEntry pointer in edit.CompactPointers)
            {
                pointers[pointer.Level] = pointer.InternalKey.ToArray();
            }

            logNumber = edit.LogNumber ?? logNumber;
            edits++;
        }

        return new RecoveredState(levels, pointers, logNumber, edits);
    }

    public void Dispose()
    {
        lock (MetadataLock)
        {
            _view.Release();
            _version.Release();
        }

        _manifest.Dispose();
        _manifestFile.Dispose();
    }

    private void Record(string name, ulong number)
    {
        lock (_operations)
        {
            _operations.Add(new CoordinatorOperation(name, number, _kit.FileSystem.Boundaries.Length));
        }
    }
}
