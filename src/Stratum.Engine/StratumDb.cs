using System.Buffers;
using System.Globalization;
using Stratum.Engine.Cache;
using Stratum.Engine.Compaction;
using Stratum.Engine.Diagnostics;
using Stratum.Engine.IO;
using Stratum.Engine.Primitives;
using Stratum.Engine.Read;
using Stratum.Engine.Recovery;
using Stratum.Engine.Version;
using Stratum.Engine.Write;

namespace Stratum;

/// <summary>An open Stratum database: a crash-safe, ordered key-value store in one directory.</summary>
/// <remarks>
/// <para>
/// Every mutation is an atomic batch with a contiguous sequence range. Writes pass a bounded admission queue and one
/// writer loop that appends each group of batches to the write-ahead log, applies the strongest requested sync mode,
/// inserts the entries into the active MemTable and only then publishes them. A read without a snapshot sees every
/// write acknowledged before the read started. A read or iterator that uses a snapshot sees exactly the state at the
/// snapshot's sequence. An iterator created without a snapshot sees the state as of its creation for its whole
/// lifetime, so writes, overwrites and deletions acknowledged after that are not visible to it.
/// A write is durable when it used <see cref="SyncMode.Always"/>, or once a later
/// <see cref="FlushAsync"/> or a clean <see cref="DisposeAsync"/> completes; <see cref="SyncMode.Interval"/> writes
/// normally become durable within one <see cref="StratumOptions.SyncInterval"/>.
/// </para>
/// <para>
/// A full MemTable is sealed with its write-ahead log segment and flushed to a level-0 table by a background worker;
/// a second worker compacts the levels. Write admission slows down or stops when level-0 files or sealed MemTables
/// accumulate. Opening replays the manifest named by CURRENT and every live write-ahead log segment. An incomplete
/// record at the end of the newest segment, which an interrupted unsynced write can leave behind, is discarded
/// together with everything after it. Damage in an earlier segment fails the open with
/// <see cref="StratumCorruptionException"/> unless <see cref="StratumOptions.ParanoidChecks"/> is false, in which
/// case the damaged records are skipped.
/// </para>
/// <para>
/// Reads see a consistent sequence: never part of a batch. Searching the MemTables is lock-free, but taking a view,
/// resolving a snapshot or creating an iterator briefly takes the metadata lock, and writes pass the admission queue
/// and its lock. Snapshots retain a sequence for later reads. All members are thread-safe; iterator instances are
/// single-consumer.
/// </para>
/// </remarks>
public sealed partial class StratumDb : IAsyncDisposable
{
    private const string RecoveryOperation = "recovery";

    private readonly StratumOptions _options;
    private readonly IFileSystem _fileSystem;
    private readonly string _directory;
    private readonly IDisposable _lock;
    private readonly VersionSet _versions;
    private readonly BlockCache _blockCache;
    private readonly TableCache _tableCache;
    private readonly SnapshotRegistry _registry;
    private readonly PointReader _pointReader;
    private readonly LogicalBytesEstimator _estimator;
    private readonly DatabaseMetricsSource _metricsSource;
    private readonly EngineMetrics _metrics;
    private readonly EventDispatcher _events;
    private readonly TimeProvider _timeProvider = TimeProvider.System;
    private readonly WriteStallController? _stall;
    private readonly WriteQueue? _writer;
    private readonly CompactionWorker? _compaction;
    private readonly FlushWorker? _flush;
    private readonly ObsoleteFileCollector? _collector;
    private readonly WalRecoveryFinding[] _findings;
    private readonly HashSet<DbIterator> _iterators = [];
    private readonly HashSet<DbSnapshot> _snapshots = [];
    private readonly Action<DbIterator> _releaseIterator;
    private readonly Action<long> _scanObserver;
    private readonly Lock _disposeGate = new();
    private Task? _disposeTask;
    private bool _resourcesClosed;
    private int _snapshotPruneThreshold = 64;
    private int _calls;
    private int _disposed;
    private int _workersStopped;

