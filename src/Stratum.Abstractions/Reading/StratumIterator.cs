namespace Stratum;

/// <summary>
/// An ordered, bidirectional cursor over the user keys visible at one fixed sequence number.
/// </summary>
/// <remarks>
/// <para>
/// Instances are created only by the engine. An iterator captures one read view and one sequence for its whole lifetime;
/// later writes are never observed. For every user key it exposes at most the newest version at or below
/// <see cref="SnapshotSequence"/>, and it hides keys whose newest visible version is a deletion.
/// </para>
/// <para>
/// Bounds are <c>[LowerBound, UpperBound)</c> under the database comparer and apply to every movement. In prefix mode
/// only keys whose extracted prefix equals the requested prefix are returned. <see cref="Next"/> and <see cref="Prev"/>
/// on an invalid iterator leave it invalid; any seek can make it valid again.
/// </para>
/// <para>
/// The spans returned by <see cref="Key"/> and <see cref="Value"/>, and <see cref="Sequence"/>, describe the current
/// entry until the next movement or disposal. Instances are single-consumer and not thread-safe. Movement after
/// disposal, or after the owning database has been disposed, throws <see cref="ObjectDisposedException"/>.
/// </para>
/// </remarks>
public abstract class StratumIterator : IDisposable
{
    /// <summary>Initializes a new instance. Only the engine derives from this type.</summary>
    private protected StratumIterator()
    {
    }

    /// <summary>Gets a value indicating whether the iterator is positioned on an entry.</summary>
    public abstract bool IsValid { get; }

    /// <summary>Gets the user key of the current entry.</summary>
    /// <exception cref="InvalidOperationException">The iterator is not positioned on an entry.</exception>
    /// <exception cref="ObjectDisposedException">The iterator or its database has been disposed.</exception>
    public abstract ReadOnlySpan<byte> Key { get; }

    /// <summary>Gets the value of the current entry; it may be empty.</summary>
    /// <exception cref="InvalidOperationException">The iterator is not positioned on an entry.</exception>
    /// <exception cref="ObjectDisposedException">The iterator or its database has been disposed.</exception>
    public abstract ReadOnlySpan<byte> Value { get; }

    /// <summary>Gets the sequence number that wrote the current entry.</summary>
    /// <exception cref="InvalidOperationException">The iterator is not positioned on an entry.</exception>
    /// <exception cref="ObjectDisposedException">The iterator or its database has been disposed.</exception>
    public abstract ulong Sequence { get; }

    /// <summary>Gets the sequence number at which this iterator observes the database.</summary>
    public abstract ulong SnapshotSequence { get; }

    /// <summary>Positions the iterator on the first visible key within the bounds.</summary>
    /// <exception cref="ObjectDisposedException">The iterator or its database has been disposed.</exception>
    public abstract void SeekToFirst();

    /// <summary>Positions the iterator on the last visible key within the bounds.</summary>
    /// <exception cref="ObjectDisposedException">The iterator or its database has been disposed.</exception>
    public abstract void SeekToLast();

    /// <summary>Positions the iterator on the first visible key at or after <paramref name="target"/> within the
    /// bounds.</summary>
    /// <param name="target">The user key to seek to.</param>
    /// <exception cref="ObjectDisposedException">The iterator or its database has been disposed.</exception>
    public abstract void Seek(ReadOnlySpan<byte> target);

    /// <summary>Positions the iterator on the last visible key at or before <paramref name="target"/> within the
    /// bounds.</summary>
    /// <param name="target">The user key to seek to.</param>
    /// <exception cref="ObjectDisposedException">The iterator or its database has been disposed.</exception>
    public abstract void SeekForPrev(ReadOnlySpan<byte> target);

    /// <summary>Moves to the next visible key, or becomes invalid past the last one.</summary>
    /// <exception cref="ObjectDisposedException">The iterator or its database has been disposed.</exception>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Naming",
        "CA1716:Identifiers should not match keywords",
        Justification = "The public API fixes this name (ARCHITECTURE.md 14.1).")]
    public abstract void Next();

    /// <summary>Moves to the previous visible key, or becomes invalid before the first one.</summary>
    /// <exception cref="ObjectDisposedException">The iterator or its database has been disposed.</exception>
    public abstract void Prev();

    /// <summary>Releases the read view held by this iterator. Calling it more than once has no effect.</summary>
    public abstract void Dispose();
}
