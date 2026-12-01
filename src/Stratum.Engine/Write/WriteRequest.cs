using System.Threading.Tasks.Sources;

namespace Stratum.Engine.Write;

/// <summary>One admitted unit of work for the writer loop: an owned batch copy, a flush barrier or a sync
/// boundary.</summary>
/// <remarks>
/// <para>
/// A write request is pooled and is its own completion source: the caller awaits a <see cref="ValueTask"/> over the
/// request, and observing the outcome returns the request to its pool, so an acknowledged write allocates neither a
/// request nor a task. A request is therefore reused only after its caller has observed the outcome, and the writer
/// loop releases the buffer and permits of a request before it completes it. Control requests (flush barriers and
/// sync boundaries) are not pooled and complete through <see cref="Completion"/>, which supports cancelable waits.
/// </para>
/// <para>
/// Continuations of either kind never run on the writer loop.
/// </para>
/// </remarks>
internal sealed class WriteRequest : IValueTaskSource
{
    private readonly WriteRequestPool? _pool;
    private ManualResetValueTaskSourceCore<bool> _core;
    private ManualResetEventSlim? _blocking;
    private int _finished;

    private WriteRequest(WriteRequestPool pool)
    {
        _pool = pool;
        _core.RunContinuationsAsynchronously = true;
    }