    private StratumDb(string directory, StratumOptions options, IFileSystem fileSystem, IDisposable databaseLock,
        RecoveredDatabase recovered, bool manualCollection)
    {
        _options = options;
        _fileSystem = fileSystem;
        _directory = directory;
        _lock = databaseLock;
        _versions = recovered.Versions;
        _findings = recovered.Findings;
        _releaseIterator = ReleaseIterator;
        _scanObserver = ObserveFullScan;
        _blockCache = new BlockCache(options.BlockCacheBytes, options.BlockCacheShards);
        _tableCache = new TableCache(fileSystem, directory, options.TableCacheCapacity, _versions.CurrentVersion.Comparer,
            options.PrefixExtractor, _blockCache);
        _registry = new SnapshotRegistry(_versions.MetadataLock);
        _estimator = new LogicalBytesEstimator(_timeProvider);
        _metricsSource = new DatabaseMetricsSource(_versions, _blockCache, _tableCache, _registry, _estimator,
            new CompactionPicker(options, _versions.CurrentVersion.Comparer));
        _metrics = new EngineMetrics(options.MetricsLabel, _metricsSource);
        _pointReader = new PointReader(_tableCache, _metrics);
        _events = new EventDispatcher(options.EventListener, options.EventQueueCapacity, options.MetricsLabel,
            CurrentVersionId, _metrics, _timeProvider);
        if (!options.ReadOnly)
        {
            _collector = new ObsoleteFileCollector(fileSystem, directory, _versions, _tableCache, _events, _timeProvider, manualCollection);
            _collector.CollectNow();
        }

        _versions.Start(recovered.Active, recovered.ImmutablesNewestFirst, recovered.VisibleSequence);
        if (!options.ReadOnly)
        {
            var context = new BackgroundJobContext(fileSystem, directory, options, _versions.CurrentVersion.Comparer,
                _versions, _tableCache, _events, _metrics, OldestRetainedSequence, ReportFailure, _timeProvider);
            // The writer exists before any worker can report a failure; the coordinator is the single failure latch
            // that both observe.
            _stall = new WriteStallController(options, SampleStall, _events, _metrics, _timeProvider);
            _writer = new WriteQueue(options, fileSystem, directory, _versions, recovered.Active, recovered.ActiveFile!,
                recovered.ActiveLength, recovered.VisibleSequence,
                new WriteQueueServices(_stall, _events, _metrics, _estimator, ScheduleFlush, _timeProvider));
            _compaction = new CompactionWorker(context);
            _flush = new FlushWorker(context, _compaction);
        }

        _metricsSource.Activate(_writer);
        foreach (WalRecoveryFinding finding in _findings)
        {
            _events.Publish(EngineEventKind.BackgroundError, error: new ErrorEventData(RecoveryOperation,
                nameof(StratumErrorCode.Corruption),
                string.Create(CultureInfo.InvariantCulture,
                    $"Recovery discarded {finding.DiscardedBytes} bytes: {finding.Reason}."),
                finding.FileName, finding.Offset, finding.DiscardedBytes));
        }
    }

    /// <summary>Gets the published sequence ceiling that reads observe.</summary>
    internal ulong VisibleSequence => _versions.VisibleSequence;

    /// <summary>Gets the write queue, or null for a read-only database; tests use it to install stage hooks.</summary>
    internal WriteQueue? Writer => _writer;

    /// <summary>Gets or sets a callback that a snapshot point read invokes after resolving its snapshot and before
    /// the lookup; tests use it to race snapshot disposal and compaction deterministically.</summary>
    internal Action? SnapshotReadHook { get; set; }

    /// <summary>Stops flush and compaction workers before a final explicit collection pass in crash tests.
    /// The caller must finish all writes and await its flush or manual compaction first.</summary>
    internal async Task StopBackgroundWorkAndCollectAsync()
    {
        if (_flush is not null) { await _flush.DisposeAsync().ConfigureAwait(false); }
        if (_compaction is not null) { await _compaction.DisposeAsync().ConfigureAwait(false); }
        _collector?.CollectNow();
    }

    /// <summary>Gets the write-ahead log findings of the open that created this instance.</summary>
    internal IReadOnlyList<WalRecoveryFinding> RecoveryFindings => _findings;

    /// <summary>Gets the first background failure that stopped writes, or null.</summary>
    private Exception? Failure => _writer?.Failure ?? _versions.Failure;

