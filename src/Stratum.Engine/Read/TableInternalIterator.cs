using Stratum.Engine.Cache;
using Stratum.Engine.SSTable;

namespace Stratum.Engine.Read;

/// <summary>An <see cref="IInternalIterator"/> over one table borrowed from the <see cref="TableCache"/>.</summary>
/// <remarks>The cursor owns the lease and the underlying <see cref="TableIterator"/>; disposal releases the block
/// pin and then the lease, so the reader stays open for the cursor's lifetime even after cache eviction.</remarks>
internal sealed class TableInternalIterator : IInternalIterator
{
    private readonly TableCacheLease _lease;
    private readonly TableIterator _cursor;
    private bool _disposed;

    /// <summary>Initializes a new, unpositioned cursor and takes ownership of <paramref name="lease"/>.</summary>
    /// <param name="lease">A lease on the table; disposed with the cursor, also when this constructor throws.</param>
    /// <param name="fillCache">Whether data blocks read on a miss enter the block cache.</param>
    public TableInternalIterator(TableCacheLease lease, bool fillCache)
    {
        try
        {
            _cursor = lease.Reader.CreateIterator(fillCache);
        }
        catch
        {
            lease.Dispose();
            throw;
        }

        _lease = lease;
    }

    /// <summary>Gets the file number of the table.</summary>
    public ulong FileNumber
    {
        get
        {
            ThrowIfDisposed();
            return _lease.Reader.FileNumber;
        }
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
    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            _cursor.Dispose();
            _lease.Dispose();
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
}
