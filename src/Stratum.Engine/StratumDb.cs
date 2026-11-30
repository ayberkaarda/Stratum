using System.Buffers;
using Stratum.Engine.IO;
using Stratum.Engine.MemTable;
using Stratum.Engine.Primitives;
using Stratum.Engine.Primitives.Comparers;
using Stratum.Engine.Recovery;
using Stratum.Engine.Write;

namespace Stratum;

/// <summary>An open Stratum database: a crash-safe, ordered key-value store in one directory.</summary>
/// <remarks>
/// <para>
/// Every mutation is an atomic batch with a contiguous sequence range. Writes pass a bounded admission queue and one
/// writer loop that appends each group of batches to the write-ahead log, applies the strongest requested sync mode,
/// inserts the entries into the in-memory table and only then publishes them. An acknowledged write is visible to every
/// later read. It is durable when it was written with <see cref="SyncMode.Always"/>, or once a later
/// <see cref="FlushAsync"/> or a clean <see cref="DisposeAsync"/> completes; <see cref="SyncMode.Interval"/> writes
/// normally become durable within one <see cref="StratumOptions.SyncInterval"/>.
/// </para>
/// <para>
/// Opening replays the write-ahead log. An incomplete record at the end of the newest segment, which an interrupted
/// unsynced write can leave behind, is discarded together with everything after it. Damage in an earlier segment fails
/// the open with <see cref="StratumCorruptionException"/> unless <see cref="StratumOptions.ParanoidChecks"/> is false,
/// in which case the damaged records are skipped.
/// </para>
/// <para>
/// Reads and iterators are lock-free and see a consistent sequence: never part of a batch. All members are
/// thread-safe; iterator instances are single-consumer.
/// </para>
/// </remarks>
public sealed class StratumDb : IAsyncDisposable
{
    private readonly StratumOptions _options;
    private readonly IDisposable _lock;
    private readonly SkipListMemTable _table;
    private readonly SequenceCeiling _ceiling;
    private readonly WriteQueue? _writer;
    private readonly WalRecoveryFinding[] _findings;
    private readonly HashSet<MemTableDbIterator> _iterators = [];
    private readonly Action<MemTableDbIterator> _releaseIterator;
    private readonly Lock _disposeGate = new();
    private Task? _disposeTask;
    private bool _iteratorsClosed;
    private int _disposed;

    private StratumDb(
        StratumOptions options,
        IDisposable databaseLock,
        SkipListMemTable table,
        SequenceCeiling ceiling,
        WriteQueue? writer,
        WalRecoveryFinding[] findings)
    {
        _options = options;
        _lock = databaseLock;
        _table = table;
        _ceiling = ceiling;
        _writer = writer;
        _findings = findings;
        _releaseIterator = ReleaseIterator;
    }

    /// <summary>Gets the published sequence ceiling that reads observe.</summary>
    internal ulong VisibleSequence => _ceiling.Value;

    /// <summary>Gets the write queue, or null for a read-only database; tests use it to install stage hooks.</summary>
    internal WriteQueue? Writer => _writer;

    /// <summary>Gets the write-ahead log findings of the open that created this instance.</summary>
    internal IReadOnlyList<WalRecoveryFinding> RecoveryFindings => _findings;

    /// <summary>Opens, and if allowed creates, the database in <paramref name="path"/>.</summary>
    /// <param name="path">The database directory.</param>
    /// <param name="options">The options; validated and fixed for the lifetime of the instance.</param>
    /// <param name="ct">Honored until the database lock is taken.</param>
    /// <returns>The open database.</returns>
    /// <exception cref="ArgumentException">The path is empty or an option is invalid.</exception>
    /// <exception cref="InvalidOperationException">The database does not exist and may not be created, or it exists
    /// and <see cref="StratumOptions.ErrorIfExists"/> is set.</exception>
    /// <exception cref="DatabaseLockedException">The directory is already open.</exception>
    /// <exception cref="StratumCorruptionException">The stored data is damaged beyond the recovery policy, or the
    /// directory holds files this engine version cannot interpret.</exception>
    public static ValueTask<StratumDb> OpenAsync(string path, StratumOptions options, CancellationToken ct = default) =>
        OpenAsync(path, options, new PhysicalFileSystem(), ct);

