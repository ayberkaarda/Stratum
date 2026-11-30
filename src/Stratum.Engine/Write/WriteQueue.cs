using System.Buffers;
using System.Threading.Channels;
using Stratum.Engine.IO;
using Stratum.Engine.MemTable;
using Stratum.Engine.Primitives;
using Stratum.Engine.Wal;

namespace Stratum.Engine.Write;

/// <summary>
/// The bounded admission queue and single writer loop of a writable database (ARCHITECTURE 3, ADR 0003).
/// </summary>
/// <remarks>
/// <para>
/// Admission takes one request permit and the request's bytes from the byte budget, copies the batch into a pooled
/// buffer and enqueues it into a bounded channel with one consumer. Cancellation is honored only until the request is
/// enqueued; afterwards the caller observes the actual outcome.
/// </para>
/// <para>
/// The writer loop drains immediately available requests in FIFO order into a group whose record stays within
/// <see cref="StratumOptions.GroupCommitBytes"/> (a larger request forms a group of its own), assigns one contiguous
/// sequence range, appends one WAL record, applies the strongest sync mode of the group, links every entry into the
/// MemTable, publishes the final sequence and only then completes the callers and releases their permits.
/// </para>
/// <para>
/// Durability is tracked as a synced prefix of the segment. <see cref="SyncMode.Always"/> syncs before visibility,
/// joining an in-flight sync first. <see cref="SyncMode.Interval"/> groups are acknowledged after publication; a timer
/// syncs the captured appended length once per period. <see cref="SyncMode.None"/> requests no sync of its own. Any
/// append, sync or apply failure fail-stops the queue: the failing group is rejected with
/// <see cref="StratumErrorCode.Io"/>, every later write or flush with <see cref="StratumErrorCode.BackgroundFailure"/>,
/// and no partial group is ever published.
/// </para>
/// </remarks>
internal sealed class WriteQueue : IAsyncDisposable
{
    private const int HeaderLength = WriteBatchFormat.HeaderLength;

    // PeriodicTimer accepts periods up to 2^32 - 2 milliseconds.
    private static readonly TimeSpan MaxTimerPeriod = TimeSpan.FromMilliseconds(uint.MaxValue - 1L);

    private readonly SkipListMemTable _table;
    private readonly IRandomAccessFile _file;
    private readonly LogWriter _log;
    private readonly SequenceCeiling _ceiling;
    private readonly int _groupCommitBytes;
    private readonly Channel<WriteRequest> _channel;
    private readonly SemaphoreSlim _requestPermits;
    private readonly ByteBudget _bytes;
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private readonly Lock _gate = new();
    private readonly List<WriteRequest> _group = [];
    private readonly PeriodicTimer _timer;
    private readonly Task _loop;
    private readonly Task _timerLoop;
    private TaskCompletionSource? _drained;
    private Exception? _failure;
    private byte[]? _groupBuffer;
    private WriteRequest? _joining;
    private ulong _lastSequence;
    private long _durableLength;
    private long _intervalTarget;
    private int _activeAdmissions;
    private bool _closed;