    private WriteRequest(bool isSyncBoundary)
    {
        IsSyncBoundary = isSyncBoundary;
        IsFlush = true;
        Mode = SyncMode.Always;
        Completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>Gets the pooled buffer holding the representation, header included; null for a flush barrier or
    /// after <see cref="TakeBuffer"/>.</summary>
    public byte[]? Buffer { get; private set; }

    /// <summary>Gets the representation length, which is also the number of admission bytes the request holds.</summary>
    public int Length { get; private set; }

    /// <summary>Gets the number of operations.</summary>
    public int Count { get; private set; }

    /// <summary>Gets the durability requirement of the request.</summary>
    public SyncMode Mode { get; private set; }

    /// <summary>Gets a value indicating whether this request is a control request (a flush barrier or a sync
    /// boundary) rather than a write: it holds no buffer and no admission permits.</summary>
    public bool IsFlush { get; }

    /// <summary>Gets a value indicating whether this control request is a sync boundary, which syncs the active
    /// segment without rotating it.</summary>
    public bool IsSyncBoundary { get; }

    /// <summary>Gets or sets the boundary a completed sync-boundary request captured.</summary>
    public WalBoundary SyncBoundary { get; set; }

    /// <summary>Gets the timestamp of the invocation that created the request, for the write latency.</summary>
    public long StartTimestamp { get; private set; }

    /// <summary>Gets or sets the key and value bytes of the request, counted by the writer loop when it applies
    /// the request.</summary>
    public long UserBytes { get; set; }

    /// <summary>Gets or sets the barrier boundary of a flush barrier: every MemTable whose WAL number is at most
    /// this value must be installed as a table before the barrier is satisfied.</summary>
    public ulong BarrierWalNumber { get; set; }

    /// <summary>Gets the completion observed by the caller of a control request; null for a write request.</summary>
    public TaskCompletionSource? Completion { get; }

    /// <summary>Gets the outcome of a write request as a task that completes once, on a thread other than the
    /// writer loop. It must be awaited exactly once; awaiting it returns the request to its pool.</summary>
    public ValueTask Task => new(this, _core.Version);

    /// <summary>Gets the token of the current use of a pooled request.</summary>
    internal short Version => _core.Version;

    /// <summary>Creates a flush barrier.</summary>
    /// <returns>The request.</returns>
    public static WriteRequest ForFlush() => new(isSyncBoundary: false);

    /// <summary>Creates a sync boundary request.</summary>
    /// <returns>The request.</returns>
    public static WriteRequest ForSyncBoundary() => new(isSyncBoundary: true);

    /// <summary>Creates an empty pooled write request owned by <paramref name="pool"/>.</summary>
    /// <param name="pool">The pool the request returns to.</param>
    /// <returns>The request.</returns>
    internal static WriteRequest CreatePooled(WriteRequestPool pool) => new(pool);

    /// <summary>Prepares a pooled write request that owns <paramref name="buffer"/>.</summary>
    /// <param name="buffer">A pooled buffer holding the representation.</param>
    /// <param name="length">The representation length.</param>
    /// <param name="count">The number of operations; positive.</param>
    /// <param name="mode">The durability requirement.</param>
    /// <param name="startTimestamp">The invocation timestamp.</param>
    internal void Initialize(byte[] buffer, int length, int count, SyncMode mode, long startTimestamp)
    {
        Buffer = buffer;
        Length = length;
        Count = count;
        Mode = mode;
        StartTimestamp = startTimestamp;
        UserBytes = 0;
        Volatile.Write(ref _finished, 0);
    }

    /// <summary>Marks the request as finished.</summary>
    /// <returns>True for the first call only, so a request is completed and releases its permits once.</returns>
    public bool TryMarkFinished() => Interlocked.Exchange(ref _finished, 1) == 0;

    /// <summary>Takes ownership of the buffer away from the request.</summary>
    /// <returns>The buffer, or null when it was already taken or the request is a barrier.</returns>
    public byte[]? TakeBuffer()
    {
        byte[]? buffer = Buffer;
        Buffer = null;
        return buffer;
    }

    /// <summary>Completes the request; the caller's continuation is queued, never run inline.</summary>
    /// <param name="error">The failure, or null for success.</param>
    public void Complete(Exception? error)
    {
        if (Completion is { } completion)
        {
            if (error is null)
            {
                completion.TrySetResult();
            }
            else
            {
                completion.TrySetException(error);
            }

            return;
        }

        if (error is null)
        {
            _core.SetResult(true);
        }
        else
        {
            _core.SetException(error);
        }
    }

    /// <inheritdoc/>
    public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

    /// <inheritdoc/>
    public void OnCompleted(
        Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
        _core.OnCompleted(continuation, state, token, flags);

    /// <inheritdoc/>
    public void GetResult(short token)
    {
        if (_core.GetStatus(token) == ValueTaskSourceStatus.Pending)
        {
            // Blocking on an incomplete outcome is outside the ValueTask contract but still answered correctly.
            WaitBlocking(token);
        }

        try
        {
            _core.GetResult(token);
        }
        finally
        {
            _core.Reset();
            _pool?.Return(this);
        }
    }

    private void WaitBlocking(short token)
    {
        ManualResetEventSlim blocking = _blocking ??= new ManualResetEventSlim();
        blocking.Reset();
        _core.OnCompleted(static state => ((ManualResetEventSlim)state!).Set(), blocking, token,
            ValueTaskSourceOnCompletedFlags.None);
        blocking.Wait();
    }
}

/// <summary>A bounded pool of write requests; the queue capacity bounds the requests in use.</summary>
internal sealed class WriteRequestPool
{
    private readonly Lock _gate = new();
    private readonly WriteRequest[] _items;
    private int _count;

    /// <summary>Initializes a pool that retains up to <paramref name="capacity"/> idle requests.</summary>
    /// <param name="capacity">The number of idle requests retained; positive.</param>
    public WriteRequestPool(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _items = new WriteRequest[capacity];
    }

    /// <summary>Takes an idle request or creates one, and prepares it.</summary>
    /// <param name="buffer">A pooled buffer holding the representation.</param>
    /// <param name="length">The representation length.</param>
    /// <param name="count">The number of operations; positive.</param>
    /// <param name="mode">The durability requirement.</param>
    /// <param name="startTimestamp">The invocation timestamp.</param>
    /// <returns>The prepared request.</returns>
    public WriteRequest Rent(byte[] buffer, int length, int count, SyncMode mode, long startTimestamp)
    {
        WriteRequest? request = null;
        lock (_gate)
        {
            if (_count > 0)
            {
                request = _items[--_count];
                _items[_count] = null!;
            }
        }

        request ??= WriteRequest.CreatePooled(this);
        request.Initialize(buffer, length, count, mode, startTimestamp);
        return request;
    }

    /// <summary>Returns a request whose outcome was observed; it is dropped when the pool is full.</summary>
    /// <param name="request">The request.</param>
    public void Return(WriteRequest request)
    {
        lock (_gate)
        {
            if (_count < _items.Length)
            {
                _items[_count++] = request;
            }
        }
    }
}