    /// <summary>Opens the database through <paramref name="fileSystem"/>.</summary>
    /// <param name="path">The database directory.</param>
    /// <param name="options">The options.</param>
    /// <param name="fileSystem">The file system.</param>
    /// <param name="ct">Honored until the database lock is taken.</param>
    /// <returns>The open database.</returns>
    internal static ValueTask<StratumDb> OpenAsync(
        string path, StratumOptions options, IFileSystem fileSystem, CancellationToken ct = default)
    {
        try
        {
            ArgumentException.ThrowIfNullOrEmpty(path);
            ArgumentNullException.ThrowIfNull(fileSystem);
            StratumOptions.Validate(options);
            if (ct.IsCancellationRequested)
            {
                return ValueTask.FromCanceled<StratumDb>(ct);
            }

            return ValueTask.FromResult(Open(Path.GetFullPath(path), options, fileSystem));
        }
        catch (Exception exception)
        {
            return ValueTask.FromException<StratumDb>(exception);
        }
    }

    /// <summary>Stores <paramref name="value"/> under <paramref name="key"/>.</summary>
    /// <param name="key">The key; 1 to 4096 bytes.</param>
    /// <param name="value">The value; at most 4194304 bytes. An empty value is distinct from a deletion.</param>
    /// <param name="options">The write options; null uses the database sync mode.</param>
    /// <param name="ct">Honored until the write is admitted.</param>
    /// <returns>A task that completes when the write is visible and meets its sync mode.</returns>
    public async ValueTask PutAsync(ReadOnlyMemory<byte> key, ReadOnlyMemory<byte> value,
        WriteOptions? options = null, CancellationToken ct = default)
    {
        ValidateKey(key.Span, nameof(key));
        if (value.Length > WriteBatchFormat.MaxValueLength)
        {
            throw new ArgumentException(
                $"The value length must not exceed {WriteBatchFormat.MaxValueLength} bytes.", nameof(value));
        }

        SyncMode mode = ResolveMode(options);
        ValidateSingleSize(WriteQueue.GetSingleLength(EntryType.Put, key.Length, value.Length), nameof(value));
        await GetWriter().SubmitAsync(EntryType.Put, key, value, mode, ct).ConfigureAwait(false);
    }

    /// <summary>Deletes <paramref name="key"/>.</summary>
    /// <param name="key">The key; 1 to 4096 bytes.</param>
    /// <param name="options">The write options; null uses the database sync mode.</param>
    /// <param name="ct">Honored until the write is admitted.</param>
    /// <returns>A task that completes when the deletion is visible and meets its sync mode.</returns>
    public async ValueTask DeleteAsync(ReadOnlyMemory<byte> key, WriteOptions? options = null,
        CancellationToken ct = default)
    {
        ValidateKey(key.Span, nameof(key));
        SyncMode mode = ResolveMode(options);
        ValidateSingleSize(WriteQueue.GetSingleLength(EntryType.Delete, key.Length, 0), nameof(key));
        await GetWriter().SubmitAsync(EntryType.Delete, key, default, mode, ct).ConfigureAwait(false);
    }

    /// <summary>Applies every operation of <paramref name="batch"/> atomically.</summary>
    /// <param name="batch">The batch; it must not be mutated or disposed until the returned task completes. An empty
    /// batch completes immediately without consuming a sequence.</param>
    /// <param name="options">The write options; null uses the database sync mode.</param>
    /// <param name="ct">Honored until the batch is admitted.</param>
    /// <returns>A task that completes when the batch is visible and meets its sync mode.</returns>
    public async ValueTask WriteAsync(WriteBatch batch, WriteOptions? options = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(batch);
        batch.GetShape(out int count, out int encodedSize);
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

        SyncMode mode = ResolveMode(options);
        WriteQueue writer = GetWriter();
        if (count == 0)
        {
            // No sequence, record or sync, but the same answer a non-empty batch would get on a stopped write path.
            writer.ThrowIfStopped();
            return;
        }

        await writer.SubmitAsync(batch, count, encodedSize, mode, ct).ConfigureAwait(false);
    }

