using Stratum.Engine.Primitives;
using Stratum.Engine.SSTable;

namespace Stratum.Engine.Diagnostics.Inspection;

/// <summary>
/// Synchronous cursor over the entries of one non-filter block. Holds one reference on the block contents from the
/// first <see cref="MoveNext"/> until the end of the block or <see cref="Dispose"/>. Single consumer.
/// </summary>
internal sealed class BlockEntryCursor : IDisposable
{
    private readonly TableInspection _owner;
    private readonly TableBlockHandle _handle;
    private readonly BlockKind _kind;
    private BlockBuffer? _buffer;
    private BlockIterator? _iterator;
    private bool _finished;

    /// <summary>Initializes a cursor; the block is read on the first <see cref="MoveNext"/>.</summary>
    /// <param name="owner">The inspection.</param>
    /// <param name="handle">A listed, non-filter block.</param>
    /// <param name="kind">The kind of the block.</param>
    public BlockEntryCursor(TableInspection owner, TableBlockHandle handle, BlockKind kind)
    {
        _owner = owner;
        _handle = handle;
        _kind = kind;
    }

    /// <summary>Advances to the next entry.</summary>
    /// <returns><see langword="false"/> past the last entry.</returns>
    /// <exception cref="StratumCorruptionException">The block is damaged.</exception>
    /// <exception cref="ObjectDisposedException">The inspection has been disposed.</exception>
    public bool MoveNext()
    {
        if (_finished)
        {
            return false;
        }

        _owner.RequireAlive();
        if (_iterator == null)
        {
            TableReader reader = _owner.Reader;
            _buffer = reader.ReadBlock(_handle, _kind == BlockKind.Data, fillCache: false);
            _iterator = new BlockIterator(_kind is BlockKind.Data or BlockKind.Index ? reader.Comparer : null);
            _iterator.Reset(BlockReader.Open(_buffer.Memory, reader.FileName, (long)_handle.Offset));
            _iterator.SeekToFirst();
        }
        else
        {
            _iterator.Next();
        }

        if (!_iterator.IsValid)
        {
            Release();
            return false;
        }

        return true;
    }

    /// <summary>Copies the current entry.</summary>
    /// <returns>An entry with owned memories.</returns>
    public InspectedEntry CreateEntry()
    {
        BlockIterator iterator = _iterator!;
        if (_kind is BlockKind.Data or BlockKind.Index)
        {
            ReadOnlySpan<byte> userKey = InternalKey.Parse(iterator.Key, out ulong sequence, out EntryType type);
            return new InspectedEntry(userKey.ToArray(), iterator.Value.ToArray(), sequence, type);
        }

        return new InspectedEntry(iterator.Key.ToArray(), iterator.Value.ToArray(), 0, EntryType.Put);
    }

    /// <summary>Releases the block reference, if any. Calling it more than once has no effect.</summary>
    public void Dispose() => Release();

    private void Release()
    {
        _finished = true;
        _iterator?.Clear();
        _buffer?.Release();
        _buffer = null;
    }
}

/// <summary>
/// The asynchronous entry sequence of one block. Every enumeration reads the block anew; the work is synchronous, so
/// each step completes immediately.
/// </summary>
internal sealed class BlockEntries : IAsyncEnumerable<InspectedEntry>
{
    private readonly TableInspection _owner;
    private readonly TableBlockHandle _handle;
    private readonly BlockKind _kind;
    private readonly CancellationToken _token;

    /// <summary>Initializes the sequence.</summary>
    /// <param name="owner">The inspection.</param>
    /// <param name="handle">A listed, non-filter block.</param>
    /// <param name="kind">The kind of the block.</param>
    /// <param name="token">The token given to <see cref="SstInspection.ReadBlockAsync"/>.</param>
    public BlockEntries(TableInspection owner, TableBlockHandle handle, BlockKind kind, CancellationToken token)
    {
        _owner = owner;
        _handle = handle;
        _kind = kind;
        _token = token;
    }

    /// <inheritdoc/>
    public IAsyncEnumerator<InspectedEntry> GetAsyncEnumerator(CancellationToken cancellationToken = default) =>
        new Enumerator(new BlockEntryCursor(_owner, _handle, _kind), _token, cancellationToken);

    private sealed class Enumerator(BlockEntryCursor cursor, CancellationToken first, CancellationToken second)
        : IAsyncEnumerator<InspectedEntry>
    {
        private InspectedEntry? _current;

        public InspectedEntry Current => _current ?? throw new InvalidOperationException("The enumerator is not positioned on an entry.");

        public ValueTask<bool> MoveNextAsync()
        {
            first.ThrowIfCancellationRequested();
            second.ThrowIfCancellationRequested();
            if (!cursor.MoveNext())
            {
                _current = null;
                return ValueTask.FromResult(false);
            }

            _current = cursor.CreateEntry();
            return ValueTask.FromResult(true);
        }

        public ValueTask DisposeAsync()
        {
            cursor.Dispose();
            _current = null;
            return ValueTask.CompletedTask;
        }
    }
}
