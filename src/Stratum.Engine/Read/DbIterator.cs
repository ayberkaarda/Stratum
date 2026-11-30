using Stratum.Engine.Cache;
using Stratum.Engine.Diagnostics;
using Stratum.Engine.Primitives;
using Stratum.Engine.Version;

namespace Stratum.Engine.Read;

/// <summary>Collapses a pinned internal merge into snapshot-visible user entries.</summary>
internal sealed class DbIterator : StratumIterator
{
    private readonly Lock _gate = new();
    private readonly ReadView _view;
    private readonly SnapshotRegistry _registry;
    private readonly SnapshotRegistration _retention;
    private readonly MergingIterator _cursor;
    private readonly IteratorSettings _settings;
    private readonly EngineMetrics? _metrics;
    private readonly Action<long>? _fullScanObserver;
    private readonly Action<DbIterator>? _released;
    private readonly ulong _sequence;
    private readonly bool _empty;
    private readonly byte[] _key = new byte[InternalKey.MaxUserKeyLength];
    private readonly byte[] _runKey = new byte[InternalKey.MaxUserKeyLength];
    private byte[] _value = new byte[256];
    private int _keyLength;
    private int _valueLength;
    private ulong _entrySequence;
    private bool _valid;
    private bool _disposed;
    private bool _forward = true;
    private bool _fullScan;
    private long _scanBytes;

    public DbIterator(ReadView view, ulong sequence, SnapshotRegistry registry, SnapshotRegistration retention,
        TableCache tableCache, IteratorSettings settings, EngineMetrics? metrics, Action<long>? fullScanObserver,
        Action<DbIterator>? released)
    {
        _view = view;
        _sequence = Math.Min(sequence, view.Ceiling);
        _registry = registry;
        _retention = retention;
        _settings = settings;
        _metrics = metrics;
        _fullScanObserver = fullScanObserver;
        _released = released;
        var children = new List<IInternalIterator>();
        try
        {
            _empty = settings.LowerBound is { } lower && settings.UpperBound is { } upper
                && view.Version.Comparer.UserComparer.Compare(lower, upper) >= 0;
            children.Add(new MemTableInternalIterator(view.Active.Table));
            foreach (MemTableSegment immutable in view.Immutables)
            {
                children.Add(new MemTableInternalIterator(immutable.Table));
            }

            foreach (FileMetadata file in view.Version.GetFiles(0))
            {
                if (!settings.Overlaps(file, view.Version.Comparer.UserComparer)) { continue; }
                TableInternalIterator? child = ReadTableAccess.Open(tableCache, file, settings, metrics);
                if (child is not null)
                {
                    children.Add(child);
                }
            }

            for (int level = 1; level < LsmVersion.LevelCount; level++)
            {
                if (view.Version.GetFileCount(level) != 0)
                {
                    children.Add(new LevelIterator(view.Version, level, tableCache, settings, metrics));
                }
            }

            _cursor = new MergingIterator(view.Version.Comparer, children);
        }
        catch
        {
            foreach (IInternalIterator child in children)
            {
                child.Dispose();
            }

            view.Release();
            registry.Unregister(retention);
            throw;
        }
    }

    public override bool IsValid
    {
        get
        {
            lock (_gate)
            {
                ThrowIfDisposed();
                return _valid;
            }
        }
    }

    public override ReadOnlySpan<byte> Key
    {
        get
        {
            lock (_gate)
            {
                CheckCurrent();
                return _key.AsSpan(0, _keyLength);
            }
        }
    }

    public override ReadOnlySpan<byte> Value
    {
        get
        {
            lock (_gate)
            {
                CheckCurrent();
                return _value.AsSpan(0, _valueLength);
            }
        }
    }

    public override ulong Sequence
    {
        get
        {
            lock (_gate)
            {
                CheckCurrent();
                return _entrySequence;
            }
        }
    }

    public override ulong SnapshotSequence
    {
        get
        {
            lock (_gate)
            {
                ThrowIfDisposed();
                return _sequence;
            }
        }
    }

    public override void SeekToFirst() => Move(Movement.First, default);
    public override void SeekToLast() => Move(Movement.Last, default);
    public override void Seek(ReadOnlySpan<byte> target) => Move(Movement.Seek, target);
    public override void SeekForPrev(ReadOnlySpan<byte> target) => Move(Movement.SeekPrev, target);
    public override void Next() => Move(Movement.Next, default);
    public override void Prev() => Move(Movement.Prev, default);