    /// <summary>Copies the visible value of <paramref name="key"/> into <paramref name="destination"/>.</summary>
    /// <param name="key">The key; 1 to 4096 bytes.</param>
    /// <param name="destination">Receives the value bytes only; untouched when the key is absent or deleted.</param>
    /// <param name="options">The read options; bounds and prefix are not accepted.</param>
    /// <returns>True when a value, possibly empty, was found.</returns>
    public bool TryGet(ReadOnlySpan<byte> key, IBufferWriter<byte> destination, ReadOptions? options = null)
    {
        ValidateKey(key, nameof(key));
        ArgumentNullException.ThrowIfNull(destination);
        if (options is not null && (options.LowerBound.HasValue || options.UpperBound.HasValue || options.Prefix.HasValue))
        {
            throw new ArgumentException("Point lookups do not accept bounds or a prefix.", nameof(options));
        }

        ThrowIfDisposed();
        if (_table.Get(key, _ceiling.Value, out ReadOnlySpan<byte> value) != MemTableLookupResult.Found)
        {
            return false;
        }

        if (!value.IsEmpty)
        {
            value.CopyTo(destination.GetSpan(value.Length));
            destination.Advance(value.Length);
        }

        return true;
    }

    /// <summary>Creates an iterator over the keys visible now.</summary>
    /// <param name="options">The read options: an inclusive lower bound, an exclusive upper bound and a prefix, which
    /// requires a configured <see cref="StratumOptions.PrefixExtractor"/>.</param>
    /// <returns>An unpositioned iterator; dispose it when done.</returns>
    public StratumIterator CreateIterator(ReadOptions? options = null)
    {
        byte[]? lower = options?.LowerBound?.ToArray();
        byte[]? upper = options?.UpperBound?.ToArray();
        byte[]? prefix = null;
        IPrefixExtractor? extractor = null;
        if (options?.Prefix is { } requested)
        {
            extractor = _options.PrefixExtractor
                ?? throw new ArgumentException("Prefix mode requires a configured prefix extractor.", nameof(options));
            prefix = requested.ToArray();
            PrefixBounds bounds = extractor.GetBounds(prefix);
            IKeyComparer comparer = _options.Comparer;
            if (lower is null || comparer.Compare(bounds.LowerInclusive.Span, lower) > 0)
            {
                lower = bounds.LowerInclusive.ToArray();
            }

            if (bounds.UpperExclusive is { } prefixUpper && (upper is null || comparer.Compare(prefixUpper.Span, upper) < 0))
            {
                upper = prefixUpper.ToArray();
            }
        }

        ThrowIfDisposed();
        var iterator = new MemTableDbIterator(_table, _ceiling.Value, lower, upper, extractor, prefix, _releaseIterator);
        lock (_iterators)
        {
            if (!_iteratorsClosed)
            {
                _iterators.Add(iterator);
                return iterator;
            }
        }

        iterator.Dispose();
        throw CreateDisposed();
    }

    /// <summary>Makes every write acknowledged before the call durable.</summary>
    /// <param name="ct">Honored until the request is admitted.</param>
    /// <returns>A task that completes after the write-ahead log is synced.</returns>
    public async ValueTask FlushAsync(CancellationToken ct = default) =>
        await GetWriter().FlushAsync(ct).ConfigureAwait(false);