    /// <summary>Opens, and if allowed creates, the database in <paramref name="path"/>.</summary>
    /// <remarks>
    /// <para>
    /// The open takes an exclusive lock on the directory, replays the manifest and every live write-ahead log segment
    /// and returns once the database is ready. A directory can be open in one instance at a time. Dispose the result
    /// with <c>await using</c> so that a clean shutdown flushes pending writes.
    /// </para>
    /// <example>
    /// <code>
    /// await using StratumDb db = await StratumDb.OpenAsync("data/mydb", new StratumOptions());
    /// await db.PutAsync("key"u8.ToArray(), "value"u8.ToArray());
    /// </code>
    /// </example>
    /// </remarks>
    /// <param name="path">The database directory.</param>
    /// <param name="options">The options; validated and fixed for the lifetime of the instance.</param>
    /// <param name="ct">Honored until the database lock is taken.</param>
    /// <returns>The open database.</returns>
    /// <exception cref="ArgumentException">The path is empty or an option is invalid.</exception>
    /// <exception cref="InvalidOperationException">The database does not exist and may not be created, or it exists
    /// and <see cref="StratumOptions.ErrorIfExists"/> is set.</exception>
    /// <exception cref="DatabaseLockedException">The directory is already open.</exception>
    /// <exception cref="StratumCorruptionException">The stored data is damaged beyond the recovery policy.</exception>
    /// <exception cref="StratumException"><see cref="StratumErrorCode.IdentityMismatch"/> when the stored comparer or
    /// prefix extractor differs from the configured one.</exception>
    public static ValueTask<StratumDb> OpenAsync(string path, StratumOptions options, CancellationToken ct = default) =>
        OpenAsync(path, options, new PhysicalFileSystem(), ct);

    /// <summary>Opens the database through <paramref name="fileSystem"/>.</summary>
    /// <param name="path">The database directory.</param>
    /// <param name="options">The options.</param>
    /// <param name="fileSystem">The file system.</param>
    /// <param name="ct">Honored until the database lock is taken.</param>
    /// <returns>The open database.</returns>
    internal static ValueTask<StratumDb> OpenAsync(
        string path, StratumOptions options, IFileSystem fileSystem, CancellationToken ct = default) =>
        OpenAsync(path, options, fileSystem, VersionSet.DefaultManifestRollBytes, ct);

    /// <summary>Opens the database through <paramref name="fileSystem"/> with a manifest roll threshold.</summary>
    /// <param name="path">The database directory.</param>
    /// <param name="options">The options.</param>
    /// <param name="fileSystem">The file system.</param>
    /// <param name="manifestRollBytes">The manifest size above which installation writes a fresh manifest.</param>
    /// <param name="ct">Honored until the database lock is taken.</param>
    /// <returns>The open database.</returns>
    internal static ValueTask<StratumDb> OpenAsync(
        string path, StratumOptions options, IFileSystem fileSystem, long manifestRollBytes,
        CancellationToken ct = default) => OpenAsync(path, options, fileSystem, manifestRollBytes, false, ct);

    /// <summary>Opens with optional explicit collection checkpoints for crash tests.</summary>
    internal static ValueTask<StratumDb> OpenAsync(
        string path, StratumOptions options, IFileSystem fileSystem, long manifestRollBytes,
        bool manualCollection, CancellationToken ct = default)
    {
        try
        {
            ArgumentException.ThrowIfNullOrEmpty(path);
            ArgumentNullException.ThrowIfNull(fileSystem);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(manifestRollBytes);
            StratumOptions.Validate(options);
            if (ct.IsCancellationRequested)
            {
                return ValueTask.FromCanceled<StratumDb>(ct);
            }

            return ValueTask.FromResult(Open(Path.GetFullPath(path), options, fileSystem, manifestRollBytes, manualCollection));
        }
        catch (Exception exception)
        {
            return ValueTask.FromException<StratumDb>(exception);
        }
    }

    /// <summary>Stores <paramref name="value"/> under <paramref name="key"/>.</summary>
    /// <remarks>
    /// The write is a one-operation batch and is safe to call from many threads. The key and value memory must stay
    /// unchanged until the returned task completes. Durability follows <see cref="WriteOptions.SyncMode"/>, or
    /// <see cref="StratumOptions.SyncMode"/> when it is null.
    /// </remarks>
    /// <param name="key">The key; 1 to 4096 bytes.</param>
    /// <param name="value">The value; at most 4194304 bytes. An empty value is distinct from a deletion.</param>
    /// <param name="options">The write options; null uses the database sync mode.</param>
    /// <param name="ct">Honored until the write is admitted.</param>
    /// <returns>A task that completes when the write is visible and meets its sync mode.</returns>
    /// <exception cref="ArgumentException">The key or value length is out of range.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The sync mode is not a defined value.</exception>
    /// <exception cref="StratumException"><see cref="StratumErrorCode.ReadOnly"/>,
    /// <see cref="StratumErrorCode.Disposed"/>, <see cref="StratumErrorCode.Io"/> or
    /// <see cref="StratumErrorCode.BackgroundFailure"/>.</exception>
    /// <exception cref="OperationCanceledException">The token was canceled before the write was admitted.</exception>
    public ValueTask PutAsync(ReadOnlyMemory<byte> key, ReadOnlyMemory<byte> value,
        WriteOptions? options = null, CancellationToken ct = default)
    {
        // Not an async method: an admitted write completes through its pooled request without a state machine box.
        // Argument and state errors are still reported through the returned task, as an async method would.
        WriteQueue writer;
        SyncMode mode;
        try
        {
            ValidateKey(key.Span, nameof(key));
            if (value.Length > WriteBatchFormat.MaxValueLength)
            {
                throw new ArgumentException(
                    $"The value length must not exceed {WriteBatchFormat.MaxValueLength} bytes.", nameof(value));
            }

            mode = ResolveMode(options);
            ValidateSingleSize(WriteQueue.GetSingleLength(EntryType.Put, key.Length, value.Length), nameof(value));
            writer = GetWriter();
        }
        catch (Exception error)
        {
            return ValueTask.FromException(error);
        }

        return writer.SubmitAsync(EntryType.Put, key, value, mode, ct);
    }

