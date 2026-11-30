using Stratum.Engine.IO;
using Stratum.Engine.Primitives.Comparers;
using Stratum.Engine.Read;
using Stratum.Engine.Wal;

namespace Stratum.Engine.Version;

/// <summary>Serializes durable metadata edits and publishes immutable read views.</summary>
internal sealed class VersionSet : IVersionCoordinator, IDisposable, IThreadPoolWorkItem
{
    public const long DefaultManifestRollBytes = 64L * 1024 * 1024;
    private const int RecordLimit = 1024 * 1024 * 1024;
    private readonly IFileSystem _fileSystem;
    private readonly string _directory;
    private readonly StratumOptions _options;
    private readonly long _rollBytes;
    private readonly Lock _installer = new();
    private readonly Lock _liveLock = new();
    private readonly HashSet<LsmVersion> _live = [];
    private readonly HashSet<ulong> _pending = [];
    private readonly Dictionary<ulong, int> _pins = [];
    private LsmVersion _current;
    private ReadViewSlot? _views;
    private IRandomAccessFile? _manifest;
    private LogWriter? _writer;
    private ulong _next = 1;
    private ulong _log;
    private ulong _durableLog;
    private int _obsoleteRequested;
    private ulong _last;
    private ulong _visible;
    private ulong _manifestNumber;
    private Exception? _failure;
    private Action? _obsolete;
    private bool _disposed;

