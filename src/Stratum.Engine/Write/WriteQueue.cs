using System.Buffers;
using System.Threading.Channels;
using Stratum.Engine.Diagnostics;
using Stratum.Engine.IO;
using Stratum.Engine.MemTable;
using Stratum.Engine.Primitives;
using Stratum.Engine.Read;
using Stratum.Engine.Version;
using Stratum.Engine.Wal;

namespace Stratum.Engine.Write;

/// <summary>
/// The bounded admission queue and single writer loop of a writable database (ARCHITECTURE 3 and 4, ADR 0003).
/// </summary>
/// <remarks>
/// <para>
/// Admission takes one request permit and the request's bytes from the byte budget, copies the batch into a pooled
/// buffer and enqueues it into a bounded FIFO channel with one consumer. Cancellation is honored only until the
/// request is enqueued; afterwards the caller observes the actual outcome. Flush barriers share the channel, so a
/// barrier always follows every write admitted before it, but they consume no permits.
/// </para>
/// <para>
/// Before a write request is dequeued, the <see cref="WriteStallController"/> classifies the level-0 and immutable
/// MemTable pressure: a slowdown delays the request once, a stop blocks dequeueing until the version coordinator
/// reports progress, and a background failure fails the request. A barrier at the head of the queue is processed even
/// while writes are stopped; the interval-sync timer runs on its own task.
/// </para>
/// <para>
/// The writer loop drains immediately available requests in FIFO order into a group whose record stays within
/// <see cref="StratumOptions.GroupCommitBytes"/> (a larger request forms a group of its own), assigns one contiguous
/// sequence range, appends one WAL record, applies the strongest sync mode of the group, links every entry into the
/// active MemTable, publishes the final sequence through <see cref="VersionSet.PublishVisibleSequence"/> and only then
/// completes the callers and releases their permits.
/// </para>
/// <para>
/// Once the active MemTable reaches <see cref="StratumOptions.MemTableBytes"/>, or a barrier finds it non-empty, the
/// loop rotates before the next group: it waits for an immutable slot below
/// <see cref="StratumOptions.MaxImmutableMemTables"/>, syncs the old segment, durably creates a fresh segment,
/// installs a new active MemTable, raises <see cref="EngineEventKind.WalRolled"/> and schedules the flush.
/// </para>
/// <para>
/// Durability is tracked as a synced prefix of the active segment. <see cref="SyncMode.Always"/> syncs before
/// visibility, joining an in-flight sync first. <see cref="SyncMode.Interval"/> groups are acknowledged after
/// publication; a timer syncs the captured appended length once per period. <see cref="SyncMode.None"/> requests no
/// sync of its own. Any append, sync, apply or rotation failure fail-stops the queue: the failing group is rejected
/// with <see cref="StratumErrorCode.Io"/>, every later write or barrier with
/// <see cref="StratumErrorCode.BackgroundFailure"/>, and no partial group is ever published. A failure reported by
/// background work through <see cref="RecordBackgroundFailure"/> stops the queue the same way.
/// </para>
/// </remarks>
internal sealed class WriteQueue : IAsyncDisposable
{
    private const int HeaderLength = WriteBatchFormat.HeaderLength;

    // PeriodicTimer accepts periods up to 2^32 - 2 milliseconds.
    private static readonly TimeSpan MaxTimerPeriod = TimeSpan.FromMilliseconds(uint.MaxValue - 1L);

