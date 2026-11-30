namespace Stratum.Engine.Read;

/// <summary>
/// A cursor over internal entries in <see cref="Primitives.Comparers.InternalKeyComparer"/> order, without sequence
/// filtering or version collapsing: the common shape of MemTable, table, level and merging cursors.
/// </summary>
/// <remarks>
/// Single consumer, not thread-safe. <see cref="UserKey"/>, <see cref="Trailer"/> and <see cref="Value"/> throw
/// <see cref="InvalidOperationException"/> while the cursor is invalid; their spans stay valid until the next
/// movement or disposal. <see cref="Next"/> and <see cref="Prev"/> on an invalid cursor keep it invalid. Every member
/// except <see cref="IDisposable.Dispose"/> throws <see cref="ObjectDisposedException"/> after disposal; disposal is
/// idempotent and releases every pin the cursor holds. Storage errors surface as typed exceptions from movements.
/// </remarks>
internal interface IInternalIterator : IDisposable
{
    /// <summary>Gets a value indicating whether the cursor is positioned on an entry.</summary>
    bool IsValid { get; }

    /// <summary>Gets the user key of the current entry.</summary>
    ReadOnlySpan<byte> UserKey { get; }

    /// <summary>Gets the trailer, <c>(sequence &lt;&lt; 8) | type</c>, of the current entry.</summary>
    ulong Trailer { get; }

    /// <summary>Gets the value of the current entry; empty for a deletion.</summary>
    ReadOnlySpan<byte> Value { get; }

    /// <summary>Positions on the first entry.</summary>
    void SeekToFirst();

    /// <summary>Positions on the last entry.</summary>
    void SeekToLast();

    /// <summary>Positions on the first entry at or after the internal key <c>(userKey, trailer)</c>.</summary>
    /// <param name="userKey">The user key.</param>
    /// <param name="trailer">The trailer.</param>
    void Seek(ReadOnlySpan<byte> userKey, ulong trailer);

    /// <summary>Positions on the last entry at or before the internal key <c>(userKey, trailer)</c>.</summary>
    /// <param name="userKey">The user key.</param>
    /// <param name="trailer">The trailer.</param>
    void SeekForPrev(ReadOnlySpan<byte> userKey, ulong trailer);

    /// <summary>Moves to the next entry.</summary>
    void Next();

    /// <summary>Moves to the previous entry.</summary>
    void Prev();
}
