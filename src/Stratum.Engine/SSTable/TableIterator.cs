using Stratum.Engine.Primitives;

namespace Stratum.Engine.SSTable;

internal sealed class TableIterator : IDisposable
{
    private readonly TableReader _reader;
    private readonly bool _fillCache;
    private readonly BlockIterator _index;
    private readonly BlockIterator _data;
    private BlockBuffer? _pin;
    private bool _disposed;
    public TableIterator(TableReader reader, bool fillCache)
    {
        _reader = reader;
        _fillCache = fillCache;
        _index = reader.CreateIndexIterator();
        _data = new(reader.Comparer);
    }

    private void RequireAlive()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _reader.RequireAlive();
    }

    public bool IsValid
    {
        get
        {
            RequireAlive();
            return _data.IsValid;
        }
    }

    public ReadOnlySpan<byte> Key
    {
        get
        {
            RequireAlive();
            return _data.Key;
        }
    }

    public ReadOnlySpan<byte> UserKey => InternalKey.ExtractUserKey(Key);
    public ulong Trailer => InternalKey.ExtractTrailer(Key);
    public ReadOnlySpan<byte> Value
    {
        get
        {
            RequireAlive();
            return _data.Value;
        }
    }

    private bool Load()
    {
        _data.Clear();
        _pin?.Release();
        _pin = null;
        if (!_index.IsValid)
        {
            return false;
        }
        TableBlockHandle handle = _reader.DecodeHandle(_index.Value, (long)_reader.Footer.Index.Offset + _index.ValueOffset);
        _pin = _reader.ReadBlock(handle, TableBlockKind.Data, _fillCache);
        _data.Reset(BlockReader.Open(_pin.Memory, _reader.FileName, (long)handle.Offset).WithValidatedInternalKeys());
        return true;
    }

    public void SeekToFirst()
    {
        RequireAlive();
        _index.SeekToFirst();
        if (Load())
        {
            _data.SeekToFirst();
        }
    }

    public void SeekToLast()
    {
        RequireAlive();
        _index.SeekToLast();
        if (Load())
        {
            _data.SeekToLast();
        }
    }

    public void Seek(ReadOnlySpan<byte> userKey, ulong trailer)
    {
        RequireAlive();
        Span<byte> target = stackalloc byte[InternalKey.MaxUserKeyLength + 8];
        int length = InternalKey.Encode(target, userKey, trailer);
        _index.Seek(target[..length]);
        if (Load())
        {
            _data.Seek(target[..length]);
            if (!_data.IsValid)
            {
                _index.Next();
                if (Load())
                {
                    _data.SeekToFirst();
                }
            }
        }
    }

    public void SeekForPrev(ReadOnlySpan<byte> userKey, ulong trailer)
    {
        RequireAlive();
        Span<byte> target = stackalloc byte[InternalKey.MaxUserKeyLength + 8];
        int length = InternalKey.Encode(target, userKey, trailer);
        _index.Seek(target[..length]);
        if (!_index.IsValid)
        {
            _index.SeekToLast();
        }
        if (Load())
        {
            _data.SeekForPrev(target[..length]);
            if (!_data.IsValid)
            {
                _index.Prev();
                if (Load())
                {
                    _data.SeekToLast();
                }
            }
        }
    }

    public void Next()
    {
        RequireAlive();
        if (!_data.IsValid)
        {
            return;
        }
        _data.Next();
        if (!_data.IsValid)
        {
            _index.Next();
            if (Load())
            {
                _data.SeekToFirst();
            }
        }
    }

    public void Prev()
    {
        RequireAlive();
        if (!_data.IsValid)
        {
            return;
        }
        _data.Prev();
        if (!_data.IsValid)
        {
            _index.Prev();
            if (Load())
            {
                _data.SeekToLast();
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _data.Clear();
        _index.Clear();
        _pin?.Release();
        _pin = null;
    }
}