    /// <summary>Deletes <paramref name="key"/>.</summary>
    /// <remarks>Deleting an absent key succeeds. Snapshots and iterators created earlier keep seeing the old value.</remarks>
    /// <param name="key">The key; 1 to 4096 bytes.</param>
    /// <param name="options">The write options; null uses the database sync mode.</param>
    /// <param name="ct">Honored until the write is admitted.</param>
    /// <returns>A task that completes when the deletion is visible and meets its sync mode.</returns>
    /// <exception cref="ArgumentException">The key length is out of range.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The sync mode is not a defined value.</exception>
    /// <exception cref="StratumException"><see cref="StratumErrorCode.ReadOnly"/>,
    /// <see cref="StratumErrorCode.Disposed"/>, <see cref="StratumErrorCode.Io"/> or
    /// <see cref="StratumErrorCode.BackgroundFailure"/>.</exception>
    /// <exception cref="OperationCanceledException">The token was canceled before the write was admitted.</exception>
    public ValueTask DeleteAsync(ReadOnlyMemory<byte> key, WriteOptions? options = null,
        CancellationToken ct = default)
    {
        WriteQueue writer;
        SyncMode mode;
        try
        {
            ValidateKey(key.Span, nameof(key));
            mode = ResolveMode(options);
            ValidateSingleSize(WriteQueue.GetSingleLength(EntryType.Delete, key.Length, 0), nameof(key));
            writer = GetWriter();
        }
        catch (Exception error)
        {
            return ValueTask.FromException(error);
        }

        return writer.SubmitAsync(EntryType.Delete, key, default, mode, ct);
    }

    /// <summary>Applies every operation of <paramref name="batch"/> atomically.</summary>
    /// <remarks>
    /// <para>
    /// All operations receive one contiguous sequence range: a reader or snapshot sees all of them or none, and after
    /// a crash recovery restores all of them or none. Durability follows <see cref="WriteOptions.SyncMode"/>; when
    /// concurrent writes share a commit group, the strongest mode among them governs the group.
    /// </para>
    /// <example>
    /// <code>
    /// using var batch = new WriteBatch();
    /// batch.Put("a"u8, "1"u8).Delete("b"u8);
    /// await db.WriteAsync(batch, new WriteOptions { SyncMode = SyncMode.Always });
    /// </code>
    /// </example>
    /// </remarks>
    /// <param name="batch">The batch; it must not be mutated or disposed until the returned task completes. An empty
    /// batch completes immediately without consuming a sequence.</param>
    /// <param name="options">The write options; null uses the database sync mode.</param>
    /// <param name="ct">Honored until the batch is admitted.</param>
    /// <returns>A task that completes when the batch is visible and meets its sync mode.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="batch"/> is null.</exception>
    /// <exception cref="ArgumentException">The batch exceeds <see cref="StratumOptions.MaxBatchOperations"/> or
    /// <see cref="StratumOptions.MaxBatchBytes"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The sync mode is not a defined value.</exception>
    /// <exception cref="ObjectDisposedException">The batch has been disposed.</exception>
    /// <exception cref="StratumException"><see cref="StratumErrorCode.ReadOnly"/>,
    /// <see cref="StratumErrorCode.Disposed"/>, <see cref="StratumErrorCode.Io"/> or
    /// <see cref="StratumErrorCode.BackgroundFailure"/>.</exception>
    /// <exception cref="OperationCanceledException">The token was canceled before the batch was admitted.</exception>
    public ValueTask WriteAsync(WriteBatch batch, WriteOptions? options = null, CancellationToken ct = default)
    {
        WriteQueue writer;
        SyncMode mode;
        int count;
        int encodedSize;
        try
        {
            ArgumentNullException.ThrowIfNull(batch);
            batch.GetShape(out count, out encodedSize);
            if (count > _options.MaxBatchOperations)
            {
                throw new ArgumentException(
                    $"The batch holds more than {_options.MaxBatchOperations} operations.", nameof(batch));
            }

            if (encodedSize > _options.MaxBatchBytes)
            {
                throw new ArgumentException(
                    $"The batch representation exceeds {_options.MaxBatchBytes} bytes.", nameof(batch));
            }

            mode = ResolveMode(options);
            writer = GetWriter();
            if (count == 0)
            {
                // No sequence, record or sync, but the same answer a non-empty batch would get on a stopped write
                // path.
                writer.ThrowIfStopped();
                return ValueTask.CompletedTask;
            }
        }
        catch (Exception error)
        {
            return ValueTask.FromException(error);
        }

        return writer.SubmitAsync(batch, count, encodedSize, mode, ct);
    }

