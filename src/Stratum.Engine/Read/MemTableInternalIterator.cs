using Stratum.Engine.MemTable;

namespace Stratum.Engine.Read;

/// <summary>An <see cref="IInternalIterator"/> over one MemTable.</summary>
/// <remarks>The cursor sees entries linked before or during its use; callers filter by sequence. Disposal holds no
/// resource and only invalidates the cursor.</remarks>
internal sealed class MemTableInternalIterator : IInternalIterator
{
    private readonly MemTableIterator _cursor;
    private bool _disposed;

    /// <summary>Initializes a new, unpositioned cursor.</summary>
    /// <param name="table">The MemTable.</param>
    /// <exception cref="ArgumentNullException"><paramref name="table"/> is <see langword="null"/>.</exception>
    public MemTableInternalIterator(SkipListMemTable table)
    {
        ArgumentNullException.ThrowIfNull(table);
        _cursor = table.CreateIterator();
    }

    /// <inheritdoc/>
    public bool IsValid
    {
        get
        {
            ThrowIfDisposed();
            return _cursor.IsValid;
        }
    }

    /// <inheritdoc/>
    public ReadOnlySpan<byte> UserKey
    {
        get
        {
            ThrowIfDisposed();
            return _cursor.UserKey;
        }
    }

    /// <inheritdoc/>
    public ulong Trailer
    {
        get
        {
            ThrowIfDisposed();
            return _cursor.Trailer;
        }
    }

    /// <inheritdoc/>
    public ReadOnlySpan<byte> Value
    {
        get
        {
            ThrowIfDisposed();
            return _cursor.Value;
        }
    }

    /// <inheritdoc/>
    public void SeekToFirst()
    {
        ThrowIfDisposed();
        _cursor.SeekToFirst();
    }

    /// <inheritdoc/>
    public void SeekToLast()
    {
        ThrowIfDisposed();
        _cursor.SeekToLast();
    }

    /// <inheritdoc/>
    public void Seek(ReadOnlySpan<byte> userKey, ulong trailer)
    {
        ThrowIfDisposed();
        _cursor.Seek(userKey, trailer);
    }

    /// <inheritdoc/>
    public void SeekForPrev(ReadOnlySpan<byte> userKey, ulong trailer)
    {
        ThrowIfDisposed();
        _cursor.SeekForPrev(userKey, trailer);
    }

    /// <inheritdoc/>
    public void Next()
    {
        ThrowIfDisposed();
        _cursor.Next();
    }

    /// <inheritdoc/>
    public void Prev()
    {
        ThrowIfDisposed();
        _cursor.Prev();
    }

    /// <inheritdoc/>
    public void Dispose() => _disposed = true;

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
}
