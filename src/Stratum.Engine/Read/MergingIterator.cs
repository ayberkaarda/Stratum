using Stratum.Engine.Primitives;
using Stratum.Engine.Primitives.Comparers;

namespace Stratum.Engine.Read;

/// <summary>
/// Merges child <see cref="IInternalIterator"/>s into one internal-key ordered cursor in both directions with a
/// binary heap (ARCHITECTURE.md 6).
/// </summary>
/// <remarks>
/// <para>
/// Internal keys are unique across the children of a database (each sequence number belongs to one entry and a
/// flush retires its MemTable in the same publication that adds its table). Equal internal keys in different
/// children are still ordered deterministically by child index, lowest first, in both directions; after a direction
/// change, entries equal to the current key in other children are skipped.
/// </para>
/// <para>
/// A direction change repositions every other child strictly after (forward) or before (reverse) the current
/// internal key and rebuilds the heap, so no entry is duplicated or omitted. Movements allocate nothing once the key
/// buffer has grown to the longest user key. The cursor owns its children and disposes them; single consumer.
/// </para>
/// </remarks>
internal sealed class MergingIterator : IInternalIterator
{
    private readonly InternalKeyComparer _comparer;
    private readonly IInternalIterator[] _children;
    private readonly int[] _heap;
    private byte[] _keyBuffer = new byte[64];
    private int _count;
    private bool _forward = true;
    private bool _disposed;

    /// <summary>Initializes a new, unpositioned cursor and takes ownership of the children.</summary>
    /// <param name="comparer">The internal key comparer.</param>
    /// <param name="children">The child cursors; copied. Disposed with this cursor.</param>
    /// <exception cref="ArgumentNullException">An argument or child is <see langword="null"/>.</exception>
    public MergingIterator(InternalKeyComparer comparer, IReadOnlyList<IInternalIterator> children)
    {
        ArgumentNullException.ThrowIfNull(comparer);
        ArgumentNullException.ThrowIfNull(children);
        _comparer = comparer;
        _children = new IInternalIterator[children.Count];
        for (int index = 0; index < _children.Length; index++)
        {
            _children[index] = children[index] ?? throw new ArgumentNullException(nameof(children));
        }

        _heap = new int[_children.Length];
    }

    /// <summary>Gets the number of child cursors.</summary>
    public int ChildCount => _children.Length;

    /// <inheritdoc/>
    public bool IsValid
    {
        get
        {
            ThrowIfDisposed();
            return _count > 0;
        }
    }

    /// <inheritdoc/>
    public ReadOnlySpan<byte> UserKey => Top.UserKey;

    /// <inheritdoc/>
    public ulong Trailer => Top.Trailer;

    /// <inheritdoc/>
    public ReadOnlySpan<byte> Value => Top.Value;

    /// <summary>Gets the index of the child that supplies the current entry.</summary>
    /// <exception cref="InvalidOperationException">The cursor is invalid.</exception>
    public int CurrentChild
    {
        get
        {
            ThrowIfDisposed();
            return _count > 0 ? _heap[0] : throw new InvalidOperationException("The iterator is not positioned.");
        }
    }

    private IInternalIterator Top
    {
        get
        {
            ThrowIfDisposed();
            return _count > 0 ? _children[_heap[0]] : throw new InvalidOperationException("The iterator is not positioned.");
        }
    }

    /// <inheritdoc/>
    public void SeekToFirst()
    {
        ThrowIfDisposed();
        foreach (IInternalIterator child in _children)
        {
            child.SeekToFirst();
        }

        Rebuild(forward: true);
    }

    /// <inheritdoc/>
    public void SeekToLast()
    {
        ThrowIfDisposed();
        foreach (IInternalIterator child in _children)
        {
            child.SeekToLast();
        }

        Rebuild(forward: false);
    }

    /// <inheritdoc/>
    public void Seek(ReadOnlySpan<byte> userKey, ulong trailer)
    {
        ThrowIfDisposed();
        foreach (IInternalIterator child in _children)
        {
            child.Seek(userKey, trailer);
        }

        Rebuild(forward: true);
    }