    private readonly StratumOptions _options;
    private readonly IFileSystem _fileSystem;
    private readonly string _directory;
    private readonly VersionSet _versions;
    private readonly WriteStallController _stall;
    private readonly WriteQueueServices _services;
    private readonly int _groupCommitBytes;
    private readonly int _capacity;
    private readonly Channel<WriteRequest> _channel;
    private readonly Channel<WriteRequest> _controls =
        Channel.CreateUnbounded<WriteRequest>(new UnboundedChannelOptions { SingleReader = true });
    private readonly SemaphoreSlim _requestPermits;
    private readonly ByteBudget _bytes;
    private readonly WriteRequestPool _requestPool;
    private readonly WakeSignal _wake = new();
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private readonly Lock _gate = new();
    private readonly List<WriteRequest> _group = [];
    private readonly List<WriteRequest> _barriers = [];
    private readonly PeriodicTimer _timer;
    private readonly Task _loop;
    private readonly Task _timerLoop;
    private MemTableSegment _active;
    private IRandomAccessFile _file;
    private LogWriter _log;
    private TaskCompletionSource? _drained;
    private Exception? _failure;
    private byte[]? _groupBuffer;
    private WriteRequest? _current;
    private WriteRequest? _joining;
    private WriteRequest? _delayed;
    private long _delayStarted;
    private TimeSpan _delayLength;
    private ulong _lastSequence;
    private long _durableLength;
    private long _intervalTarget;
    private int _activeAdmissions;
    private bool _rotationPending;
    private bool _closed;

    /// <summary>Starts the writer loop and the interval-sync timer over the active MemTable and its segment.</summary>
    /// <param name="options">The validated database options.</param>
    /// <param name="fileSystem">The file system that creates fresh segments.</param>
    /// <param name="directory">The database directory.</param>
    /// <param name="versions">The started version set: views, file numbers, visible sequence and change signal.</param>
    /// <param name="active">The active MemTable segment of the started version set.</param>
    /// <param name="file">The writable WAL segment of <paramref name="active"/>; the queue disposes it.</param>
    /// <param name="walLength">The validated length of <paramref name="file"/>; appends continue there, and
    /// everything before it is durable.</param>
    /// <param name="lastSequence">The recovered visible sequence.</param>
    /// <param name="services">Events, metrics, the logical-bytes estimator, the stall controller and the flush
    /// scheduler.</param>
    public WriteQueue(
        StratumOptions options,
        IFileSystem fileSystem,
        string directory,
        VersionSet versions,
        MemTableSegment active,
        IRandomAccessFile file,
        long walLength,
        ulong lastSequence,
        WriteQueueServices services)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(fileSystem);
        ArgumentException.ThrowIfNullOrEmpty(directory);
        ArgumentNullException.ThrowIfNull(versions);
        ArgumentNullException.ThrowIfNull(active);
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(services);
        _options = options;
        _fileSystem = fileSystem;
        _directory = directory;
        _versions = versions;
        _services = services;
        _stall = services.Stall;
        _active = active;
        _file = file;
        _log = new LogWriter(file, walLength);
        _durableLength = walLength;
        _lastSequence = lastSequence;
        _groupCommitBytes = options.GroupCommitBytes;
        _capacity = options.WriteQueueCapacity;
        _requestPermits = new SemaphoreSlim(options.WriteQueueCapacity, options.WriteQueueCapacity);
        _bytes = new ByteBudget(options.WriteQueueBytes);
        _requestPool = new WriteRequestPool(options.WriteQueueCapacity);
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

    /// <summary>Gets the number of admitted write requests that have not completed.</summary>
    public int PendingRequests => _capacity - _requestPermits.CurrentCount;

    /// <summary>Gets the admission bytes currently reserved.</summary>
    public long PendingBytes => _bytes.InUse;