    /// <summary>Starts the writer loop and the interval-sync timer over a fresh, durably named WAL segment.</summary>
    /// <param name="options">The validated database options.</param>
    /// <param name="table">The MemTable that receives every group.</param>
    /// <param name="file">The empty WAL segment; the queue disposes it on close.</param>
    /// <param name="ceiling">The visible sequence; its current value is the last recovered sequence.</param>
    public WriteQueue(StratumOptions options, SkipListMemTable table, IRandomAccessFile file, SequenceCeiling ceiling)
    {
        _table = table;
        _file = file;
        _log = new LogWriter(file);
        _ceiling = ceiling;
        _lastSequence = ceiling.Value;
        _groupCommitBytes = options.GroupCommitBytes;
        _requestPermits = new SemaphoreSlim(options.WriteQueueCapacity, options.WriteQueueCapacity);
        _bytes = new ByteBudget(options.WriteQueueBytes);
        _channel = Channel.CreateBounded<WriteRequest>(new BoundedChannelOptions(options.WriteQueueCapacity)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait,
        });
        _timer = new PeriodicTimer(options.SyncInterval < MaxTimerPeriod ? options.SyncInterval : MaxTimerPeriod);
        _loop = Task.Run(RunAsync);
        _timerLoop = Task.Run(RunTimerAsync);
    }

    /// <summary>Gets or sets a callback invoked by the writer loop at fixed points of a group; tests use it to stall
    /// or fail a group deterministically. It must be set before the first write.</summary>
    internal Action<WriteQueueStage>? StageHook { get; set; }

    /// <summary>Gets the admission bytes currently held by queued and in-flight requests.</summary>
    internal long AdmittedBytes => _bytes.InUse;

    /// <summary>Gets the number of free request permits.</summary>
    internal int FreeRequestPermits => _requestPermits.CurrentCount;

    /// <summary>Gets the first failure that stopped the write path, or null.</summary>
    public Exception? Failure
    {
        get
        {
            lock (_gate)
            {
                return _failure;
            }
        }
    }

    /// <summary>Throws the error a write would receive now because the queue is closed or has failed.</summary>
    /// <exception cref="StratumException"><see cref="StratumErrorCode.Disposed"/> or
    /// <see cref="StratumErrorCode.BackgroundFailure"/>.</exception>
    public void ThrowIfStopped()
    {
        lock (_gate)
        {
            ThrowIfStoppedCore();
        }
    }

    /// <summary>Gets the encoded representation length of a one-operation batch.</summary>
    /// <param name="type">The operation type.</param>
    /// <param name="keyLength">The key length.</param>
    /// <param name="valueLength">The value length; ignored for a deletion.</param>
    /// <returns>The header plus the entry length.</returns>
    public static int GetSingleLength(EntryType type, int keyLength, int valueLength) =>
        HeaderLength + WriteBatchFormat.GetEntryLength(type, keyLength, valueLength);

    /// <summary>Admits a one-operation batch and waits for its outcome.</summary>
    /// <param name="type">The operation type.</param>
    /// <param name="key">The validated key.</param>
    /// <param name="value">The validated value; empty for a deletion.</param>
    /// <param name="mode">The durability requirement.</param>
    /// <param name="cancellationToken">Honored until admission completes.</param>
    /// <returns>A task that completes when the write is visible and meets <paramref name="mode"/>.</returns>
    public ValueTask SubmitAsync(
        EntryType type, ReadOnlyMemory<byte> key, ReadOnlyMemory<byte> value, SyncMode mode,
        CancellationToken cancellationToken) =>
        SubmitCoreAsync(null, type, key, value, 1, GetSingleLength(type, key.Length, value.Length), mode,
            cancellationToken);

    /// <summary>Admits a non-empty batch and waits for its outcome.</summary>
    /// <param name="batch">The batch; it must not change until the returned task completes.</param>
    /// <param name="count">The operation count read with <paramref name="encodedSize"/> by
    /// <see cref="WriteBatch.GetShape"/>.</param>
    /// <param name="encodedSize">The representation length.</param>
    /// <param name="mode">The durability requirement.</param>
    /// <param name="cancellationToken">Honored until admission completes.</param>
    /// <returns>A task that completes when the batch is visible and meets <paramref name="mode"/>.</returns>
    public ValueTask SubmitAsync(
        WriteBatch batch, int count, int encodedSize, SyncMode mode, CancellationToken cancellationToken) =>
        SubmitCoreAsync(batch, EntryType.Put, default, default, count, encodedSize, mode, cancellationToken);

    /// <summary>Waits until every write acknowledged before the call is durable.</summary>
    /// <param name="cancellationToken">Honored until the barrier is enqueued.</param>
    /// <returns>A task that completes after the WAL sync.</returns>
    public async ValueTask FlushAsync(CancellationToken cancellationToken)
    {
        EnterAdmission();
        var request = WriteRequest.ForFlush();
        try
        {
            await _channel.Writer.WriteAsync(request, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ExitAdmission();
        }

        await request.Completion.Task.ConfigureAwait(false);
    }

    /// <summary>
    /// Closes admission, drains accepted requests, stops the timer, syncs the segment unless the queue has failed
    /// and releases the segment. Called once.
    /// </summary>
    /// <returns>A task that completes when the queue is closed.</returns>
    /// <exception cref="StratumException">The final sync failed (<see cref="StratumErrorCode.Io"/>); every resource
    /// is released regardless.</exception>
    public async ValueTask DisposeAsync()
    {
        var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            _closed = true;
            _drained = drained;
            if (_activeAdmissions == 0)
            {
                drained.TrySetResult();
            }
        }

        Exception? error = null;
        try
        {
            await drained.Task.ConfigureAwait(false);
            _channel.Writer.Complete();
            await _loop.ConfigureAwait(false);
            _timer.Dispose();
            await _timerLoop.ConfigureAwait(false);
            if (Failure is null)
            {
                try
                {
                    await SyncToAsync(_log.Length).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    error = exception;
                }
            }

            _syncGate.Dispose();
            _requestPermits.Dispose();
        }
        finally
        {
            _timer.Dispose();
            _log.Dispose();
            _file.Dispose();
            if (_groupBuffer is not null)
            {
                ArrayPool<byte>.Shared.Return(_groupBuffer);
                _groupBuffer = null;
            }
        }

        if (error is not null)
        {
            throw new StratumException(
                StratumErrorCode.Io, "The write-ahead log could not be synced while closing the database.", error);
        }
    }

    private static void Encode(Span<byte> buffer, EntryType type, ReadOnlySpan<byte> key, ReadOnlySpan<byte> value)
    {
        WriteBatchFormat.WriteHeader(buffer, 0, 1);
        buffer[HeaderLength] = (byte)type;
        int offset = HeaderLength + 1 + Varint.WriteSlice(buffer[(HeaderLength + 1)..], key);
        if (type == EntryType.Put)
        {
            Varint.WriteSlice(buffer[offset..], value);
        }
    }

    private static StratumException CreateIoFailure(Exception error) => new(
        StratumErrorCode.Io, "The write-ahead log failed; the database accepts no further writes.", error);

    private static StratumException CreateFailure(Exception first, Exception error) =>
        ReferenceEquals(first, error) ? CreateIoFailure(error) : CreateBackgroundFailure(first);

    private static StratumException CreateBackgroundFailure(Exception error) => new(
        StratumErrorCode.BackgroundFailure, "The database stopped accepting writes after an earlier failure.", error);

    private async ValueTask SubmitCoreAsync(
        WriteBatch? batch, EntryType type, ReadOnlyMemory<byte> key, ReadOnlyMemory<byte> value, int count,
        int encodedSize, SyncMode mode, CancellationToken cancellationToken)
    {
        EnterAdmission();
        WriteRequest request;
        try
        {
            request = await AdmitAsync(batch, type, key, value, count, encodedSize, mode, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            ExitAdmission();
        }

        await request.Completion.Task.ConfigureAwait(false);
    }

    private async ValueTask<WriteRequest> AdmitAsync(
        WriteBatch? batch, EntryType type, ReadOnlyMemory<byte> key, ReadOnlyMemory<byte> value, int count,
        int encodedSize, SyncMode mode, CancellationToken cancellationToken)
    {
        await _requestPermits.WaitAsync(cancellationToken).ConfigureAwait(false);
        bool bytesHeld = false;
        byte[]? buffer = null;
        try
        {
            await _bytes.AcquireAsync(encodedSize, cancellationToken).ConfigureAwait(false);
            bytesHeld = true;
            buffer = ArrayPool<byte>.Shared.Rent(encodedSize);
            if (batch is null)
            {
                Encode(buffer, type, key.Span, value.Span);
            }
            else if (!batch.TryCopyTo(buffer, out int written, out int copied) || written != encodedSize || copied != count)
            {
                throw new InvalidOperationException("The batch was modified while it was being written.");
            }

            var request = WriteRequest.ForBatch(buffer, encodedSize, count, mode);
            await _channel.Writer.WriteAsync(request, cancellationToken).ConfigureAwait(false);
            return request;
        }
        catch
        {
            if (buffer is not null)
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            if (bytesHeld)
            {
                _bytes.Release(encodedSize);
            }

            _requestPermits.Release();
            throw;
        }
    }

    private void EnterAdmission()
    {
        lock (_gate)
        {
            ThrowIfStoppedCore();
            _activeAdmissions++;
        }
    }

    private void ThrowIfStoppedCore()
    {
        if (_closed)
        {
            throw new StratumException(StratumErrorCode.Disposed, "The database is shutting down or disposed.");
        }

        if (_failure is not null)
        {
            throw CreateBackgroundFailure(_failure);
        }
    }

    private void ExitAdmission()
    {
        TaskCompletionSource? drained = null;
        lock (_gate)
        {
            if (--_activeAdmissions == 0 && _closed)
            {
                drained = _drained;
            }
        }

        drained?.TrySetResult();
    }

    private void FailStop(Exception error)
    {
        lock (_gate)
        {
            _failure ??= error;
        }
    }

    /// <summary>Records a write-path failure and returns the first failure of the queue.</summary>
    /// <remarks>A failed sync on the timer task faults the log and records its error before it leaves the sync gate.
    /// Passing the gate first makes an append rejected by that already faulted log report the earlier failure as the
    /// cause instead of claiming to be the first one.</remarks>
    private async ValueTask<Exception> RecordFailureAsync(Exception error)
    {
        await _syncGate.WaitAsync().ConfigureAwait(false);
        _syncGate.Release();
        lock (_gate)
        {
            return _failure ??= error;
        }
    }

    private bool SequencesAvailable(long count) =>
        _lastSequence < InternalKey.MaxSequence && (ulong)count - 1 <= InternalKey.MaxSequence - (_lastSequence + 1);

    private async Task RunAsync()
    {
        ChannelReader<WriteRequest> reader = _channel.Reader;
        while (await reader.WaitToReadAsync().ConfigureAwait(false))
        {
            while (reader.TryRead(out WriteRequest? request))
            {
                try
                {
                    await ProcessAsync(reader, request).ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    // A failure outside the append, sync and apply steps (for example an allocation failure while a
                    // group is composed) happens before anything reaches the log; it still stops the write path and
                    // completes every request the loop owns so that no caller, permit or disposal waits forever.
                    Exception cause = await RecordFailureAsync(error).ConfigureAwait(false);
                    Finish(request, CreateBackgroundFailure(cause));
                    foreach (WriteRequest member in _group)
                    {
                        Finish(member, CreateBackgroundFailure(cause));
                    }

                    if (_joining is { } joining)
                    {
                        Finish(joining, CreateBackgroundFailure(cause));
                    }
                }
                finally
                {
                    _group.Clear();
                    _joining = null;
                }
            }
        }
    }

    private async ValueTask ProcessAsync(ChannelReader<WriteRequest> reader, WriteRequest request)
    {
        if (request.IsFlush)
        {
            await FlushCoreAsync(request).ConfigureAwait(false);
            return;
        }

        if (Failure is { } failure)
        {
            Finish(request, CreateBackgroundFailure(failure));
            return;
        }

        if (!SequencesAvailable(request.Count))
        {
            Finish(request, new StratumException(
                StratumErrorCode.SequenceExhausted, "The 56-bit sequence space of the database is exhausted."));
            return;
        }

        _group.Add(request);
        int length = request.Length;
        long count = request.Count;
        if (length <= _groupCommitBytes)
        {
            while (reader.TryPeek(out WriteRequest? next) && !next.IsFlush
                && (long)length + next.Length - HeaderLength <= _groupCommitBytes
                && SequencesAvailable(count + next.Count))
            {
                // Grow the group before dequeuing, and own the dequeued request until it is in the group, so a
                // failure in between still completes it and releases its permits.
                _group.EnsureCapacity(_group.Count + 1);
                if (!reader.TryRead(out WriteRequest? joined))
                {
                    break;
                }

                _joining = joined;
                StageHook?.Invoke(WriteQueueStage.JoinGroup);
                _group.Add(joined);
                _joining = null;
                length += joined.Length - HeaderLength;
                count += joined.Count;
            }
        }

        await CommitAsync(length, count).ConfigureAwait(false);
    }

    private async ValueTask CommitAsync(int length, long count)
    {
        StageHook?.Invoke(WriteQueueStage.ComposeGroup);
        ulong first = _lastSequence + 1;
        byte[] record = _group.Count == 1 ? _group[0].Buffer! : BuildGroupRecord(length);
        WriteBatchFormat.WriteHeader(record, first, (uint)count);
        SyncMode mode = SyncMode.None;
        foreach (WriteRequest request in _group)
        {
            if (request.Mode > mode)
            {
                mode = request.Mode;
            }
        }

        try
        {
            _table.Reserve((int)count, length);
            _log.AddRecord(record.AsSpan(0, length));
            long appended = _log.Length;
            if (mode == SyncMode.Always)
            {
                await SyncToAsync(appended).ConfigureAwait(false);
            }
            else if (mode == SyncMode.Interval)
            {
                Volatile.Write(ref _intervalTarget, appended);
            }

            StageHook?.Invoke(WriteQueueStage.Apply);
            Apply(record.AsSpan(0, length), first);
        }
        catch (Exception error)
        {
            Exception cause = await RecordFailureAsync(error).ConfigureAwait(false);
            foreach (WriteRequest request in _group)
            {
                Finish(request, CreateFailure(cause, error));
            }

            return;
        }

        // A failure recorded meanwhile, for example by the interval timer, wins: the group stays invisible and its
        // callers learn that the write path stopped.
        Exception? stopped;
        lock (_gate)
        {
            stopped = _failure;
            if (stopped is null)
            {
                _lastSequence = first + (ulong)count - 1;
                _ceiling.Publish(_lastSequence);
            }
        }

        foreach (WriteRequest request in _group)
        {
            Finish(request, stopped is null ? null : CreateBackgroundFailure(stopped));
        }
    }

    private void Apply(ReadOnlySpan<byte> record, ulong first)
    {
        var reader = new WriteBatchReader(record);
        ulong sequence = first;
        while (reader.TryReadNext(out EntryType type, out ReadOnlySpan<byte> key, out ReadOnlySpan<byte> value))
        {
            _table.Add(sequence++, type, key, value);
        }
    }

    private byte[] BuildGroupRecord(int length)
    {
        if (_groupBuffer is null || _groupBuffer.Length < length)
        {
            byte[] replacement = ArrayPool<byte>.Shared.Rent(length);
            if (_groupBuffer is not null)
            {
                ArrayPool<byte>.Shared.Return(_groupBuffer);
            }

            _groupBuffer = replacement;
        }

        int offset = HeaderLength;
        foreach (WriteRequest request in _group)
        {
            int entries = request.Length - HeaderLength;
            request.Buffer.AsSpan(HeaderLength, entries).CopyTo(_groupBuffer.AsSpan(offset));
            offset += entries;
        }

        return _groupBuffer;
    }

    private async ValueTask FlushCoreAsync(WriteRequest request)
    {
        if (Failure is { } failure)
        {
            Finish(request, CreateBackgroundFailure(failure));
            return;
        }

        try
        {
            await SyncToAsync(_log.Length).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            Exception cause = await RecordFailureAsync(error).ConfigureAwait(false);
            Finish(request, CreateFailure(cause, error));
            return;
        }

        Finish(request, null);
    }

    private async ValueTask SyncToAsync(long target)
    {
        if (Volatile.Read(ref _durableLength) >= target)
        {
            return;
        }

        // Joining an in-flight sync first means a completion for an older captured length never satisfies a newer
        // requirement on its own.
        await _syncGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _durableLength) < target)
            {
                long captured = _log.Length;
                try
                {
                    _log.Sync();
                }
                catch (Exception error)
                {
                    // Recorded before the gate is released; see RecordFailureAsync.
                    FailStop(error);
                    throw;
                }

                Volatile.Write(ref _durableLength, captured);
            }
        }
        finally
        {
            _syncGate.Release();
        }
    }

    private async Task RunTimerAsync()
    {
        while (await _timer.WaitForNextTickAsync().ConfigureAwait(false))
        {
            long target = Volatile.Read(ref _intervalTarget);
            if (target <= Volatile.Read(ref _durableLength) || Failure is not null)
            {
                continue;
            }

            try
            {
                await SyncToAsync(target).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // SyncToAsync recorded the failure; the timer stops with the write path.
                return;
            }
        }
    }

    private void Finish(WriteRequest request, Exception? error)
    {
        if (!request.TryMarkFinished())
        {
            return;
        }

        if (error is null)
        {
            request.Completion.TrySetResult();
        }
        else
        {
            request.Completion.TrySetException(error);
        }

        if (!request.IsFlush)
        {
            byte[]? buffer = request.TakeBuffer();
            if (buffer is not null)
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            _bytes.Release(request.Length);
            _requestPermits.Release();
        }
    }
}

/// <summary>Points of the writer loop at which <see cref="WriteQueue.StageHook"/> runs.</summary>
internal enum WriteQueueStage
{
    /// <summary>After a request joining a group was dequeued, before it is added to the group.</summary>
    JoinGroup,

    /// <summary>Before the record of a group is composed.</summary>
    ComposeGroup,

    /// <summary>After the append and the sync of a group, before its entries are applied.</summary>
    Apply,
}