    /// <summary>
    /// Closes the database: rejects new calls, completes accepted writes, syncs the write-ahead log, invalidates open
    /// iterators and releases the directory lock. Calling it again returns the same task.
    /// </summary>
    /// <returns>A task that completes when the database is closed.</returns>
    public ValueTask DisposeAsync()
    {
        lock (_disposeGate)
        {
            _disposeTask ??= DisposeCoreAsync();
            return new ValueTask(_disposeTask);
        }
    }

    private static StratumDb Open(string directory, StratumOptions options, IFileSystem fileSystem)
    {
        IDisposable? databaseLock = null;
        IRandomAccessFile? segment = null;
        try
        {
            databaseLock = AcquireLock(directory, options, fileSystem);
            List<WalSegment> logs = ListSegments(directory, fileSystem);
            if (logs.Count == 0 && (options.ReadOnly || !options.CreateIfMissing))
            {
                throw new InvalidOperationException("The database does not exist.");
            }

            if (logs.Count > 0 && options.ErrorIfExists)
            {
                throw new InvalidOperationException("The database already exists.");
            }

            // Only a writable open allocates a file number; read-only replay works for any recognized number.
            long freshNumber = 0;
            if (!options.ReadOnly)
            {
                freshNumber = logs.Count == 0 ? 1 : logs[^1].Number < long.MaxValue ? logs[^1].Number + 1
                    : throw new InvalidOperationException("The database has exhausted its file numbers.");
            }

            uint seed = (uint)(options.ReadOnly ? logs[^1].Number : freshNumber);
            var table = new SkipListMemTable(new InternalKeyComparer(options.Comparer), seed);
            var findings = new List<WalRecoveryFinding>();
            ulong lastSequence = WalReplay.Run(
                fileSystem, directory, logs, !options.ReadOnly, options.ParanoidChecks, table, findings);
            var ceiling = new SequenceCeiling(lastSequence);
            WriteQueue? writer = null;
            if (!options.ReadOnly)
            {
                segment = fileSystem.CreateFile(Path.Combine(directory, DatabaseFileNames.Log(freshNumber)));
                fileSystem.SyncDirectory(directory);
                writer = new WriteQueue(options, table, segment, ceiling);
            }

            return new StratumDb(options, databaseLock, table, ceiling, writer, [.. findings]);
        }
        catch
        {
            segment?.Dispose();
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

    private static List<WalSegment> ListSegments(string directory, IFileSystem fileSystem)
    {
        var logs = new List<WalSegment>();
        foreach (string path in fileSystem.ListFiles(directory))
        {
            string name = Path.GetFileName(path);
            if (!DatabaseFileNames.TryParse(name, out DatabaseFileKind kind, out long number))
            {
                continue;
            }

            if (kind == DatabaseFileKind.Log)
            {
                logs.Add(new WalSegment(number, name));
            }
            else if (kind != DatabaseFileKind.Lock)
            {
                throw new StratumCorruptionException(
                    $"The database contains {name}, which this engine version cannot interpret.", name);
            }
        }

        logs.Sort(static (left, right) => left.Number.CompareTo(right.Number));
        for (int index = 1; index < logs.Count; index++)
        {
            if (logs[index].Number == logs[index - 1].Number)
            {
                throw new StratumCorruptionException(
                    $"The write-ahead log segments {logs[index - 1].FileName} and {logs[index].FileName} share one file number.",
                    logs[index].FileName);
            }
        }

        return logs;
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

    private void ReleaseIterator(MemTableDbIterator iterator)
    {
        lock (_iterators)
        {
            _iterators.Remove(iterator);
        }
    }

    private async Task DisposeCoreAsync()
    {
        Volatile.Write(ref _disposed, 1);
        try
        {
            if (_writer is not null)
            {
                await _writer.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            MemTableDbIterator[] open;
            lock (_iterators)
            {
                _iteratorsClosed = true;
                open = [.. _iterators];
                _iterators.Clear();
            }

            foreach (MemTableDbIterator iterator in open)
            {
                iterator.Invalidate();
            }

            _lock.Dispose();
        }
    }
}