    /// <summary>Gets the first failure that stopped the write path, or null.</summary>
    public Exception? Failure
    {
        get
        {
            lock (_gate)
            {
                return _failure ?? _versions.Failure;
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

    /// <summary>Records a failure of background work (flush, compaction or metadata installation) as the failure
    /// of the write path unless an earlier failure is already recorded, and wakes stalled waiters.</summary>
    /// <param name="error">The failure.</param>
    public void RecordBackgroundFailure(Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);
        FailStop(error);
    }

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

    /// <summary>
    /// Places a flush barrier on the control path, which the writer loop serves between groups and also while writes
    /// are stalled: a non-empty active MemTable is rotated, otherwise the active segment is synced. The barrier covers
    /// every write acknowledged before the call; requests still waiting in the admission queue follow it.
    /// </summary>
    /// <param name="cancellationToken">Cancels the wait; an accepted barrier still runs to completion.</param>
    /// <returns>The barrier boundary: the barrier is satisfied once the durable log number exceeds it. Every write
    /// acknowledged before the call is durable in a WAL segment when the task completes.</returns>
    public async ValueTask<ulong> BarrierAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnterAdmission();
        var request = WriteRequest.ForFlush();
        try
        {
            // The control channel is unbounded, so the write completes at once.
            _controls.Writer.TryWrite(request);
            _wake.Set();
        }
        finally
        {
            ExitAdmission();
        }

        // The writer loop keeps ownership of an accepted barrier; cancellation only abandons the wait.
        await request.Completion!.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        return request.BarrierWalNumber;
    }

    /// <summary>
    /// Places a sync boundary on the control path (the channel of flush barriers), which the writer loop serves
    /// between groups, during stalls and while a rotation is pending: it syncs the active segment through its appended
    /// length without rotating it and completes with that segment's number and length.
    /// </summary>
    /// <param name="cancellationToken">Cancels the wait; an accepted request still runs to completion.</param>
    /// <returns>The synced boundary. Every record of the active segment below its length is complete and durable, and
    /// every earlier segment was synced when it was sealed.</returns>
    /// <exception cref="StratumException"><see cref="StratumErrorCode.Disposed"/> when the queue is closed,
    /// <see cref="StratumErrorCode.Io"/> when this sync failed, or <see cref="StratumErrorCode.BackgroundFailure"/>
    /// after an earlier failure.</exception>
    public async ValueTask<WalBoundary> SyncBoundaryAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnterAdmission();
        var request = WriteRequest.ForSyncBoundary();
        try
        {
            _controls.Writer.TryWrite(request);
            _wake.Set();
        }
        finally
        {
            ExitAdmission();
        }

        await request.Completion!.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        return request.SyncBoundary;
    }

    /// <summary>
    /// Closes admission, drains accepted requests and any pending rotation, stops the timer, syncs the active segment
    /// unless the queue has failed and releases the segment. Called once.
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
            _controls.Writer.Complete();
            _wake.Set();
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
            _stall.Close();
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

    /// <summary>Admits a request and returns its outcome. When admission completes synchronously (a free permit,
    /// free bytes and room in the channel), the returned task is the pooled request itself and nothing is
    /// allocated.</summary>
    private ValueTask SubmitCoreAsync(
        WriteBatch? batch, EntryType type, ReadOnlyMemory<byte> key, ReadOnlyMemory<byte> value, int count,
        int encodedSize, SyncMode mode, CancellationToken cancellationToken)
    {
        long started = EngineMetrics.GetTimestamp();
        try
        {
            EnterAdmission();
        }
        catch (Exception error)
        {
            return ValueTask.FromException(error);
        }

        ValueTask<WriteRequest> admission =
            AdmitAsync(batch, type, key, value, count, encodedSize, mode, started, cancellationToken);
        if (admission.IsCompletedSuccessfully)
        {
            ValueTask outcome = admission.Result.Task;
            ExitAdmission();
            return outcome;
        }

        return CompleteAdmissionAsync(admission);
    }

    private async ValueTask CompleteAdmissionAsync(ValueTask<WriteRequest> admission)
    {
        WriteRequest request;
        try
        {
            request = await admission.ConfigureAwait(false);
        }
        finally
        {
            ExitAdmission();
        }

        await request.Task.ConfigureAwait(false);
    }

    private async ValueTask<WriteRequest> AdmitAsync(
        WriteBatch? batch, EntryType type, ReadOnlyMemory<byte> key, ReadOnlyMemory<byte> value, int count,
        int encodedSize, SyncMode mode, long started, CancellationToken cancellationToken)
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

            WriteRequest request = _requestPool.Rent(buffer, encodedSize, count, mode, started);
            await _channel.Writer.WriteAsync(request, cancellationToken).ConfigureAwait(false);
            _wake.Set();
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

