using Stratum.Engine.Version;

namespace Stratum.Engine.Read;

/// <summary>
/// An immutable, reference-counted read view: the active MemTable, the immutable MemTables newest first, a pinned
/// version and the published sequence ceiling (ARCHITECTURE.md 2 and 6).
/// </summary>
/// <remarks>
/// <para>
/// A new view holds one reference owned by its creator and one reference on its <see cref="Version"/>, which it
/// releases when its own count reaches zero. <see cref="TryAcquire"/> never resurrects a released view. MemTables
/// need no explicit release: their arenas stay reachable while any view or iterator references them.
/// </para>
/// <para>
/// The ceiling is the only mutable state. The version coordinator raises it with <see cref="PublishCeiling"/> under
/// its metadata mutex, only on the current view, and a replacement view starts from the latest ceiling, so the
/// ceilings a reader can observe never decrease. Readers load <see cref="Ceiling"/> after pinning the view.
/// </para>
/// </remarks>
internal sealed class ReadView
{
    private readonly MemTableSegment[] _immutables;
    private ulong _ceiling;
    private int _references = 1;

    /// <summary>Initializes a new view and acquires a reference on <paramref name="version"/>.</summary>
    /// <param name="active">The active MemTable.</param>
    /// <param name="immutables">The immutable MemTables newest first: WAL numbers strictly descending and below
    /// the active one. Copied.</param>
    /// <param name="version">The version; must not have been released.</param>
    /// <param name="ceiling">The initial sequence ceiling.</param>
    /// <exception cref="ArgumentNullException">An argument or element is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">The WAL numbers are not strictly descending.</exception>
    /// <exception cref="ObjectDisposedException"><paramref name="version"/> has been released.</exception>
    public ReadView(MemTableSegment active, IReadOnlyList<MemTableSegment> immutables, LsmVersion version, ulong ceiling)
    {
        ArgumentNullException.ThrowIfNull(active);
        ArgumentNullException.ThrowIfNull(immutables);
        ArgumentNullException.ThrowIfNull(version);
        _immutables = new MemTableSegment[immutables.Count];
        ulong previous = active.WalNumber;
        for (int index = 0; index < _immutables.Length; index++)
        {
            MemTableSegment segment = immutables[index] ?? throw new ArgumentNullException(nameof(immutables));
            if (segment.WalNumber >= previous)
            {
                throw new ArgumentException(
                    "Immutable MemTables must be newest first, below the active WAL number.", nameof(immutables));
            }

            previous = segment.WalNumber;
            _immutables[index] = segment;
        }

        version.Acquire();
        Active = active;
        Version = version;
        _ceiling = ceiling;
    }

    /// <summary>Gets the active MemTable.</summary>
    public MemTableSegment Active { get; }

    /// <summary>Gets the immutable MemTables, newest first.</summary>
    public ReadOnlySpan<MemTableSegment> Immutables => _immutables;

    /// <summary>Gets the pinned version.</summary>
    public LsmVersion Version { get; }

    /// <summary>Gets the published sequence ceiling (acquire load).</summary>
    public ulong Ceiling => Volatile.Read(ref _ceiling);

    /// <summary>Gets the approximate memory of the active MemTable.</summary>
    public long ActiveMemTableBytes => Active.Table.ApproximateMemoryUsage;

    /// <summary>Gets the approximate memory of the immutable MemTables.</summary>
    public long ImmutableMemTableBytes
    {
        get
        {
            long bytes = 0;
            foreach (MemTableSegment segment in _immutables)
            {
                bytes += segment.Table.ApproximateMemoryUsage;
            }

            return bytes;
        }
    }

    /// <summary>Gets the current reference count.</summary>
    public int ReferenceCount => Volatile.Read(ref _references);

    /// <summary>Raises the ceiling with a release store. Only the version coordinator calls this, under its
    /// metadata mutex, on the current view.</summary>
    /// <param name="sequence">The last sequence of the group just applied.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="sequence"/> is below the current
    /// ceiling.</exception>
    public void PublishCeiling(ulong sequence)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(sequence, Volatile.Read(ref _ceiling));
        Volatile.Write(ref _ceiling, sequence);
    }

    /// <summary>Adds a reference while the count is nonzero.</summary>
    /// <returns><see langword="false"/> once the view has been released.</returns>
    public bool TryAcquire()
    {
        int current = Volatile.Read(ref _references);
        while (current > 0)
        {
            int observed = Interlocked.CompareExchange(ref _references, current + 1, current);
            if (observed == current)
            {
                return true;
            }

            current = observed;
        }

        return false;
    }

    /// <summary>Releases one reference; the last release releases the version reference.</summary>
    /// <exception cref="InvalidOperationException">More references were released than acquired.</exception>
    public void Release()
    {
        int remaining = Interlocked.Decrement(ref _references);
        if (remaining < 0)
        {
            Interlocked.Increment(ref _references);
            throw new InvalidOperationException("The read view was released more often than acquired.");
        }

        if (remaining == 0)
        {
            Version.Release();
        }
    }
}
