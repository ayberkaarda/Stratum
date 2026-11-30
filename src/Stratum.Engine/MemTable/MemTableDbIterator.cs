using Stratum.Engine.Primitives;

namespace Stratum.Engine.MemTable;

/// <summary>
/// The public iterator of a database whose data lives in one MemTable: the user keys visible at one sequence.
/// </summary>
/// <remarks>
/// <para>
/// Versions are collapsed per user key at the snapshot sequence and visible tombstones hide their key. Forward
/// traversal takes the first visible version of each user-key run; reverse traversal walks a run from its oldest entry
/// to its newest and keeps the newest visible version as the candidate, stopping only when it crosses into the
/// previous user key. A direction change re-seeks the cursor strictly after or before the current user key, so keys
/// are neither duplicated nor skipped.
/// </para>
/// <para>
/// The current entry is held as a node ID: the arena never reclaims a node, so key and value spans stay valid while
/// the cursor moves on. Entries above the snapshot sequence are ignored even when they are linked concurrently.
/// </para>
/// </remarks>
internal sealed class MemTableDbIterator : StratumIterator
{
    private readonly SkipListMemTable _table;
    private readonly IKeyComparer _userComparer;
    private readonly MemTableIterator _cursor;
    private readonly ulong _snapshotSequence;
    private readonly ulong _seekTrailer;
    private readonly byte[]? _lowerBound;
    private readonly byte[]? _upperBound;
    private readonly IPrefixExtractor? _prefixExtractor;
    private readonly byte[]? _prefix;
    private readonly bool _empty;
    private Action<MemTableDbIterator>? _released;
    private int _current;
    private bool _forward = true;
    private volatile bool _invalidated;
    private int _disposed;

    /// <summary>Initializes a new, unpositioned iterator.</summary>
    /// <param name="table">The table to read.</param>
    /// <param name="snapshotSequence">The sequence ceiling.</param>
    /// <param name="lowerBound">The inclusive lower bound (an owned copy), or <see langword="null"/>.</param>
    /// <param name="upperBound">The exclusive upper bound (an owned copy), or <see langword="null"/>.</param>
    /// <param name="prefixExtractor">The extractor for prefix mode; non-null exactly when
    /// <paramref name="prefix"/> is.</param>
    /// <param name="prefix">The prefix every returned key must have (an owned copy), or <see langword="null"/>.</param>
    /// <param name="released">Invoked once by the first <see cref="Dispose"/>, or <see langword="null"/>.</param>
    /// <exception cref="ArgumentNullException"><paramref name="table"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Exactly one of <paramref name="prefixExtractor"/> and
    /// <paramref name="prefix"/> is <see langword="null"/>.</exception>
    public MemTableDbIterator(
        SkipListMemTable table,
        ulong snapshotSequence,
        byte[]? lowerBound,
        byte[]? upperBound,
        IPrefixExtractor? prefixExtractor,
        byte[]? prefix,
        Action<MemTableDbIterator>? released)
    {
        ArgumentNullException.ThrowIfNull(table);
        if ((prefixExtractor is null) != (prefix is null))
        {
            throw new ArgumentException("A prefix and a prefix extractor must be given together.", nameof(prefix));
        }

        _table = table;
        _userComparer = table.Comparer.UserComparer;
        _cursor = table.CreateIterator();
        _snapshotSequence = snapshotSequence;
        _seekTrailer = InternalKey.SeekTrailer(Math.Min(snapshotSequence, InternalKey.MaxSequence));
        _lowerBound = lowerBound;
        _upperBound = upperBound;
        _prefixExtractor = prefixExtractor;
        _prefix = prefix;
        _released = released;
        _empty = lowerBound is not null && upperBound is not null && _userComparer.Compare(lowerBound, upperBound) >= 0;
    }

    /// <inheritdoc />
    public override bool IsValid => _current != VolatileLinks.Null && !_invalidated && Volatile.Read(ref _disposed) == 0;

    /// <inheritdoc />
    public override ReadOnlySpan<byte> Key => _table.GetUserKey(Current);

    /// <inheritdoc />
    public override ReadOnlySpan<byte> Value => _table.GetValue(Current);

    /// <inheritdoc />
    public override ulong Sequence => InternalKey.GetSequence(_table.GetTrailer(Current));

    /// <inheritdoc />
    public override ulong SnapshotSequence => _snapshotSequence;

    private int Current
    {
        get
        {
            ThrowIfUnusable();
            return _current != VolatileLinks.Null
                ? _current
                : throw new InvalidOperationException("The iterator is not positioned on an entry.");
        }
    }

    /// <inheritdoc />
    public override void SeekToFirst()
    {
        ThrowIfUnusable();
        if (_lowerBound is null)
        {
            _cursor.SeekToFirst();
        }
        else
        {
            _cursor.Seek(_lowerBound, _seekTrailer);
        }

        ScanForward(VolatileLinks.Null);
    }

