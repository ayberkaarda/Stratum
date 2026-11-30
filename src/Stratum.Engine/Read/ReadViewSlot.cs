namespace Stratum.Engine.Read;

/// <summary>
/// The published current <see cref="ReadView"/> of a database, with the lock-free acquire/recheck protocol of
/// ARCHITECTURE.md 2.
/// </summary>
/// <remarks>
/// <para>
/// The slot owns one reference on its current view. <see cref="Acquire"/> loads the pointer with an acquire read,
/// adds a reference with a compare-and-swap loop that never resurrects a released view, and rechecks the pointer; on
/// change it releases and retries. It takes no lock and allocates nothing.
/// </para>
/// <para>
/// <see cref="Publish"/> and <see cref="Dispose"/> must be serialized by the caller (the version coordinator holds its
/// metadata mutex). <see cref="Current"/> without a reference is meaningful only under that same serialization.
/// </para>
/// </remarks>
internal sealed class ReadViewSlot : IDisposable
{
    private ReadView _current;
    private int _disposed;

    /// <summary>Initializes a new slot and takes over the creator's reference on <paramref name="initial"/>.</summary>
    /// <param name="initial">The first view.</param>
    /// <exception cref="ArgumentNullException"><paramref name="initial"/> is <see langword="null"/>.</exception>
    public ReadViewSlot(ReadView initial)
    {
        ArgumentNullException.ThrowIfNull(initial);
        _current = initial;
    }

    /// <summary>Gets the current view without adding a reference.</summary>
    public ReadView Current => Volatile.Read(ref _current);

    /// <summary>Pins the current view; the caller releases it exactly once.</summary>
    /// <returns>A view with one reference owned by the caller.</returns>
    /// <exception cref="ObjectDisposedException">The slot has been disposed.</exception>
    public ReadView Acquire()
    {
        while (true)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            ReadView view = Volatile.Read(ref _current);
            if (view.TryAcquire())
            {
                if (ReferenceEquals(Volatile.Read(ref _current), view))
                {
                    return view;
                }

                view.Release();
            }
        }
    }

    /// <summary>Replaces the current view with a release store, takes over the creator's reference on
    /// <paramref name="next"/> and releases the slot's reference on the previous view.</summary>
    /// <param name="next">The new view; its creator's reference is transferred to the slot.</param>
    /// <exception cref="ArgumentNullException"><paramref name="next"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="next"/> is already current.</exception>
    /// <exception cref="ObjectDisposedException">The slot has been disposed.</exception>
    public void Publish(ReadView next)
    {
        ArgumentNullException.ThrowIfNull(next);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ReadView previous = _current;
        if (ReferenceEquals(previous, next))
        {
            throw new ArgumentException("The view is already current.", nameof(next));
        }

        Volatile.Write(ref _current, next);
        previous.Release();
    }

    /// <summary>Releases the slot's reference on the current view; idempotent. Later acquisitions throw.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            Volatile.Read(ref _current).Release();
        }
    }
}