    /// <inheritdoc/>
    public void SeekForPrev(ReadOnlySpan<byte> userKey, ulong trailer)
    {
        ThrowIfDisposed();
        foreach (IInternalIterator child in _children)
        {
            child.SeekForPrev(userKey, trailer);
        }

        Rebuild(forward: false);
    }

    /// <inheritdoc/>
    public void Next()
    {
        ThrowIfDisposed();
        if (_count == 0)
        {
            return;
        }

        int current = _heap[0];
        if (!_forward)
        {
            ulong trailer = CaptureCurrentKey(out int length);
            ReadOnlySpan<byte> key = _keyBuffer.AsSpan(0, length);
            for (int index = 0; index < _children.Length; index++)
            {
                if (index == current)
                {
                    continue;
                }

                IInternalIterator child = _children[index];
                child.Seek(key, trailer);
                if (child.IsValid && _comparer.Compare(child.UserKey, child.Trailer, key, trailer) == 0)
                {
                    child.Next();
                }
            }

            _children[current].Next();
            Rebuild(forward: true);
            return;
        }

        _children[current].Next();
        RestoreTop();
    }

    /// <inheritdoc/>
    public void Prev()
    {
        ThrowIfDisposed();
        if (_count == 0)
        {
            return;
        }

        int current = _heap[0];
        if (_forward)
        {
            ulong trailer = CaptureCurrentKey(out int length);
            ReadOnlySpan<byte> key = _keyBuffer.AsSpan(0, length);
            for (int index = 0; index < _children.Length; index++)
            {
                if (index == current)
                {
                    continue;
                }

                IInternalIterator child = _children[index];
                child.SeekForPrev(key, trailer);
                if (child.IsValid && _comparer.Compare(child.UserKey, child.Trailer, key, trailer) == 0)
                {
                    child.Prev();
                }
            }

            _children[current].Prev();
            Rebuild(forward: false);
            return;
        }

        _children[current].Prev();
        RestoreTop();
    }

    /// <summary>Disposes every child; idempotent.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _count = 0;
        List<Exception>? failures = null;
        foreach (IInternalIterator child in _children)
        {
            try
            {
                child.Dispose();
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                (failures ??= []).Add(error);
            }
        }

        if (failures is not null)
        {
            throw new AggregateException("Disposing a child iterator failed.", failures);
        }
    }

    private ulong CaptureCurrentKey(out int length)
    {
        IInternalIterator top = _children[_heap[0]];
        ReadOnlySpan<byte> userKey = top.UserKey;
        if (_keyBuffer.Length < userKey.Length)
        {
            _keyBuffer = new byte[Math.Max(userKey.Length, Math.Min(_keyBuffer.Length * 2, InternalKey.MaxUserKeyLength))];
        }

        userKey.CopyTo(_keyBuffer);
        length = userKey.Length;
        return top.Trailer;
    }

    private void Rebuild(bool forward)
    {
        _forward = forward;
        _count = 0;
        for (int index = 0; index < _children.Length; index++)
        {
            if (_children[index].IsValid)
            {
                _heap[_count++] = index;
            }
        }

        for (int index = (_count / 2) - 1; index >= 0; index--)
        {
            SiftDown(index);
        }
    }

    private void RestoreTop()
    {
        if (!_children[_heap[0]].IsValid)
        {
            _count--;
            _heap[0] = _heap[_count];
        }

        if (_count > 0)
        {
            SiftDown(0);
        }
    }

    private void SiftDown(int position)
    {
        int item = _heap[position];
        while (true)
        {
            int child = (2 * position) + 1;
            if (child >= _count)
            {
                break;
            }

            if (child + 1 < _count && Precedes(_heap[child + 1], _heap[child]))
            {
                child++;
            }

            if (!Precedes(_heap[child], item))
            {
                break;
            }

            _heap[position] = _heap[child];
            position = child;
        }

        _heap[position] = item;
    }

    private bool Precedes(int left, int right)
    {
        IInternalIterator a = _children[left];
        IInternalIterator b = _children[right];
        int order = _comparer.Compare(a.UserKey, a.Trailer, b.UserKey, b.Trailer);
        if (order == 0)
        {
            return left < right;
        }

        // Compare signs directly: negating int.MinValue from a custom comparer would stay negative.
        return _forward ? order < 0 : order > 0;
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
}