        if ((_failure ?? _versions.Failure) is { } failure)
        {
            throw CreateBackgroundFailure(failure);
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

    /// <summary>Records <paramref name="error"/> in the single first-failure latch of the database, the version
    /// coordinator, which also stops every later metadata installation and wakes every waiter on its change signal;
    /// returns the first failure.</summary>
    private Exception FailStop(Exception error)
    {
        // Never under the gate: the coordinator belongs to an outer lock level.
        _versions.ReportFailure(error);
        Exception first = _versions.Failure ?? error;
        lock (_gate)
        {
            return _failure ??= first;
        }
    }

    /// <summary>Records a write-path failure and returns the first failure of the database.</summary>
    /// <remarks>A failed sync on the timer task faults the log and records its error before it leaves the sync gate.
    /// Passing the gate first makes an append rejected by that already faulted log report the earlier failure as the
    /// cause instead of claiming to be the first one.</remarks>
    private async ValueTask<Exception> RecordFailureAsync(Exception error)
    {
        await _syncGate.WaitAsync().ConfigureAwait(false);
        _syncGate.Release();
        return FailStop(error);
    }

    /// <summary>Gets the first failure, adopting a failure that background work recorded in the coordinator.</summary>
    private Exception? CurrentFailure()
    {
        lock (_gate)
        {
            if (_failure is not null)
            {
                return _failure;
            }
        }

        return _versions.Failure is { } coordinator ? FailStop(coordinator) : null;
    }

    private bool SequencesAvailable(long count) =>
        _lastSequence < InternalKey.MaxSequence && (ulong)count - 1 <= InternalKey.MaxSequence - (_lastSequence + 1);

    private async Task RunAsync()
    {
        ChannelReader<WriteRequest> reader = _channel.Reader;
        ChannelReader<WriteRequest> controls = _controls.Reader;
        while (true)
        {
            try
            {
                // Control work first: it runs between groups, during stalls and while a rotation waits.
                if (controls.TryRead(out WriteRequest? control))
                {
                    _current = control;
                    await ProcessBarrierAsync(control).ConfigureAwait(false);
                    continue;
                }

                if (_rotationPending)
                {
                    await RotateAsync().ConfigureAwait(false);
                    continue;
                }

                if (!reader.TryPeek(out _))
                {
                    if (reader.Completion.IsCompleted && controls.Completion.IsCompleted)
                    {
                        return;
                    }

                    // Every admission signals the wake after its enqueue, so work that arrives after the checks above
                    // ends this wait; the wait allocates nothing.
                    await _wake.WaitAsync().ConfigureAwait(false);
                    continue;
                }

                await AdmitHeadAsync(reader).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                // A failure outside the append, sync, apply and rotation steps (for example an allocation failure
                // while a group is composed) happens before anything reaches the log; it still stops the write path
                // and completes every request the loop owns so that no caller, permit or disposal waits forever.
                Exception cause = await RecordFailureAsync(error).ConfigureAwait(false);
                if (_current is { } current)
                {
                    Finish(current, CreateBackgroundFailure(cause));
                }

                foreach (WriteRequest member in _group)
                {
                    Finish(member, CreateBackgroundFailure(cause));
                }

                if (_joining is { } joining)
                {
                    Finish(joining, CreateBackgroundFailure(cause));
                }

                FailBarriers(CreateBackgroundFailure(cause));
            }
            finally
            {
                _group.Clear();
                _current = null;
                _joining = null;
            }
        }
    }

    /// <summary>Waits until <paramref name="signal"/> completes, a control request arrives or, with
    /// <paramref name="includeWrites"/>, a write request arrives; a completed channel no longer wakes the loop.</summary>
    private Task WaitForWorkAsync(Task? signal, bool includeWrites)
    {
        var waits = new List<Task>(3);
        if (signal is not null)
        {
            waits.Add(signal);
        }

        if (includeWrites && !_channel.Reader.Completion.IsCompleted)
        {
            waits.Add(_channel.Reader.WaitToReadAsync().AsTask());
        }

        if (!_controls.Reader.Completion.IsCompleted)
        {
            waits.Add(_controls.Reader.WaitToReadAsync().AsTask());
        }

        return waits.Count == 0 ? Task.CompletedTask : Task.WhenAny(waits);
    }

    /// <summary>Applies write admission to the user request at the head of the queue: a stop waits for progress, a
    /// slowdown charges its delay once per request and evaluates again afterwards, and a failure fails the request.
    /// Every wait also ends for control work, a failure or shutdown, which skips the rest of a slowdown.</summary>
    private async ValueTask AdmitHeadAsync(ChannelReader<WriteRequest> reader)
    {
        reader.TryPeek(out WriteRequest? head);
        if (CurrentFailure() is null)
        {
            StallAction action = _stall.Evaluate(out TimeSpan delay);
            Task changed = Task.CompletedTask;
            if (action is StallAction.Wait or StallAction.Delay)
            {
                // The change signal is observed only under pressure, so an unstalled write allocates no wait task.
                // It is read before evaluating again, so a pulse in between ends the wait below.
                changed = _versions.Changed.Next;
                action = _stall.Evaluate(out delay);
            }

            if (action == StallAction.Wait)
            {
                await WaitForWorkAsync(changed, includeWrites: false).ConfigureAwait(false);
                return;
            }

            if (action == StallAction.Delay && !Volatile.Read(ref _closed))
            {
                TimeProvider time = _services.TimeProvider;
                if (!ReferenceEquals(_delayed, head))
                {
                    _delayed = head;
                    _delayStarted = time.GetTimestamp();
                    _delayLength = delay;
                }

                TimeSpan remaining = _delayLength - time.GetElapsedTime(_delayStarted);
                if (remaining > TimeSpan.Zero)
                {
                    using var cancel = new CancellationTokenSource();
                    var elapsed = Task.Delay(remaining, time, cancel.Token);
                    await WaitForWorkAsync(Task.WhenAny(elapsed, changed), includeWrites: false).ConfigureAwait(false);
                    await cancel.CancelAsync().ConfigureAwait(false);
                    return;
                }
            }

            // StallAction.Fail falls through: the failure recorded by background work fails the request below.
        }

        reader.TryRead(out _current);
        _delayed = null;
        WriteRequest request = _current!;
        if (CurrentFailure() is { } failure)
        {
            Finish(request, CreateBackgroundFailure(failure));
            return;
        }

        await ProcessAsync(reader, request).ConfigureAwait(false);
    }

    private async ValueTask ProcessAsync(ChannelReader<WriteRequest> reader, WriteRequest request)
    {
        if (!SequencesAvailable(request.Count))
        {
            Finish(request, new StratumException(
                StratumErrorCode.SequenceExhausted, "The 56-bit sequence space of the database is exhausted."));
            return;
        }

        _group.Add(request);
        _current = null;
        int length = request.Length;
        long count = request.Count;
        if (length <= _groupCommitBytes)
        {
            while (reader.TryPeek(out WriteRequest? next) && !next.IsFlush
                && (long)length + next.Length - HeaderLength <= _groupCommitBytes
                && SequencesAvailable(count + next.Count)
                && _stall.Evaluate(out _) == StallAction.Proceed)
            {
                // Grow the group before dequeuing, and own the dequeued request until it is in the group, so a
                // failure in between still completes it and releases its permits. A request that must be delayed or
                // held leads a later group instead, so its admission is charged exactly once.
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
        if (_active.Table.ApproximateMemoryUsage >= _options.MemTableBytes)
        {
            _rotationPending = true;
        }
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
            _active.Table.Reserve((int)count, length);
            long start = _log.Length;
            _log.AddRecord(record.AsSpan(0, length));
            long appended = _log.Length;
            _services.Metrics?.RecordWalBytes(appended - start);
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

            _group.Clear();
            return;
        }

        // A failure recorded meanwhile, for example by the interval timer, wins: the group stays invisible and its
        // callers learn that the write path stopped. Every failure is recorded in the coordinator, whose publication
        // checks it under the metadata lock, so the decision and the publication are one atomic step.
        ulong last = first + (ulong)count - 1;
        Exception? stopped = CurrentFailure();
        if (stopped is null)
        {
            try
            {
                StageHook?.Invoke(WriteQueueStage.Publish);
                _versions.PublishVisibleSequence(last);
                _lastSequence = last;
            }
            catch (StratumException rejected) when (rejected.Code == StratumErrorCode.BackgroundFailure)
            {
                stopped = CurrentFailure() ?? rejected;
            }
        }

        foreach (WriteRequest request in _group)
        {
            Finish(request, stopped is null ? null : CreateBackgroundFailure(stopped));
        }

        // Finished requests return to their pool once their callers observe them; the loop drops its references.
        _group.Clear();
    }

    private void Apply(ReadOnlySpan<byte> record, ulong first)
    {
        SkipListMemTable table = _active.Table;
        LogicalBytesEstimator? estimator = _services.Estimator;
        var reader = new WriteBatchReader(record);
        ulong sequence = first;
        int member = 0;
        int remaining = _group[0].Count;
        long userBytes = 0;
        while (reader.TryReadNext(out EntryType type, out ReadOnlySpan<byte> key, out ReadOnlySpan<byte> value))
        {
            table.Add(sequence++, type, key, value);
            if (type == EntryType.Put)
            {
                userBytes += key.Length + value.Length;
                estimator?.ObservePut(key.Length, value.Length);
            }
            else
            {
                userBytes += key.Length;
                estimator?.ObserveDelete(key.Length);
            }

            if (--remaining == 0)
            {
                _group[member].UserBytes = userBytes;
                userBytes = 0;
                if (++member < _group.Count)
                {
                    remaining = _group[member].Count;
                }
            }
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

    private async ValueTask ProcessBarrierAsync(WriteRequest request)
    {
        if (CurrentFailure() is { } failure)
        {
            Finish(request, CreateBackgroundFailure(failure));
            return;
        }

        if (request.IsSyncBoundary)
        {
            await ProcessSyncBoundaryAsync(request).ConfigureAwait(false);
            return;
        }

        if (_rotationPending || _active.Table.EntryCount != 0)
        {
            // Rotation seals every acknowledged write; the barrier completes with the sealed number. A rotation that
            // is already pending serves the barrier too.
            _barriers.Add(request);
            _rotationPending = true;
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

        // Everything before the empty active MemTable must be installed: its predecessors have smaller numbers.
        request.BarrierWalNumber = _active.WalNumber - 1;
        Finish(request, null);
    }

    /// <summary>Syncs the active segment through its appended length; nothing appends while the loop serves the
    /// request, so the captured length is exactly the synced prefix.</summary>
    private async ValueTask ProcessSyncBoundaryAsync(WriteRequest request)
    {
        long length = _log.Length;
        try
        {
            await SyncToAsync(length).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            Exception cause = await RecordFailureAsync(error).ConfigureAwait(false);
            Finish(request, CreateFailure(cause, error));
            return;
        }

        request.SyncBoundary = new WalBoundary(_active.WalNumber, length);
        Finish(request, null);
    }

    /// <summary>Seals the active MemTable once an immutable slot below the limit is free and completes the barriers
    /// that requested the rotation; without a free slot it waits once for progress or control work and returns, so
    /// the loop serves control work and tries again.</summary>
    private async ValueTask RotateAsync()
    {
        Task changed = _versions.Changed.Next;
        if (CurrentFailure() is { } failure)
        {
            _rotationPending = false;
            FailBarriers(CreateBackgroundFailure(failure));
            return;
        }

        int immutables;
        lock (_versions.MetadataLock)
        {
            immutables = _versions.CurrentView.Immutables.Length;
        }

        if (immutables >= _options.MaxImmutableMemTables)
        {
            // The stall controller admits writes only below the limit, so a full MemTable normally finds a free slot;
            // a barrier can still find every slot taken. Writes stay queued behind the pending rotation.
            await WaitForWorkAsync(changed, includeWrites: false).ConfigureAwait(false);
            return;
        }

        _rotationPending = false;
        ulong sealedNumber = _active.WalNumber;
        try
        {
            await RotateCoreAsync().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            Exception cause = await RecordFailureAsync(error).ConfigureAwait(false);
            FailBarriers(CreateFailure(cause, error));
            return;
        }

        foreach (WriteRequest barrier in _barriers)
        {
            barrier.BarrierWalNumber = sealedNumber;
            Finish(barrier, null);
        }

        _barriers.Clear();
    }

    private async ValueTask RotateCoreAsync()
    {
        // The sealed segment is durable before any later segment can accept a record (ARCHITECTURE 3, step 7).
        await SyncToAsync(_log.Length).ConfigureAwait(false);
        ulong number = _versions.AllocateFileNumber();
        IRandomAccessFile file = _fileSystem.CreateFile(Path.Combine(_directory, DatabaseFileNames.Log((long)number)));
        MemTableSegment next;
        try
        {
            _fileSystem.SyncDirectory(_directory);
            next = new MemTableSegment(new SkipListMemTable(_active.Table.Comparer, (uint)number), number);
            _versions.InstallActiveMemTable(next);
        }
        catch
        {
            file.Dispose();
            throw;
        }

        MemTableSegment previous = _active;
        LogWriter previousLog;
        IRandomAccessFile previousFile;
        await _syncGate.WaitAsync().ConfigureAwait(false);
        try
        {
            previousLog = _log;
            previousFile = _file;
            _log = new LogWriter(file);
            _file = file;
            _active = next;
            Volatile.Write(ref _durableLength, 0);
            Volatile.Write(ref _intervalTarget, 0);
        }
        finally
        {
            _syncGate.Release();
        }

        previousLog.Dispose();
        previousFile.Dispose();
        _services.Events.Publish(EngineEventKind.WalRolled,
            walRoll: new WalRollEventData(previous.WalNumber, number));
        _services.ScheduleFlush();
    }

    private void FailBarriers(Exception error)
    {
        foreach (WriteRequest barrier in _barriers)
        {
            Finish(barrier, error);
        }

        _barriers.Clear();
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

        if (!request.IsFlush)
        {
            if (error is null)
            {
                _services.Metrics?.RecordWrite(EngineMetrics.ElapsedSeconds(request.StartTimestamp), request.Count,
                    request.UserBytes);
            }

            // A pooled request may be reused as soon as its caller observes the outcome, so everything it holds is
            // released before it is completed.
            byte[]? buffer = request.TakeBuffer();
            if (buffer is not null)
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            _bytes.Release(request.Length);
            _requestPermits.Release();
        }

        request.Complete(error);
    }
}

/// <summary>The collaborators of the writer loop beyond files and versions.</summary>
/// <param name="Stall">The write stall controller; evaluated by the writer loop only.</param>
/// <param name="Events">The event sink for <see cref="EngineEventKind.WalRolled"/>.</param>
/// <param name="Metrics">The metrics recorder, or <see langword="null"/>.</param>
/// <param name="Estimator">The logical-bytes estimator fed with every applied entry, or <see langword="null"/>.</param>
/// <param name="ScheduleFlush">Signals the flush worker that an immutable MemTable is pending.</param>
/// <param name="TimeProvider">The clock for slowdown delays.</param>
internal sealed record WriteQueueServices(
    WriteStallController Stall,
    IEngineEventSink Events,
    EngineMetrics? Metrics,
    LogicalBytesEstimator? Estimator,
    Action ScheduleFlush,
    TimeProvider TimeProvider);

/// <summary>Points of the writer loop at which <see cref="WriteQueue.StageHook"/> runs.</summary>
internal enum WriteQueueStage
{
    /// <summary>After a request joining a group was dequeued, before it is added to the group.</summary>
    JoinGroup,

    /// <summary>Before the record of a group is composed.</summary>
    ComposeGroup,

    /// <summary>After the append and the sync of a group, before its entries are applied.</summary>
    Apply,

    /// <summary>After the writer found no failure for an applied group, before the coordinator publishes it.</summary>
    Publish,
}
