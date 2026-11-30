namespace Stratum.Engine.Write;

/// <summary>
/// A first-in, first-out byte semaphore bounding the copied bytes of queued and in-flight writes (ADR 0003).
/// </summary>
/// <remarks>
/// A request no larger than the capacity is granted while the bytes in use plus its own stay within the capacity. A
/// larger request is granted exclusively once every earlier grant has been released, so the maximum batch size is
/// always admissible and never starves. Waiters are served strictly in arrival order; a canceled waiter leaves the
/// queue and lets the next one proceed.
/// </remarks>
internal sealed class ByteBudget
{
    private readonly object _gate = new();
    private readonly LinkedList<Waiter> _waiters = new();
    private long _inUse;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="capacity">The number of bytes that requests not larger than it may hold at once.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="capacity"/> is not positive.</exception>
    public ByteBudget(long capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        Capacity = capacity;
    }

    /// <summary>Gets the capacity.</summary>
    public long Capacity { get; }

    /// <summary>Gets the number of bytes currently granted.</summary>
    public long InUse
    {
        get
        {
            lock (_gate)
            {
                return _inUse;
            }
        }
    }

    /// <summary>Gets the number of queued waiters.</summary>
    public int WaiterCount
    {
        get
        {
            lock (_gate)
            {
                return _waiters.Count;
            }
        }
    }

    /// <summary>Waits until <paramref name="bytes"/> are granted.</summary>
    /// <param name="bytes">The number of bytes; positive.</param>
    /// <param name="cancellationToken">Cancels the wait while the request is still queued.</param>
    /// <returns>A task that completes once the bytes are granted.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="bytes"/> is not positive.</exception>
    /// <exception cref="OperationCanceledException">The wait was canceled before the grant.</exception>
    public ValueTask AcquireAsync(long bytes, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytes);
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled(cancellationToken);
        }

        Waiter waiter;
        lock (_gate)
        {
            if (_waiters.Count == 0 && CanGrant(bytes))
            {
                _inUse += bytes;
                return ValueTask.CompletedTask;
            }

            waiter = new Waiter(this, bytes, cancellationToken);
            waiter.Node = _waiters.AddLast(waiter);
        }

        return waiter.WaitAsync();
    }

    /// <summary>Returns bytes granted earlier and wakes the waiters that now fit, in order.</summary>
    /// <param name="bytes">The number of bytes to return.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="bytes"/> is not positive or exceeds the bytes
    /// in use.</exception>
    public void Release(long bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytes);
        List<Waiter>? granted;
        lock (_gate)
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThan(bytes, _inUse);
            _inUse -= bytes;
            granted = GrantWaiters();
        }

        Complete(granted);
    }

    private static void Complete(List<Waiter>? granted)
    {
        if (granted is not null)
        {
            foreach (Waiter waiter in granted)
            {
                waiter.Grant();
            }
        }
    }

    private bool CanGrant(long bytes) => bytes <= Capacity ? _inUse + bytes <= Capacity : _inUse == 0;

    private List<Waiter>? GrantWaiters()
    {
        List<Waiter>? granted = null;
        while (_waiters.First is { } first && CanGrant(first.Value.Bytes))
        {
            _waiters.RemoveFirst();
            first.Value.Node = null;
            _inUse += first.Value.Bytes;
            (granted ??= []).Add(first.Value);
        }

        return granted;
    }

    private void Cancel(Waiter waiter)
    {
        List<Waiter>? granted;
        lock (_gate)
        {
            if (waiter.Node is null)
            {
                return;
            }

            _waiters.Remove(waiter.Node);
            waiter.Node = null;
            granted = GrantWaiters();
        }

        waiter.Cancel();
        Complete(granted);
    }

    private sealed class Waiter(ByteBudget owner, long bytes, CancellationToken cancellationToken)
    {
        private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public long Bytes { get; } = bytes;

        // Guarded by the owner's gate: non-null while the waiter is queued.
        public LinkedListNode<Waiter>? Node { get; set; }

        public async ValueTask WaitAsync()
        {
            using CancellationTokenRegistration registration = cancellationToken.UnsafeRegister(
                static state => ((Waiter)state!).CancelFromToken(), this);
            await _completion.Task.ConfigureAwait(false);
        }

        public void Grant() => _completion.TrySetResult();

        public void Cancel() => _completion.TrySetCanceled(cancellationToken);

        private void CancelFromToken() => owner.Cancel(this);
    }
}