    private VersionSet(IFileSystem fileSystem, string directory, StratumOptions options, long manifestRollBytes)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        ArgumentException.ThrowIfNullOrEmpty(directory);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(manifestRollBytes);
        _fileSystem = fileSystem;
        _directory = directory;
        _options = options;
        _rollBytes = manifestRollBytes;
        var levels = new IReadOnlyList<FileMetadata>[LsmVersion.LevelCount];
        for (int i = 0; i < levels.Length; i++) { levels[i] = Array.Empty<FileMetadata>(); }
        _current = Track(new LsmVersion(0, new InternalKeyComparer(options.Comparer), levels,
            new byte[]?[LsmVersion.LevelCount], Released));
    }

    public Lock MetadataLock { get; } = new();
    public ChangeSignal Changed { get; } = new();
    public LsmVersion CurrentVersion => _current;
    public ReadView CurrentView => (_views ?? throw new InvalidOperationException("The version set has not started.")).Current;
    public ulong VisibleSequence => Volatile.Read(ref _visible);
    public ulong LogNumber => Volatile.Read(ref _durableLog);
    public ulong LastSequence => Volatile.Read(ref _last);
    public ulong NextFileNumber => Volatile.Read(ref _next);
    public ulong ManifestNumber => Volatile.Read(ref _manifestNumber);
    public string? RecordedPrefixExtractorName { get; private set; }
    public Exception? Failure => Volatile.Read(ref _failure);
    public int LiveVersionCount { get { lock (_liveLock) { return _live.Count; } } }

    public static VersionSet CreateEmpty(IFileSystem fileSystem, string directory, StratumOptions options,
        long manifestRollBytes = DefaultManifestRollBytes) => new(fileSystem, directory, options, manifestRollBytes);

    public static VersionSet Recover(IFileSystem fileSystem, string directory, StratumOptions options,
        long manifestRollBytes = DefaultManifestRollBytes)
    {
        var result = new VersionSet(fileSystem, directory, options, manifestRollBytes);
        try
        {
            string name = CurrentFile.Read(fileSystem, directory);
            if (!DatabaseFileNames.TryParse(name, out _, out long number)) { throw Corruption(name, 0); }
            result._manifestNumber = (ulong)number;
            using IRandomAccessFile file = fileSystem.OpenFile(Path.Combine(directory, name));
            using var reader = new LogReader(file, name, RecordLimit);
            bool first = true;
            long? defect = null;
            while (true)
            {
                LogReadResult status = reader.ReadRecord(out ReadOnlySpan<byte> record);
                if (status == LogReadResult.EndOfFile) { break; }
                if (status == LogReadResult.Defect)
                {
                    if (ManifestTail.ExceedsRecordLimit(file, reader.DefectOffset, RecordLimit))
                    { throw Corruption(name, reader.DefectOffset); }
                    defect ??= reader.DefectOffset; continue;
                }
                if (defect.HasValue) { throw Corruption(name, defect.Value); }
                var edit = VersionEdit.Decode(record, name, reader.RecordOffset);
                if (edit.IsSnapshot != first) { throw Corruption(name, reader.RecordOffset); }
                result.Replay(edit, name, reader.RecordOffset);
                first = false;
            }
            if (first) { throw Corruption(name, 0); }
            if (defect.HasValue && ManifestTail.HasCompleteRecordAfter(file, defect.Value))
            {
                throw Corruption(name, defect.Value);
            }
            if (result.ManifestNumber >= result.NextFileNumber) { throw Corruption(name, 0); }
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    private void Replay(VersionEdit edit, string name, long offset)
    {
        if (edit.ComparerName is { } comparer && comparer != _options.Comparer.Name)
        { throw new StratumException(StratumErrorCode.IdentityMismatch, "The manifest comparer does not match."); }
        string? extractor = string.IsNullOrEmpty(edit.PrefixExtractorName)
            ? RecordedPrefixExtractorName ?? edit.PrefixExtractorName : edit.PrefixExtractorName;
        if (!string.IsNullOrEmpty(extractor) && _options.PrefixExtractor is { } configured && extractor != configured.Name)
        { throw new StratumException(StratumErrorCode.IdentityMismatch, "The manifest prefix extractor does not match."); }
        if (edit.LogNumber < _log || edit.NextFileNumber < _next || edit.LastSequence < _last)
        { throw Corruption(name, offset); }
        edit.ValidateKeyOrder(_current.Comparer, name, offset);
        LsmVersion next;
        try { next = Build(edit); }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException)
        { throw Corruption(name, offset); }
        ulong limit = edit.NextFileNumber ?? _next;
        bool invalid = (edit.LogNumber ?? _log) >= limit;
        foreach (NewFileEntry entry in edit.NewFiles) { invalid |= entry.File.Number >= limit; }
        foreach (DeletedFileEntry entry in edit.DeletedFiles) { invalid |= entry.Number >= limit; }
        if (invalid) { next.Release(); throw Corruption(name, offset); }
        ReplaceVersion(next);
        _log = edit.LogNumber ?? _log;
        _durableLog = _log;
        _next = limit;
        _last = edit.LastSequence ?? _last;
        RecordedPrefixExtractorName = extractor;
    }

    public void MarkFileNumberUsed(ulong number)
    {
        ArgumentOutOfRangeException.ThrowIfZero(number);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(number, FileMetadata.MaxFileNumber);
        lock (MetadataLock) { Check(); _next = Math.Max(_next, number + 1); }
    }

    public ulong AllocateFileNumber()
    {
        lock (MetadataLock) { Check(); return Allocate(); }
    }

    public ulong AllocatePendingFileNumber()
    {
        lock (MetadataLock) { Check(); ulong number = Allocate(); _pending.Add(number); return number; }
    }

    public void ReleasePendingFileNumber(ulong number)
    {
        lock (MetadataLock) { _pending.Remove(number); }
        _obsolete?.Invoke();
    }

    private ulong Allocate()
    {
        if (_next > FileMetadata.MaxFileNumber)
        { throw new InvalidOperationException("The file number space is exhausted."); }
        return _next++;
    }

    public void ApplyRecovered(VersionEdit edit)
    {
        ArgumentNullException.ThrowIfNull(edit);
        RejectOwned(edit, allowRecovery: true);
        lock (MetadataLock)
        {
            Check();
            if (_views is not null) { throw new InvalidOperationException("Recovery has already completed."); }
            if (edit.LogNumber < _log) { throw new ArgumentException("The log number cannot decrease.", nameof(edit)); }
            LsmVersion next = Build(edit);
            ReplaceVersion(next);
            _log = edit.LogNumber ?? _log;
            _last = Math.Max(_last, edit.LastSequence ?? 0);
        }
    }

    public void WriteSnapshotManifest()
    {
        lock (_installer)
        {
            VersionEdit snapshot;
            ulong number;
            ulong temporary;
            lock (MetadataLock)
            {
                Check();
                if (_log == 0) { throw new InvalidOperationException("A live log number is required."); }
                if (_next >= FileMetadata.MaxFileNumber) { throw new InvalidOperationException("Two file numbers are required for a manifest."); }
                number = Allocate(); _pending.Add(number);
                temporary = Allocate(); _pending.Add(temporary);
                snapshot = Snapshot();
            }
            IRandomAccessFile? file = null;
            LogWriter? writer = null;
            try
            {
                file = _fileSystem.CreateFile(Path.Combine(_directory, DatabaseFileNames.Manifest((long)number)));
                writer = new LogWriter(file, maxRecordLength: RecordLimit);
                writer.AddRecord(snapshot.Encode());
                writer.Sync();
                _fileSystem.SyncDirectory(_directory);
                CurrentFile.Replace(_fileSystem, _directory, (long)number, (long)temporary);
                LogWriter? oldWriter = _writer;
                IRandomAccessFile? oldFile = _manifest;
                lock (MetadataLock)
                {
                    _writer = writer; _manifest = file; _manifestNumber = number;
                    _durableLog = snapshot.LogNumber!.Value;
                    _last = snapshot.LastSequence!.Value;
                    RecordedPrefixExtractorName = snapshot.PrefixExtractorName;
                    _pending.Remove(number); _pending.Remove(temporary);
                }
                writer = null; file = null;
                oldWriter?.Dispose(); oldFile?.Dispose();
            }
            catch (Exception error) { Fault(error); throw; }
            finally { writer?.Dispose(); file?.Dispose(); }
            Changed.Pulse(); _obsolete?.Invoke();
        }
    }

    private VersionEdit Snapshot()
    {
        var edit = new VersionEdit
        {
            IsSnapshot = true,
            ComparerName = _options.Comparer.Name,
            LogNumber = _log,
            NextFileNumber = _next,
            LastSequence = Math.Max(_last, _visible),
            PrefixExtractorName = _options.PrefixExtractor?.Name ?? RecordedPrefixExtractorName ?? string.Empty,
        };
        for (int level = 0; level < LsmVersion.LevelCount; level++)
        {
            foreach (FileMetadata file in _current.GetFiles(level)) { edit.AddNewFile(level, file); }
            if (_current.TryGetCompactPointer(level, out ReadOnlySpan<byte> pointer)) { edit.SetCompactPointer(level, pointer); }
        }
        return edit;
    }

    public void Start(MemTableSegment active, IReadOnlyList<MemTableSegment> immutablesNewestFirst, ulong visibleSequence)
    {
        lock (MetadataLock)
        {
            Check();
            if (_views is not null) { throw new InvalidOperationException("The version set has already started."); }
            _views = new ReadViewSlot(new ReadView(active, immutablesNewestFirst, _current, visibleSequence));
            _visible = visibleSequence;
        }
    }

    public void SetObsoleteFileListener(Action listener) { ArgumentNullException.ThrowIfNull(listener); Volatile.Write(ref _obsolete, listener); }
    public ReadView AcquireView() => (_views ?? throw new InvalidOperationException("The version set has not started.")).Acquire();

    public void PublishVisibleSequence(ulong sequence)
    {
        lock (MetadataLock) { Check(); CurrentView.PublishCeiling(sequence); Volatile.Write(ref _visible, sequence); }
        Changed.Pulse();
    }

    public void InstallActiveMemTable(MemTableSegment next)
    {
        ArgumentNullException.ThrowIfNull(next);
        lock (MetadataLock)
        {
            Check(); ReadView view = CurrentView;
            if (next.WalNumber <= view.Active.WalNumber) { throw new ArgumentException("The WAL number must increase.", nameof(next)); }
            var immutables = new MemTableSegment[view.Immutables.Length + 1];
            immutables[0] = view.Active; view.Immutables.CopyTo(immutables.AsSpan(1));
            _views!.Publish(new ReadView(next, immutables, _current, view.Ceiling));
        }
        Changed.Pulse();
    }

    /// <remarks>A rollover failure can throw after the edit is durable and published. Failure stops further installation and collection.</remarks>
    public LsmVersion LogAndApply(VersionEdit edit, MemTableSegment? flushedMemTable)
    {
        ArgumentNullException.ThrowIfNull(edit);
        lock (_installer)
        {
            LsmVersion next;
            VersionEdit durable;
            lock (MetadataLock)
            {
                Check(); RejectOwned(edit, allowRecovery: false);
                ReadView view = CurrentView;
                if (flushedMemTable is not null && (view.Immutables.IsEmpty || !ReferenceEquals(flushedMemTable, view.Immutables[^1])))
                { throw new ArgumentException("Only the oldest immutable MemTable may be flushed.", nameof(flushedMemTable)); }
                if (_writer is null) { throw new InvalidOperationException("A writable manifest is required."); }
                durable = VersionEdit.Decode(edit.Encode(), "manifest", 0);
                durable.LogNumber = flushedMemTable is null ? _log : view.Immutables.Length > 1
                    ? view.Immutables[^2].WalNumber : view.Active.WalNumber;
                durable.NextFileNumber = _next; durable.LastSequence = Math.Max(_last, _visible);
                next = Build(durable);
            }
            try { _writer.AddRecord(durable.Encode()); _writer.Sync(); }
            catch (Exception error) { next.Release(); Fault(error); throw; }
            lock (MetadataLock)
            {
                ReadView view = CurrentView;
                MemTableSegment[] immutables = view.Immutables[..(view.Immutables.Length - (flushedMemTable is null ? 0 : 1))].ToArray();
                ReplaceVersion(next);
                _views!.Publish(new ReadView(view.Active, immutables, next, view.Ceiling));
                Volatile.Write(ref _log, durable.LogNumber!.Value);
                Volatile.Write(ref _durableLog, durable.LogNumber.Value);
                Volatile.Write(ref _last, durable.LastSequence!.Value);
            }
            Changed.Pulse(); _obsolete?.Invoke();
            if (_writer.Length > _rollBytes) { WriteSnapshotManifest(); }
            return next;
        }
    }

    private static void RejectOwned(VersionEdit edit, bool allowRecovery)
    {
        if (edit.NextFileNumber.HasValue || edit.ComparerName is not null || edit.PrefixExtractorName is not null
            || edit.IsSnapshot || (!allowRecovery && (edit.LogNumber.HasValue || edit.LastSequence.HasValue)))
        { throw new ArgumentException("The edit sets coordinator-owned fields.", nameof(edit)); }
    }

    private LsmVersion Build(VersionEdit edit)
    {
        var levels = new IReadOnlyList<FileMetadata>[LsmVersion.LevelCount];
        byte[]?[] pointers = new byte[]?[LsmVersion.LevelCount];
        HashSet<ulong> numbers = [];
        _current.AddFileNumbersTo(numbers);
        foreach (DeletedFileEntry deleted in edit.DeletedFiles)
        {
            if (!_current.ContainsFile(deleted.Level, deleted.Number)) { throw new InvalidOperationException("A deleted file is absent."); }
            numbers.Remove(deleted.Number);
        }
        foreach (NewFileEntry added in edit.NewFiles)
        { if (!numbers.Add(added.File.Number)) { throw new InvalidOperationException("An added file is already present."); } }
        for (int level = 0; level < levels.Length; level++)
        {
            var files = new List<FileMetadata>();
            foreach (FileMetadata file in _current.GetFiles(level))
            {
                bool deleted = false;
                foreach (DeletedFileEntry entry in edit.DeletedFiles) { deleted |= entry.Level == level && entry.Number == file.Number; }
                if (!deleted) { files.Add(file); }
            }
            foreach (NewFileEntry entry in edit.NewFiles) { if (entry.Level == level) { files.Add(entry.File); } }
            levels[level] = files;
            if (_current.TryGetCompactPointer(level, out ReadOnlySpan<byte> pointer)) { pointers[level] = pointer.ToArray(); }
        }
        foreach (CompactPointerEntry pointer in edit.CompactPointers) { pointers[pointer.Level] = pointer.InternalKey.ToArray(); }
        return Track(new LsmVersion(_current.Id + 1, _current.Comparer, levels, pointers, Released));
    }

    private LsmVersion Track(LsmVersion version) { lock (_liveLock) { _live.Add(version); } return version; }
    private void Released(LsmVersion version)
    {
        lock (_liveLock) { _live.Remove(version); }
        // Only enqueue here: collection callbacks must run outside the releasing thread's locks.
        if (Volatile.Read(ref _obsolete) is not null && Interlocked.CompareExchange(ref _obsoleteRequested, 1, 0) == 0)
        { ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false); }
    }
    void IThreadPoolWorkItem.Execute()
    {
        if (ConsumeObsoleteFileRequest()) { _obsolete?.Invoke(); }
    }
    private bool ConsumeObsoleteFileRequest() => Interlocked.Exchange(ref _obsoleteRequested, 0) != 0;
    private void ReplaceVersion(LsmVersion next) { LsmVersion old = _current; _current = next; old.Release(); }
    public void ReportFailure(Exception error) => Fault(error ?? throw new ArgumentNullException(nameof(error)));
    private void Fault(Exception error) { Interlocked.CompareExchange(ref _failure, error, null); Changed.Pulse(); }
    private void Check()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (Failure is { } error) { throw new StratumException(StratumErrorCode.BackgroundFailure, "Metadata installation has stopped.", error); }
    }
    private static StratumCorruptionException Corruption(string name, long offset) => new("Invalid manifest state.", name, offset);

    /// <summary>
    /// Pins file numbers against obsolete-file collection until the returned pin is disposed. Pins nest: a number
    /// stays protected while any pin holds it. Numbers of any kind (table, log, manifest) may be pinned, including
    /// numbers that are not live; pinning never fails, also after a fault or disposal. Takes
    /// <see cref="MetadataLock"/>, so a caller that holds it can select live files and pin them atomically.
    /// </summary>
    /// <param name="numbers">The file numbers; duplicates are pinned once per occurrence.</param>
    /// <returns>The pin; its disposal releases every number once and requests a collection pass.</returns>
    internal FilePin PinFiles(ReadOnlySpan<ulong> numbers)
    {
        ulong[] pinned = numbers.ToArray();
        lock (MetadataLock)
        {
            foreach (ulong number in pinned)
            {
                ref int count = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(_pins, number, out _);
                count++;
            }
        }
        return new FilePin(this, pinned);
    }

    /// <summary>Releases the numbers of one pin and requests a collection pass; called once by <see cref="FilePin"/>.</summary>
    /// <param name="numbers">The pinned numbers.</param>
    internal void Unpin(ulong[] numbers)
    {
        lock (MetadataLock)
        {
            foreach (ulong number in numbers)
            {
                if (_pins.TryGetValue(number, out int count)) { if (count <= 1) { _pins.Remove(number); } else { _pins[number] = count - 1; } }
            }
        }
        _obsolete?.Invoke();
    }

    /// <summary>
    /// Captures the current manifest and its length while no edit is being appended (the installer gate is held), so
    /// every byte below the length belongs to a complete, synced record.
    /// </summary>
    /// <param name="manifestNumber">The current manifest number; 0 when no manifest exists.</param>
    /// <param name="length">The appended length of the writable manifest, or 0 when there is none.</param>
    /// <returns>False when no writable manifest is open (read-only or not yet written); the caller then uses the file
    /// length, which cannot change because nothing appends.</returns>
    internal bool TryCaptureManifestBoundary(out ulong manifestNumber, out long length)
    {
        lock (_installer)
        {
            lock (MetadataLock)
            {
                manifestNumber = _manifestNumber;
                if (_writer is null) { length = 0; return false; }
                length = _writer.Length;
                return true;
            }
        }
    }

    internal void CaptureLiveFiles(HashSet<ulong> tables, HashSet<ulong> pending, out ulong log, out ulong manifest)
    {
        lock (MetadataLock)
        {
            lock (_liveLock) { foreach (LsmVersion version in _live) { version.AddFileNumbersTo(tables); } }
            pending.UnionWith(_pending); pending.UnionWith(_pins.Keys); log = _durableLog; manifest = _manifestNumber;
        }
    }

    internal bool IsObsolete(DatabaseFileKind kind, ulong number)
    {
        lock (MetadataLock)
        {
            if (Failure is not null || _pending.Contains(number) || _pins.ContainsKey(number)) { return false; }
            if (kind == DatabaseFileKind.Table)
            {
                lock (_liveLock)
                {
                    foreach (LsmVersion version in _live)
                    {
                        for (int level = 0; level < LsmVersion.LevelCount; level++)
                        { if (version.ContainsFile(level, number)) { return false; } }
                    }
                }
                return true;
            }
            return kind switch
            {
                DatabaseFileKind.Log => number < _durableLog,
                DatabaseFileKind.Manifest => number != _manifestNumber,
                DatabaseFileKind.Temporary => true,
                _ => false,
            };
        }
    }

    public VersionDescription Describe()
    {
        lock (MetadataLock)
        {
            var files = new List<FileDescription>(); var pointers = new List<CompactionPointer>();
            var logs = new SortedSet<ulong>();
            if (_views is not null)
            {
                logs.Add(CurrentView.Active.WalNumber);
                foreach (MemTableSegment segment in CurrentView.Immutables) { logs.Add(segment.WalNumber); }
            }
            for (int level = 0; level < LsmVersion.LevelCount; level++)
            {
                foreach (FileMetadata file in _current.GetFiles(level)) { files.Add(file.Describe(level)); }
                if (_current.TryGetCompactPointer(level, out ReadOnlySpan<byte> pointer)) { pointers.Add(new CompactionPointer(level, pointer.ToArray())); }
            }
            return new VersionDescription(_current.Id, _visible, _log, _manifestNumber, new List<ulong>(logs), files, pointers);
        }
    }

    public void Dispose()
    {
        lock (_installer)
        {
            lock (MetadataLock)
            {
                if (_disposed) { return; }
                _disposed = true; _views?.Dispose(); _current.Release();
            }
            _writer?.Dispose(); _manifest?.Dispose();
        }
    }
}