    /// <inheritdoc />
    public override void SeekToLast()
    {
        ThrowIfUnusable();
        if (_upperBound is null)
        {
            _cursor.SeekToLast();
        }
        else
        {
            // (upper, ulong.MaxValue) orders before every real entry of the user key upper.
            _cursor.SeekForPrev(_upperBound, ulong.MaxValue);
        }

        ScanBackward();
    }

    /// <inheritdoc />
    public override void Seek(ReadOnlySpan<byte> target)
    {
        ThrowIfUnusable();
        if (_lowerBound is not null && _userComparer.Compare(target, _lowerBound) < 0)
        {
            target = _lowerBound;
        }

        _cursor.Seek(target, _seekTrailer);
        ScanForward(VolatileLinks.Null);
    }

    /// <inheritdoc />
    public override void SeekForPrev(ReadOnlySpan<byte> target)
    {
        ThrowIfUnusable();
        if (_upperBound is not null && _userComparer.Compare(target, _upperBound) >= 0)
        {
            _cursor.SeekForPrev(_upperBound, ulong.MaxValue);
        }
        else
        {
            // (target, 0) orders after every real entry of the user key target.
            _cursor.SeekForPrev(target, 0);
        }

        ScanBackward();
    }

    /// <inheritdoc />
    public override void Next()
    {
        ThrowIfUnusable();
        int current = _current;
        if (current == VolatileLinks.Null)
        {
            return;
        }

        if (!_forward)
        {
            _cursor.Seek(_table.GetUserKey(current), _seekTrailer);
        }

        ScanForward(current);
    }

    /// <inheritdoc />
    public override void Prev()
    {
        ThrowIfUnusable();
        int current = _current;
        if (current == VolatileLinks.Null)
        {
            return;
        }

        if (_forward)
        {
            _cursor.SeekForPrev(_table.GetUserKey(current), ulong.MaxValue);
        }

        ScanBackward();
    }

    /// <inheritdoc />
    public override void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _current = VolatileLinks.Null;
        Action<MemTableDbIterator>? released = _released;
        _released = null;
        released?.Invoke(this);
    }

    /// <summary>Makes every later movement and accessor throw <see cref="ObjectDisposedException"/>; called by the
    /// database on shutdown, possibly from another thread.</summary>
    internal void Invalidate() => _invalidated = true;

    // The cursor is on the first entry to consider; skipNode, when not null, names a user key already returned.
    private void ScanForward(int skipNode)
    {
        _forward = true;
        _current = VolatileLinks.Null;
        if (_empty)
        {
            return;
        }

        int skip = skipNode;
        while (_cursor.IsValid)
        {
            int node = _cursor.Node;
            ulong trailer = _table.GetTrailer(node);
            if (InternalKey.GetSequence(trailer) > _snapshotSequence)
            {
                _cursor.Next();
                continue;
            }

            ReadOnlySpan<byte> key = _table.GetUserKey(node);
            if (skip != VolatileLinks.Null && _userComparer.Compare(key, _table.GetUserKey(skip)) == 0)
            {
                _cursor.Next();
                continue;
            }

            if (_upperBound is not null && _userComparer.Compare(key, _upperBound) >= 0)
            {
                return;
            }

            if (InternalKey.GetEntryType(trailer) == EntryType.Put && MatchesPrefix(key))
            {
                _current = node;
                return;
            }

            // The newest visible version hides the key: skip its older versions.
            skip = node;
            _cursor.Next();
        }
    }

    // The cursor is on the last entry to consider, moving backward.
    private void ScanBackward()
    {
        _forward = false;
        _current = VolatileLinks.Null;
        if (_empty)
        {
            return;
        }

        int candidate = VolatileLinks.Null;
        while (_cursor.IsValid)
        {
            int node = _cursor.Node;
            ulong trailer = _table.GetTrailer(node);
            if (InternalKey.GetSequence(trailer) <= _snapshotSequence)
            {
                ReadOnlySpan<byte> key = _table.GetUserKey(node);
                if (_lowerBound is not null && _userComparer.Compare(key, _lowerBound) < 0)
                {
                    break;
                }

                if (candidate != VolatileLinks.Null && _userComparer.Compare(key, _table.GetUserKey(candidate)) < 0)
                {
                    break;
                }

                // A newer visible version of the same run replaces the candidate; a hidden one clears it.
                candidate = InternalKey.GetEntryType(trailer) == EntryType.Put && MatchesPrefix(key)
                    ? node
                    : VolatileLinks.Null;
            }

            _cursor.Prev();
        }

        _current = candidate;
    }

    private bool MatchesPrefix(ReadOnlySpan<byte> key) =>
        _prefixExtractor is null
        || (_prefixExtractor.InDomain(key) && _prefixExtractor.ExtractPrefix(key).SequenceEqual(_prefix));

    private void ThrowIfUnusable()
    {
        ObjectDisposedException.ThrowIf(_invalidated || Volatile.Read(ref _disposed) != 0, this);
    }
}