    /// <summary>Copies the visible value of <paramref name="key"/> into <paramref name="destination"/>.</summary>
    /// <param name="key">The key; 1 to 4096 bytes.</param>
    /// <param name="destination">Receives the value bytes only; untouched when the key is absent or deleted.</param>
    /// <param name="options">The read options: a snapshot and the cache policy; bounds and prefix are not
    /// accepted.</param>
    /// <returns>True when a value, possibly empty, was found.</returns>
    /// <exception cref="ArgumentException">The snapshot belongs to another database.</exception>
    /// <exception cref="ObjectDisposedException">The snapshot is disposed.</exception>
    public bool TryGet(ReadOnlySpan<byte> key, IBufferWriter<byte> destination, ReadOptions? options = null)
    {
        ValidateKey(key, nameof(key));
        ArgumentNullException.ThrowIfNull(destination);
        if (options is not null && (options.LowerBound.HasValue || options.UpperBound.HasValue || options.Prefix.HasValue))
        {
            throw new ArgumentException("Point lookups do not accept bounds or a prefix.", nameof(options));
        }

        EnterCall();
        try
        {
            // Pin the view first: the version it holds keeps every entry a snapshot resolved afterwards still retains,
            // even if the snapshot is disposed and compaction installs a pruned version before the lookup runs.
            ReadView view = _versions.AcquireView();
            try
            {
                ulong sequence = ulong.MaxValue;
                if (options?.Snapshot is { } snapshot)
                {
                    sequence = DbSnapshot.Resolve(snapshot, this);
                    SnapshotReadHook?.Invoke();
                }

                return _pointReader.TryGet(view, sequence, key, destination, options?.FillCache ?? true);
            }
            finally
            {
                view.Release();
            }
        }
        finally
        {
            ExitCall();
        }
    }

    /// <summary>Creates an iterator over the keys visible now, or at <see cref="ReadOptions.Snapshot"/>.</summary>
    /// <remarks>
    /// <para>
    /// The iterator pins the files it reads until it is disposed, which delays the removal of obsolete files and
    /// of old versions; dispose it promptly. Disposing the database disposes every iterator it created. An iterator
    /// is not thread-safe, but any number of iterators can run concurrently.
    /// </para>
    /// <example>
    /// <code>
    /// using StratumIterator it = db.CreateIterator();
    /// for (it.SeekToFirst(); it.IsValid; it.Next())
    /// {
    ///     Process(it.Key, it.Value);
    /// }
    /// </code>
    /// </example>
    /// </remarks>
    /// <param name="options">The read options: a snapshot, an inclusive lower bound, an exclusive upper bound, a
    /// prefix, which requires a configured <see cref="StratumOptions.PrefixExtractor"/>, and the cache policy.</param>
    /// <returns>An unpositioned iterator; dispose it when done. It retains its sequence independently of the
    /// snapshot it was created from.</returns>
    /// <exception cref="ArgumentException">A prefix without an extractor, or a snapshot of another database.</exception>
    /// <exception cref="ObjectDisposedException">The snapshot is disposed.</exception>
    /// <exception cref="StratumException"><see cref="StratumErrorCode.Disposed"/> when the database is disposed.</exception>
    public StratumIterator CreateIterator(ReadOptions? options = null)
    {
        var settings = IteratorSettings.Create(options, _options);
        EnterCall();
        try
        {
            ReadView view;
            ulong sequence;
            SnapshotRegistration retention;
            lock (_versions.MetadataLock)
            {
                // Resolution, view capture and retention are one critical section with compaction input selection.
                ulong? snapshot = options?.Snapshot is { } requested ? DbSnapshot.Resolve(requested, this) : null;
                view = _versions.AcquireView();
                sequence = snapshot ?? view.Ceiling;
                retention = _registry.Register(sequence, isExplicit: false);
            }

            var iterator = new DbIterator(view, sequence, _registry, retention, _tableCache, settings, _metrics,
                options?.Snapshot is null ? _scanObserver : null, _releaseIterator);
            lock (_iterators)
            {
                if (!_resourcesClosed)
                {
                    _iterators.Add(iterator);
                    return iterator;
                }
            }

            iterator.Dispose();
            throw CreateDisposed();
        }
        finally
        {
            ExitCall();
        }
    }

