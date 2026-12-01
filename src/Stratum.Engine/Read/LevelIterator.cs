using Stratum.Engine.Cache;
using Stratum.Engine.Diagnostics;
using Stratum.Engine.Version;

namespace Stratum.Engine.Read;

/// <summary>Concatenates disjoint files, holding only the current file's lease.</summary>
/// <remarks>The table cursor of the current file stays open across repositioning: a seek that lands in the same file
/// reuses it instead of borrowing the table and building a new cursor, so repeated seeks within one file allocate
/// nothing.</remarks>
internal sealed class LevelIterator(LsmVersion version, int level, TableCache cache, IteratorSettings settings,
    EngineMetrics? metrics) : IInternalIterator
{
    private TableInternalIterator? _cursor;
    private int _cursorIndex = -1;
    private int _index;
    private bool _disposed;

    public bool IsValid => !_disposed && _cursor is { IsValid: true };
    public ReadOnlySpan<byte> UserKey => Current.UserKey;
    public ulong Trailer => Current.Trailer;
    public ReadOnlySpan<byte> Value => Current.Value;
    private TableInternalIterator Current => _cursor ?? throw new InvalidOperationException("The iterator is not positioned.");

    public void SeekToFirst()
    {
        Reset(0);
        FindFile(forward: true);
    }

    public void SeekToLast()
    {
        Reset(version.GetFileCount(level) - 1);
        FindFile(forward: false);
    }

    public void Seek(ReadOnlySpan<byte> userKey, ulong trailer)
    {
        Reset(version.FindFile(level, userKey));
        if (TryOpen())
        {
            _cursor!.Seek(userKey, trailer);
            if (_cursor.IsValid)
            {
                return;
            }
        }

        _index++;
        FindFile(forward: true);
    }

    public void SeekForPrev(ReadOnlySpan<byte> userKey, ulong trailer)
    {
        Reset(Math.Min(version.FindFile(level, userKey), version.GetFileCount(level) - 1));
        if (TryOpen())
        {
            _cursor!.SeekForPrev(userKey, trailer);
            if (_cursor.IsValid)
            {
                return;
            }
        }

        _index--;
        FindFile(forward: false);
    }

    public void Next()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!IsValid)
        {
            return;
        }

        _cursor!.Next();
        if (!_cursor.IsValid)
        {
            _index++;
            FindFile(forward: true);
        }
    }

    public void Prev()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!IsValid)
        {
            return;
        }

        _cursor!.Prev();
        if (!_cursor.IsValid)
        {
            _index--;
            FindFile(forward: false);
        }
    }

    private void Reset(int index)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _index = index;
    }

    private bool TryOpen()
    {
        if (_cursor is not null && _cursorIndex == _index)
        {
            // The version is pinned, so the same index is the same file: reuse its open cursor.
            return true;
        }

        Close();
        ReadOnlySpan<FileMetadata> files = version.GetFiles(level);
        if (_index < 0 || _index >= files.Length)
        {
            return false;
        }

        if (!settings.Overlaps(files[_index], version.Comparer.UserComparer)) { return false; }
        _cursor = ReadTableAccess.Open(cache, files[_index], settings, metrics);
        _cursorIndex = _cursor is null ? -1 : _index;
        return _cursor is not null;
    }

    private void Close()
    {
        TableInternalIterator? cursor = _cursor;
        _cursor = null;
        _cursorIndex = -1;
        cursor?.Dispose();
    }

    private void FindFile(bool forward)
    {
        while (_index >= 0 && _index < version.GetFileCount(level))
        {
            if (TryOpen())
            {
                if (forward)
                {
                    _cursor!.SeekToFirst();
                }
                else
                {
                    _cursor!.SeekToLast();
                }

                if (_cursor.IsValid)
                {
                    return;
                }
            }

            _index += forward ? 1 : -1;
        }

        Close();
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            Close();
        }
    }
}
