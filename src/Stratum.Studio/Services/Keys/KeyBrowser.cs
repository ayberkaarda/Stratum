using System.Diagnostics;
using Stratum.Studio.Services.Sessions;
using Stratum.Studio.Services.Snapshots;
using Stratum.Studio.Services.Threading;

namespace Stratum.Studio.Services.Keys;

internal sealed class KeyBrowser(IDatabaseAccess access, SnapshotService snapshots, IUiDispatcher dispatcher) : IKeyBrowser
{
    private long _nextId;
    public async Task<IKeyBrowseSession> StartAsync(KeyQuery query, SnapshotId? snapshot, int pageSize, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageSize);
        long sessionId = access.SessionId;
        SnapshotService.SnapshotLease? lease = snapshot is { } id ? snapshots.Retain(id) : null;
        Snapshot handle;
        try { handle = lease?.Handle ?? await access.RunAsync((database, _) => database.AcquireSnapshot(), cancellationToken); }
        catch (Exception error)
        {
            if (lease is not null) { await snapshots.DropAsync(lease); }
            if (error is StratumException) { throw new DatabaseOperationException(error.Message, error); }
            throw;
        }
        if (sessionId == 0 || sessionId != access.SessionId)
        {
            if (lease is null) { await Task.Run(handle.Dispose, CancellationToken.None); }
            else { await snapshots.DropAsync(lease); }
            throw new SessionClosedException();
        }
        BrowseSession browse = new(++_nextId, sessionId, query, snapshot, handle, pageSize, access, snapshots, lease, dispatcher);
        access.Register(browse);
        return browse;
    }

    private sealed class BrowseSession(long browseId, long sessionId, KeyQuery query, SnapshotId? snapshotId, Snapshot handle,
        int pageSize, IDatabaseAccess access, SnapshotService snapshots, SnapshotService.SnapshotLease? lease, IUiDispatcher dispatcher) : IKeyBrowseSession
    {
        private readonly SemaphoreSlim _requests = new(1, 1);
        private readonly List<KeyPage> _cache = [];
        private KeyPage? _page;
        private long _requestId;
        private long _decoded;
        private int _disposed;
        public long BrowseId { get; } = browseId;
        public KeyQuery Query { get; } = query;
        public SnapshotId? Snapshot { get; } = snapshotId;
        public ulong ViewSequence { get; } = handle.Sequence;
        public int PageSize { get; } = pageSize;
        public KeyBrowseStats Stats { get; private set; } = new(0, null, null, 0, null);

        public Task<KeyPage> FirstAsync(CancellationToken cancellationToken = default) => LoadAsync(Position.First, default, cancellationToken);
        public Task<KeyPage> LastAsync(CancellationToken cancellationToken = default) => LoadAsync(Position.Last, default, cancellationToken);
        public Task<KeyPage> NextAsync(CancellationToken cancellationToken = default) => LoadAsync(Position.Next, default, cancellationToken);
        public Task<KeyPage> PreviousAsync(CancellationToken cancellationToken = default) => LoadAsync(Position.Previous, default, cancellationToken);
        public Task<KeyPage> SeekAsync(ReadOnlyMemory<byte> target, CancellationToken cancellationToken = default) => LoadAsync(Position.Seek, target, cancellationToken);

        private ReadOptions ReadOptions => new()
        {
            Snapshot = handle,
            // Studio opens without a prefix extractor. ReadOptions.Prefix requires one,
            // so arbitrary byte prefixes must use equivalent bytewise range bounds.
            LowerBound = Query.Mode == KeyScanMode.Range ? Query.LowerBound : Query.Mode == KeyScanMode.Prefix ? Query.Prefix : null,
            UpperBound = Query.Mode == KeyScanMode.Range ? Query.UpperBound : Query.Mode == KeyScanMode.Prefix ? PrefixUpperBound(Query.Prefix) : null,
        };

        private static ReadOnlyMemory<byte>? PrefixUpperBound(ReadOnlyMemory<byte>? prefix)
        {
            if (prefix is not { } value) { return null; }
            byte[] upper = value.ToArray();
            for (int index = upper.Length - 1; index >= 0; index--)
            {
                if (upper[index] == byte.MaxValue) { continue; }
                upper[index]++;
                return upper.AsMemory(0, index + 1);
            }
            return null;
        }

        private void EnsureCurrent()
        {
            if (Volatile.Read(ref _disposed) != 0 || access.SessionId != sessionId) { throw new SessionClosedException(); }
        }

        private async Task<KeyPage> LoadAsync(Position position, ReadOnlyMemory<byte> target, CancellationToken cancellationToken)
        {
            await _requests.WaitAsync(cancellationToken);
            try
            {
                EnsureCurrent();
                KeyPage? previous = _page;
                long requestId = ++_requestId;
                bool backward = position is Position.Last or Position.Previous;
                int? pageNumber = position == Position.First ? 1 : position == Position.Next && previous?.PageNumber is { } next ? next + 1 : position == Position.Previous && previous?.PageNumber is { } prior ? Math.Max(1, prior - 1) : null;
                if (Query.Mode == KeyScanMode.Seek && position == Position.First) { pageNumber = null; }
                KeyPage? cached = pageNumber is { } cachedNumber ? _cache.FirstOrDefault(page => page.PageNumber == cachedNumber) : null;
                if (cached is not null)
                {
                    KeyPage hit = cached with { RequestId = requestId, Direction = backward ? PageDirection.Backward : PageDirection.Forward };
                    EnsureCurrent();
                    await dispatcher.InvokeAsync(() => _page = hit);
                    return hit;
                }
                (KeyPage Page, long[] Timings) result = await access.RunAsync((database, token) =>
                {
                    using StratumIterator iterator = database.CreateIterator(ReadOptions);
                    if (position == Position.Last) { iterator.SeekToLast(); }
                    else if (position == Position.Seek) { iterator.Seek(target.Span); }
                    else if (position == Position.Next && previous?.Rows.Count > 0)
                    {
                        iterator.Seek(previous.Rows[^1].Key.Span);
                        if (iterator.IsValid) { iterator.Next(); }
                    }
                    else if (position == Position.Previous && previous?.Rows.Count > 0)
                    {
                        iterator.SeekForPrev(previous.Rows[0].Key.Span);
                        if (iterator.IsValid) { iterator.Prev(); }
                    }
                    else if (Query.Mode == KeyScanMode.Seek && Query.SeekKey is { } seek) { iterator.Seek(seek.Span); pageNumber = null; }
                    else { iterator.SeekToFirst(); }
                    List<KeyRow> rows = [];
                    List<long> timings = [];
                    while (iterator.IsValid && rows.Count < PageSize)
                    {
                        token.ThrowIfCancellationRequested();
                        rows.Add(new(null, iterator.Key.ToArray(), iterator.Sequence, iterator.Value.Length, iterator.Value[..Math.Min(64, iterator.Value.Length)].ToArray()));
                        long start = Stopwatch.GetTimestamp();
                        if (backward) { iterator.Prev(); } else { iterator.Next(); }
                        timings.Add(Stopwatch.GetTimestamp() - start);
                    }
                    bool more = iterator.IsValid;
                    if (backward) { rows.Reverse(); }
                    if (pageNumber is { } number)
                    {
                        for (int index = 0; index < rows.Count; index++) { rows[index] = rows[index] with { Ordinal = ((long)number - 1) * PageSize + index + 1 }; }
                    }
                    bool hasPrevious = backward ? more : false;
                    bool hasNext = backward ? false : more;
                    if (rows.Count > 0)
                    {
                        if (backward) { iterator.Seek(rows[^1].Key.Span); iterator.Next(); hasNext = iterator.IsValid; }
                        else { iterator.SeekForPrev(rows[0].Key.Span); iterator.Prev(); hasPrevious = iterator.IsValid; }
                    }
                    return (new KeyPage(BrowseId, requestId, pageNumber, rows, hasPrevious, hasNext, backward ? PageDirection.Backward : PageDirection.Forward) { SessionId = sessionId }, timings.ToArray());
                }, cancellationToken);
                EnsureCurrent();
                await dispatcher.InvokeAsync(() =>
                {
                    _page = result.Page;
                    _decoded += result.Page.Rows.Count;
                    _cache.RemoveAll(page => page.PageNumber == result.Page.PageNumber);
                    _cache.Add(result.Page);
                    if (_cache.Count > 3)
                    {
                        KeyPage farthest = _cache.OrderByDescending(page => Math.Abs((page.PageNumber ?? 0) - (result.Page.PageNumber ?? 0))).First();
                        _cache.Remove(farthest);
                    }
                    int[] numbers = _cache.Where(page => page.PageNumber.HasValue).Select(page => page.PageNumber!.Value).ToArray();
                    Array.Sort(result.Timings);
                    TimeSpan? median = result.Timings.Length == 0 ? null : TimeSpan.FromSeconds((double)result.Timings[result.Timings.Length / 2] / Stopwatch.Frequency);
                    Stats = new(_cache.Count, numbers.Length == 0 ? null : numbers.Min(), numbers.Length == 0 ? null : numbers.Max(), _decoded, median);
                });
                return result.Page;
            }
            catch (StratumException error) { throw new DatabaseOperationException(error.Message, error); }
            finally { _requests.Release(); }
        }

        public async Task<ValueRecord?> ReadValueAsync(ReadOnlyMemory<byte> key, CancellationToken cancellationToken = default)
        {
            await _requests.WaitAsync(cancellationToken);
            try
            {
                EnsureCurrent();
                ValueRecord? value = await access.RunAsync((database, _) =>
                {
                    using StratumIterator iterator = database.CreateIterator(new ReadOptions { Snapshot = handle });
                    iterator.Seek(key.Span);
                    return iterator.IsValid && iterator.Key.SequenceEqual(key.Span) ? new ValueRecord(iterator.Key.ToArray(), iterator.Value.ToArray(), iterator.Sequence, ViewSequence) { SessionId = sessionId } : null;
                }, cancellationToken);
                EnsureCurrent();
                return value;
            }
            catch (StratumException error) { throw new DatabaseOperationException(error.Message, error); }
            finally { _requests.Release(); }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) { return; }
            await _requests.WaitAsync();
            try
            {
                access.Unregister(this);
                if (lease is null) { await Task.Run(handle.Dispose); }
                else { await snapshots.DropAsync(lease); }
                await dispatcher.InvokeAsync(_cache.Clear);
            }
            finally { _requests.Release(); }
        }

        private enum Position { First, Last, Next, Previous, Seek }
    }
}