    /// <summary>Retains the sequence visible now for later reads through <see cref="ReadOptions.Snapshot"/>.</summary>
    /// <remarks>
    /// <para>
    /// While a snapshot is alive, compaction keeps every version it can see, so a long-lived snapshot increases disk
    /// usage and read amplification. Dispose it as soon as the reads are done. A snapshot can be used from any thread
    /// and only with the database that created it.
    /// </para>
    /// <example>
    /// <code>
    /// using Snapshot snapshot = db.AcquireSnapshot();
    /// var options = new ReadOptions { Snapshot = snapshot };
    /// bool found = db.TryGet("key"u8, buffer, options);
    /// </code>
    /// </example>
    /// </remarks>
    /// <returns>The snapshot; dispose it to release retention. Disposing the database invalidates it.</returns>
    /// <exception cref="StratumException"><see cref="StratumErrorCode.Disposed"/> when the database is disposed.</exception>
    public Snapshot AcquireSnapshot()
    {
        EnterCall();
        try
        {
            SnapshotRegistration registration;
            lock (_versions.MetadataLock)
            {
                registration = _registry.Register(_versions.CurrentView.Ceiling, isExplicit: true);
            }

            var snapshot = new DbSnapshot(this, _registry, registration, _timeProvider.GetUtcNow());
            lock (_snapshots)
            {
                if (!_resourcesClosed)
                {
                    PruneSnapshots();
                    _snapshots.Add(snapshot);
                    return snapshot;
                }
            }

            snapshot.Dispose();
            throw CreateDisposed();
        }
        finally
        {
            ExitCall();
        }
    }