    private void Move(Movement movement, ReadOnlySpan<byte> target)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            long start = EngineMetrics.GetTimestamp();
            try
            {
                if (movement != Movement.Next)
                {
                    _fullScan = movement == Movement.First && _settings.LowerBound is null
                        && _settings.UpperBound is null && _settings.Prefix is null;
                    _scanBytes = 0;
                }

                if (_empty)
                {
                    _valid = false;
                    return;
                }

                switch (movement)
                {
                    case Movement.First:
                        if (_settings.LowerBound is { } lower)
                        {
                            _cursor.Seek(lower, ulong.MaxValue);
                        }
                        else
                        {
                            _cursor.SeekToFirst();
                        }

                        ScanForward(skipCurrent: false);
                        break;
                    case Movement.Last:
                        if (_settings.UpperBound is { } upper)
                        {
                            _cursor.SeekForPrev(upper, ulong.MaxValue);
                        }
                        else
                        {
                            _cursor.SeekToLast();
                        }

                        ScanBackward();
                        break;
                    case Movement.Seek:
                        if (_settings.LowerBound is { } minimum && Compare(target, minimum) < 0)
                        {
                            target = minimum;
                        }

                        _cursor.Seek(target, ulong.MaxValue);
                        ScanForward(skipCurrent: false);
                        break;
                    case Movement.SeekPrev:
                        if (_settings.UpperBound is { } maximum && Compare(target, maximum) >= 0)
                        {
                            _cursor.SeekForPrev(maximum, ulong.MaxValue);
                        }
                        else
                        {
                            _cursor.SeekForPrev(target, 0);
                        }

                        ScanBackward();
                        break;
                    case Movement.Next:
                        if (!_valid)
                        {
                            return;
                        }

                        if (!_forward)
                        {
                            _cursor.Seek(_key.AsSpan(0, _keyLength), 0);
                        }

                        ScanForward(skipCurrent: true);
                        break;
                    case Movement.Prev:
                        if (!_valid)
                        {
                            return;
                        }

                        if (_forward)
                        {
                            _cursor.SeekForPrev(_key.AsSpan(0, _keyLength), ulong.MaxValue);
                        }

                        ScanBackward();
                        break;
                }

                if (_fullScan)
                {
                    if (_valid)
                    {
                        _scanBytes += _keyLength + _valueLength;
                    }
                    else
                    {
                        _fullScan = false;
                        _fullScanObserver?.Invoke(_scanBytes);
                    }
                }
            }
            finally
            {
                _metrics?.RecordIteratorMove(EngineMetrics.ElapsedSeconds(start), _valid);
            }
        }
    }

    private void ScanForward(bool skipCurrent)
    {
        _forward = true;
        _valid = false;
        int skipLength = -1;
        if (skipCurrent)
        {
            _key.AsSpan(0, _keyLength).CopyTo(_runKey);
            skipLength = _keyLength;
        }

        while (_cursor.IsValid)
        {
            ReadOnlySpan<byte> key = _cursor.UserKey;
            if (_settings.UpperBound is { } upper && Compare(key, upper) >= 0)
            {
                return;
            }

            if ((skipLength >= 0 && Compare(key, _runKey.AsSpan(0, skipLength)) == 0)
                || InternalKey.GetSequence(_cursor.Trailer) > _sequence)
            {
                _cursor.Next();
                continue;
            }

            if (InternalKey.GetEntryType(_cursor.Trailer) == EntryType.Put && MatchesPrefix(key))
            {
                CopyCurrent();
                return;
            }

            skipLength = key.Length;
            key.CopyTo(_runKey);
            _cursor.Next();
        }
    }

    private void ScanBackward()
    {
        _forward = false;
        _valid = false;
        while (_cursor.IsValid)
        {
            ReadOnlySpan<byte> key = _cursor.UserKey;
            if (_settings.LowerBound is { } lower && Compare(key, lower) < 0)
            {
                return;
            }

            int length = key.Length;
            key.CopyTo(_runKey);
            do
            {
                if (InternalKey.GetSequence(_cursor.Trailer) <= _sequence)
                {
                    if (InternalKey.GetEntryType(_cursor.Trailer) == EntryType.Put && MatchesPrefix(_cursor.UserKey))
                    {
                        CopyCurrent();
                    }
                    else
                    {
                        _valid = false;
                    }
                }

                _cursor.Prev();
            }
            while (_cursor.IsValid && Compare(_cursor.UserKey, _runKey.AsSpan(0, length)) == 0);

            if (_valid)
            {
                return;
            }
        }
    }

    private void CopyCurrent()
    {
        _keyLength = _cursor.UserKey.Length;
        _cursor.UserKey.CopyTo(_key);
        _valueLength = _cursor.Value.Length;
        if (_value.Length < _valueLength)
        {
            Array.Resize(ref _value, Math.Max(_valueLength, _value.Length * 2));
        }

        _cursor.Value.CopyTo(_value);
        _entrySequence = InternalKey.GetSequence(_cursor.Trailer);
        _valid = true;
    }

    private int Compare(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right) => _view.Version.Comparer.UserComparer.Compare(left, right);

    private bool MatchesPrefix(ReadOnlySpan<byte> key) => _settings.PrefixExtractor is not { } extractor
        || (extractor.InDomain(key) && extractor.ExtractPrefix(key).SequenceEqual(_settings.Prefix));

    private void CheckCurrent()
    {
        ThrowIfDisposed();
        if (!_valid)
        {
            throw new InvalidOperationException("The iterator is not positioned on an entry.");
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    public override void Dispose()
    {
        bool release = false;
        try
        {
            lock (_gate)
            {
                if (_disposed) { return; }
                _disposed = true;
                _valid = false;
                release = true;
                _cursor.Dispose();
            }
        }
        finally
        {
            if (release)
            {
                // Release callbacks and metadata registration never run under the movement lock.
                try { _view.Release(); }
                finally
                {
                    try { _registry.Unregister(_retention); }
                    finally { _released?.Invoke(this); }
                }
            }
        }
    }

    // The release callback runs synchronously on this thread; shutdown must enumerate a copy of its child registry.
    internal void Invalidate() => Dispose();

    private enum Movement { First, Last, Seek, SeekPrev, Next, Prev }
}
