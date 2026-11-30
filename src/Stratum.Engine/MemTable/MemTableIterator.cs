using Stratum.Engine.Primitives;

namespace Stratum.Engine.MemTable;

/// <summary>
/// Internal-key cursor over every entry of a <see cref="SkipListMemTable"/>, newest version first within a user key;
/// no sequence filtering.
/// </summary>
/// <remarks>
/// The order is <see cref="SkipListMemTable.Comparer"/> order. The cursor sees entries linked before or during its
/// use, so callers that need a consistent view filter by sequence. <see cref="Prev"/> searches again from the head
/// for the strict predecessor because the list stores no back links. Instances are single-consumer.
/// </remarks>
internal sealed class MemTableIterator
{
    private readonly SkipListMemTable _table;
    private int _node;

    /// <summary>Initializes a new, unpositioned cursor.</summary>
    /// <param name="table">The table to traverse.</param>
    internal MemTableIterator(SkipListMemTable table)
    {
        _table = table;
    }

    /// <summary>Gets a value indicating whether the cursor is positioned on an entry.</summary>
    public bool IsValid => _node != VolatileLinks.Null;

    /// <summary>Gets the user key of the current entry.</summary>
    /// <exception cref="InvalidOperationException">The cursor is not positioned on an entry.</exception>
    public ReadOnlySpan<byte> UserKey => _table.GetUserKey(Current);

    /// <summary>Gets the trailer <c>(sequence &lt;&lt; 8) | type</c> of the current entry.</summary>
    /// <exception cref="InvalidOperationException">The cursor is not positioned on an entry.</exception>
    public ulong Trailer => _table.GetTrailer(Current);

    /// <summary>Gets the value of the current entry; empty for a deletion.</summary>
    /// <exception cref="InvalidOperationException">The cursor is not positioned on an entry.</exception>
    public ReadOnlySpan<byte> Value => _table.GetValue(Current);

    /// <summary>Gets the node ID of the current entry, or <see cref="VolatileLinks.Null"/>.</summary>
    internal int Node => _node;

    private int Current =>
        _node != VolatileLinks.Null
            ? _node
            : throw new InvalidOperationException("The cursor is not positioned on an entry.");

    /// <summary>Positions the cursor on the first entry.</summary>
    public void SeekToFirst() => _node = _table.GetNext(VolatileLinks.Null, 0);

    /// <summary>Positions the cursor on the last entry.</summary>
    public void SeekToLast() => _node = _table.FindLast();

    /// <summary>Positions the cursor on the first entry at or after an internal key.</summary>
    /// <param name="userKey">The user key of the target.</param>
    /// <param name="trailer">The trailer of the target.</param>
    public void Seek(ReadOnlySpan<byte> userKey, ulong trailer) =>
        _node = _table.FindGreaterOrEqual(userKey, trailer, null);

    /// <summary>Positions the cursor on the last entry at or before an internal key.</summary>
    /// <param name="userKey">The user key of the target.</param>
    /// <param name="trailer">The trailer of the target.</param>
    public void SeekForPrev(ReadOnlySpan<byte> userKey, ulong trailer) =>
        _node = _table.FindLess(userKey, trailer, orEqual: true);

    /// <summary>Moves to the next entry; an invalid cursor stays invalid.</summary>
    public void Next()
    {
        if (_node != VolatileLinks.Null)
        {
            _node = _table.GetNext(_node, 0);
        }
    }

    /// <summary>Moves to the strict predecessor by searching from the head; an invalid cursor stays invalid.</summary>
    public void Prev()
    {
        if (_node != VolatileLinks.Null)
        {
            _node = _table.FindLess(_table.GetUserKey(_node), _table.GetTrailer(_node), orEqual: false);
        }
    }
}