    /// <summary>
    /// Makes every write acknowledged before the call durable and installs it in a table: the active MemTable, if it
    /// holds data, is sealed, and the call waits until every MemTable through that barrier is flushed.
    /// </summary>
    /// <param name="ct">Cancels the request or the wait; an accepted write or a started installation is not
    /// undone.</param>
    /// <returns>A task that completes after the barrier is installed.</returns>
    /// <exception cref="StratumException"><see cref="StratumErrorCode.ReadOnly"/>,
    /// <see cref="StratumErrorCode.Disposed"/>, <see cref="StratumErrorCode.Io"/> or
    /// <see cref="StratumErrorCode.BackgroundFailure"/>.</exception>
    public async ValueTask FlushAsync(CancellationToken ct = default)
    {
        ulong barrier = await GetWriter().BarrierAsync(ct).ConfigureAwait(false);
        while (true)
        {
            Task next = _versions.Changed.Next;
            if (_versions.LogNumber > barrier)
            {
                return;
            }

            if (Failure is { } failure)
            {
                throw new StratumException(StratumErrorCode.BackgroundFailure,
                    "The flush could not be installed after a background failure.", failure);
            }

            if (Volatile.Read(ref _workersStopped) != 0)
            {
                throw CreateDisposed();
            }

            await next.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Flushes every write acknowledged before the call, then compacts the user-key range <c>[start, end)</c>
    /// progressively toward the last level.
    /// </summary>
    /// <param name="start">The inclusive lower end, or null for unbounded.</param>
    /// <param name="end">The exclusive upper end, or null for unbounded.</param>
    /// <param name="ct">Stops scheduling further steps; installed steps are kept.</param>
    /// <returns>A task that completes once the range has been considered through every level.</returns>
    /// <exception cref="StratumException"><see cref="StratumErrorCode.ReadOnly"/>,
    /// <see cref="StratumErrorCode.Disposed"/> or <see cref="StratumErrorCode.BackgroundFailure"/>.</exception>
    public async ValueTask CompactRangeAsync(ReadOnlyMemory<byte>? start, ReadOnlyMemory<byte>? end,
        CancellationToken ct = default)
    {
        byte[]? lower = start?.ToArray();
        byte[]? upper = end?.ToArray();
        await FlushAsync(ct).ConfigureAwait(false);
        await _compaction!.CompactRangeAsync(lower, upper, ct).ConfigureAwait(false);
    }

    /// <summary>Captures one consistent metadata snapshot plus the sampled cumulative metrics.</summary>
    /// <returns>The statistics.</returns>
    public EngineStats GetStats()
    {
        EnterCall();
        try
        {
            var levels = new LevelStats[LsmVersion.LevelCount];
            ulong visible;
            int l0;
            long activeBytes;
            long immutableBytes;
            int immutableCount;
            int snapshots;
            ulong? oldest;
            int pinned;
            lock (_versions.MetadataLock)
            {
                ReadView view = _versions.CurrentView;
                LsmVersion version = view.Version;
                for (int level = 0; level < levels.Length; level++)
                {
                    levels[level] = new LevelStats(level, version.GetFileCount(level), version.GetLevelBytes(level));
                }

                visible = view.Ceiling;
                l0 = version.GetFileCount(0);
                activeBytes = view.ActiveMemTableBytes;
                immutableBytes = view.ImmutableMemTableBytes;
                immutableCount = view.Immutables.Length;
                snapshots = _registry.ExplicitCount;
                oldest = _registry.OldestSequence;
                pinned = _versions.LiveVersionCount;
            }

            bool estimateValid = _estimator.TryGetEstimate(out long estimate, out DateTimeOffset estimatedAt);
            Exception? failure = Failure;
            return new EngineStats(
                _timeProvider.GetUtcNow(),
                visible,
                _stall?.State ?? StallState.Normal,
                failure is not null,
                l0,
                levels,
                activeBytes,
                immutableBytes,
                immutableCount,
                _writer?.PendingRequests ?? 0,
                _writer?.PendingBytes ?? 0,
                snapshots,
                oldest,
                pinned,
                estimate,
                estimateValid,
                estimateValid ? estimatedAt : null,
                failure is null ? null : failure.GetType().Name + ": " + failure.Message,
                _events.LastListenerError,
                _metrics.Sample());
        }
        finally
        {
            ExitCall();
        }
    }

    /// <summary>Describes the current version: levels, files, compact pointers, live WAL segments and numbers.</summary>
    /// <returns>The description.</returns>
    public VersionDescription DescribeCurrentVersion()
    {
        EnterCall();
        try
        {
            return _versions.Describe();
        }
        finally
        {
            ExitCall();
        }
    }

    /// <summary>
    /// Closes the database: rejects new calls, completes accepted writes, syncs the write-ahead log, stops background
    /// work (a flush or compaction that has not reached its installation is canceled), invalidates open snapshots and
    /// iterators and releases the directory lock. Calling it again returns the same task.
    /// </summary>
    /// <returns>A task that completes when the database is closed.</returns>
    /// <exception cref="StratumException"><see cref="StratumErrorCode.Io"/> when the final write-ahead log sync
    /// failed; every resource is released regardless.</exception>
    public ValueTask DisposeAsync()
    {
        lock (_disposeGate)
        {
            _disposeTask ??= DisposeCoreAsync();
            return new ValueTask(_disposeTask);
        }
    }

    private static StratumDb Open(string directory, StratumOptions options, IFileSystem fileSystem,
        long manifestRollBytes, bool manualCollection)
    {
        IDisposable? databaseLock = null;
        RecoveredDatabase? recovered = null;
        try
        {
            databaseLock = AcquireLock(directory, options, fileSystem);
            recovered = DatabaseRecovery.Open(fileSystem, directory, options, manifestRollBytes, TimeProvider.System);
            return new StratumDb(directory, options, fileSystem, databaseLock, recovered, manualCollection);
        }
        catch
        {
            recovered?.ActiveFile?.Dispose();
            recovered?.Versions.Dispose();
            databaseLock?.Dispose();
            throw;
        }
    }

    private static IDisposable AcquireLock(string directory, StratumOptions options, IFileSystem fileSystem)
    {
        try
        {
            if (options.ReadOnly)
            {
                return fileSystem.AcquireLock(directory, readOnly: true);
            }

            if (options.CreateIfMissing)
            {
                fileSystem.CreateDirectory(directory);
            }

            return fileSystem.AcquireLock(directory);
        }
        catch (Exception exception) when (exception is DirectoryNotFoundException or FileNotFoundException)
        {
            throw new InvalidOperationException("The database does not exist.", exception);
        }
    }

    private static void ValidateKey(ReadOnlySpan<byte> key, string parameterName)
    {
        if (key.Length is < InternalKey.MinUserKeyLength or > InternalKey.MaxUserKeyLength)
        {
            throw new ArgumentException(
                $"The key length must be between {InternalKey.MinUserKeyLength} and {InternalKey.MaxUserKeyLength} bytes.",
                parameterName);
        }
    }

    private static StratumException CreateDisposed() =>
        new(StratumErrorCode.Disposed, "The database is shutting down or disposed.");

    private ulong CurrentVersionId() => _versions.CurrentVersion.Id;

    /// <summary>The compaction retention boundary; called under the metadata lock.</summary>
    private ulong OldestRetainedSequence() => _registry.OldestSequence ?? _versions.VisibleSequence;

    private void ScheduleFlush() => _flush?.Schedule();

    private void ReportFailure(Exception error)
    {
        // The coordinator is the single first-failure latch: it stops metadata installation and every worker, and
        // pulses its change signal for stalled writes and waiting barriers.
        _versions.ReportFailure(error);
        _writer?.RecordBackgroundFailure(error);
    }

    private StallInputs SampleStall()
    {
        int l0;
        int immutables;
        lock (_versions.MetadataLock)
        {
            ReadView view = _versions.CurrentView;
            l0 = view.Version.GetFileCount(0);
            immutables = view.Immutables.Length;
        }

        return new StallInputs(l0, immutables, Failure);
    }

    private void ObserveFullScan(long bytes) => _estimator.CompleteScan(bytes);

    private void ValidateSingleSize(int encodedSize, string parameterName)
    {
        if (encodedSize > _options.MaxBatchBytes)
        {
            throw new ArgumentException(
                $"The operation exceeds the batch limit of {_options.MaxBatchBytes} bytes.", parameterName);
        }
    }

    private SyncMode ResolveMode(WriteOptions? options)
    {
        SyncMode mode = options?.SyncMode ?? _options.SyncMode;
        if (!Enum.IsDefined(mode))
        {
            throw new ArgumentOutOfRangeException(nameof(options), mode, "The sync mode is not a defined value.");
        }

        return mode;
    }

    private WriteQueue GetWriter()
    {
        ThrowIfDisposed();
        return _writer ?? throw new StratumException(StratumErrorCode.ReadOnly, "The database is open read-only.");
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw CreateDisposed();
        }
    }

    /// <summary>Takes the lightweight lease of a synchronous call; disposal waits until every lease is returned
    /// before it releases the version set and caches.</summary>
    private void EnterCall()
    {
        Interlocked.Increment(ref _calls);
        if (Volatile.Read(ref _disposed) != 0)
        {
            Interlocked.Decrement(ref _calls);
            throw CreateDisposed();
        }
    }

    private void ExitCall() => Interlocked.Decrement(ref _calls);

    private void ReleaseIterator(DbIterator iterator)
    {
        lock (_iterators)
        {
            _iterators.Remove(iterator);
        }
    }

    /// <summary>Drops disposed snapshots from the shutdown set once it has doubled; called under its lock.</summary>
    private void PruneSnapshots()
    {
        if (_snapshots.Count < _snapshotPruneThreshold)
        {
            return;
        }

        _snapshots.RemoveWhere(static snapshot => snapshot.IsDisposed);
        _snapshotPruneThreshold = Math.Max(64, _snapshots.Count * 2);
    }

    private async Task DisposeCoreAsync()
    {
        Interlocked.Exchange(ref _disposed, 1);
        Exception? error = null;
        try
        {
            if (_writer is not null)
            {
                await _writer.DisposeAsync().ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            error = exception;
        }

        try
        {
            if (_flush is not null)
            {
                await _flush.DisposeAsync().ConfigureAwait(false);
            }

            if (_compaction is not null)
            {
                await _compaction.DisposeAsync().ConfigureAwait(false);
            }

            Interlocked.Exchange(ref _workersStopped, 1);
            _versions.Changed.Pulse();
            if (_collector is not null)
            {
                await _collector.DisposeAsync().ConfigureAwait(false);
            }

            await _events.DisposeAsync().ConfigureAwait(false);
            while (Volatile.Read(ref _calls) != 0)
            {
                await Task.Yield();
            }

            CloseResources();
        }
        finally
        {
            _metricsSource.Deactivate();
            _metrics.Dispose();
            _versions.Dispose();
            _tableCache.Dispose();
            _blockCache.Dispose();
            _lock.Dispose();
        }

        if (error is not null)
        {
            throw error;
        }
    }

    private void CloseResources()
    {
        DbIterator[] iterators;
        lock (_iterators)
        {
            _resourcesClosed = true;
            iterators = [.. _iterators];
            _iterators.Clear();
        }

        DbSnapshot[] snapshots;
        lock (_snapshots)
        {
            snapshots = [.. _snapshots];
            _snapshots.Clear();
        }

        foreach (DbIterator iterator in iterators)
        {
            iterator.Invalidate();
        }

        foreach (DbSnapshot snapshot in snapshots)
        {
            snapshot.Invalidate();
        }
    }
}
