using Stratum.Studio.Services.Engine;
using Stratum.Studio.Services.Formatting;
using Stratum.Studio.Services.Sessions;
using Stratum.Studio.Services.Threading;

namespace Stratum.Studio.Services.Lsm;

internal sealed class LsmProjection : ILsmProjection, IDisposable
{
    private readonly DatabaseSession _session;
    private readonly EngineEventHub _events;
    private readonly IUiDispatcher _dispatcher;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private readonly Dictionary<ulong, LsmJobSource> _jobs = [];
    private readonly Dictionary<ulong, ulong> _flushWals = [];
    private readonly SortedSet<ulong> _immutableWals = [];
    private readonly Queue<double>[] _throughputs = [new(8), new(8)];
    private readonly List<JobSpan> _history = new(512);
    private readonly List<EngineEventItem> _recent = new(200);
    private readonly Dictionary<ulong, double> _tombstones = [];
    private readonly SemaphoreSlim _refresh = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _polling;
    private long _identity;
    private string? _label;
    private ulong _lastId;
    private long _observed;
    private long _dropped;
    private long _reconciledDropped;
    private bool _dirty;
    private bool _disposed;
    private DateTimeOffset _lastRefresh;
    public string? LastError { get; private set; }
    public LsmTreeModel? Current { get; private set; }
    public bool IsLive { get; set; } = true;
    public IReadOnlyList<JobSpan> History { get; private set; } = [];
    public IReadOnlyList<EngineEventItem> RecentEvents { get; private set; } = [];
    public long EventsObserved { get; private set; }
    public long EventsDropped { get; private set; }
    public event EventHandler? Changed;

    public LsmProjection(DatabaseSession session, EngineEventHub events, IUiDispatcher dispatcher, TimeProvider time)
    {
        _session = session; _events = events; _dispatcher = dispatcher; _time = time;
        session.StatusChanged += SessionChanged; events.Received += Received;
        SessionChanged(this, EventArgs.Empty);
        _polling = PollAsync(_stop.Token);
    }
    private void SessionChanged(object? sender, EventArgs args)
    {
        long id = _session.SessionId;
        lock (_gate)
        {
            if (id == _identity) { return; }
            _identity = id; _label = _session.Status.Session?.MetricsLabel;
            _jobs.Clear(); _flushWals.Clear(); _immutableWals.Clear(); _history.Clear(); _recent.Clear(); _lastId = 0; _observed = 0; _dropped = 0; _reconciledDropped = 0;
            foreach (Queue<double> queue in _throughputs) { queue.Clear(); }
            _dirty = id != 0;
        }
        LastError = null; Current = null; History = []; RecentEvents = []; EventsObserved = 0; EventsDropped = 0;
        Changed?.Invoke(this, EventArgs.Empty);
    }
    private void Received(EngineEvent value)
    {
        lock (_gate)
        {
            if (_disposed || _identity == 0 || value.DatabaseLabel != _label) { return; }
            _observed++;
            if (_lastId != 0 && value.Id > _lastId + 1) { _dropped += checked((long)(value.Id - _lastId - 1)); }
            _lastId = value.Id;
            string detail = value.Kind.ToString();
            if (value.Job is { } job)
            {
                bool flush = value.Kind is EngineEventKind.FlushBegin or EngineEventKind.FlushEnd;
                int target = flush ? 0 : Math.Min(6, job.Inputs.Count == 0 ? 1 : job.Inputs.Max(f => f.Level) + (job.Inputs.Select(f => f.Level).Distinct().Count() == 1 ? 1 : 0));
                detail = flush ? $"job {job.JobId} \u00b7 {FlushWalDetail(job.JobId)}{DisplayFormat.Bytes(job.InputBytes)}" : $"L{(job.Inputs.Count == 0 ? 0 : job.Inputs.Min(f => f.Level))} \u2192 L{target} \u00b7 {job.Inputs.Count} inputs";
                if (job.Status == JobStatus.Running)
                {
                    if (_jobs.Count >= 512) { ulong oldest = _jobs.Keys.First(); _jobs.Remove(oldest); _flushWals.Remove(oldest); }
                    if (flush) { ulong? inputWal = _immutableWals.Where(n => !_flushWals.ContainsValue(n)).Select(n => (ulong?)n).FirstOrDefault(); if (inputWal is { } number) { _flushWals[job.JobId] = number; detail = $"job {job.JobId} \u00b7 immutable {number:D6}.log \u00b7 {DisplayFormat.Bytes(job.InputBytes)}"; } }
                    _jobs[job.JobId] = new(job.JobId, flush ? EngineJobKind.Flush : EngineJobKind.Compaction, job.Inputs.Select(f => f.Number).ToArray(), target, job.InputBytes, value.Timestamp, null, job.Inputs.Select(f => f.Level).ToArray());
                    _history.Add(new(flush ? JobSpanKind.Flush : JobSpanKind.Compaction, job.JobId, value.Timestamp, null, null, detail));
                }
                else
                {
                    _jobs.Remove(job.JobId);
                    if (_flushWals.Remove(job.JobId, out ulong completedWal)) { _immutableWals.Remove(completedWal); }
                    int index = _history.FindLastIndex(span => span.JobId == job.JobId && span.Status is null);
                    if (index >= 0) { _history[index] = _history[index] with { End = value.Timestamp, Status = job.Status }; }
                    if (job.Status == JobStatus.Succeeded && job.Duration.TotalSeconds > 0 && job.InputBytes > 0)
                    { Queue<double> queue = _throughputs[flush ? 0 : 1]; if (queue.Count == 8) { queue.Dequeue(); } queue.Enqueue(job.InputBytes / job.Duration.TotalSeconds); }
                }
            }
            if (value.Stall is { } stall)
            {
                detail = $"{stall.Previous} \u2192 {stall.Current} \u00b7 {stall.Reason}";
                int index = _history.FindLastIndex(s => s.JobId is null && s.End is null);
                if (index >= 0) { _history[index] = _history[index] with { End = value.Timestamp }; }
                if (stall.Current != StallState.Normal) { _history.Add(new(stall.Current == StallState.Slowdown ? JobSpanKind.Slowdown : JobSpanKind.Stopped, null, value.Timestamp, null, null, stall.Reason)); }
            }
            if (value.WalRoll is { } wal) { if (_immutableWals.Count >= 512) { _immutableWals.Remove(_immutableWals.Min); } _immutableWals.Add(wal.PreviousNumber); detail = $"{wal.PreviousNumber:D6} \u2192 {wal.CurrentNumber:D6}"; }
            if (value.Error is { } error) { detail = error.Message; }
            if (_recent.Count == 200) { _recent.RemoveAt(199); }
            _recent.Insert(0, new(value.Id, value.Timestamp, value.Kind, detail));
            TrimHistory(value.Timestamp); _dirty = true;
        }
    }
    private string FlushWalDetail(ulong jobId)
    {
        ulong? wal = _flushWals.TryGetValue(jobId, out ulong matched) ? matched : Current?.Jobs.FirstOrDefault(j => j.JobId == jobId)?.InputWalNumber;
        return wal is { } number ? $"immutable {number:D6}.log \u00b7 " : string.Empty;
    }
    private void TrimHistory(DateTimeOffset now)
    {
        _history.RemoveAll(span => span.End < now - TimeSpan.FromMinutes(5));
        if (_history.Count > 512) { _history.RemoveRange(0, _history.Count - 512); }
    }
    private async Task PollAsync(CancellationToken ct)
    {
        using PeriodicTimer timer = new(TimeSpan.FromMilliseconds(100), _time);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                bool refresh; lock (_gate) { refresh = _identity != 0 && (_dirty || _time.GetUtcNow() - _lastRefresh >= TimeSpan.FromSeconds(1)); }
                if (refresh) { await RefreshAsync(ct).ConfigureAwait(false); }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
    }
    // A rewrite removes its inputs from the version; a trivial move keeps the file number and only changes
    // its level, so a compaction has finished once any input is gone or sits outside its begin level.
    private static bool InputsAtBeginLevels(LsmJobSource job, Dictionary<ulong, int> live)
    {
        for (int i = 0; i < job.InputFileNumbers.Count; i++)
        {
            if (!live.TryGetValue(job.InputFileNumbers[i], out int level)) { return false; }
            if (job.InputLevels is { } levels && levels[i] != level) { return false; }
        }
        return true;
    }
    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        await _refresh.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            long id; LsmJobSource[] jobs; JobSpan[] history; EngineEventItem[] recent; long observed; long dropped;
            lock (_gate)
            {
                id = _identity; if (id == 0 || _disposed) { return; }
                _dirty = false; _lastRefresh = _time.GetUtcNow(); TrimHistory(_lastRefresh);
                jobs = _jobs.Values.Select(job =>
                {
                    double[] rates = _throughputs[job.Kind == EngineJobKind.Flush ? 0 : 1].Order().ToArray();
                    double median = rates.Length == 0 ? 0 : (rates[(rates.Length - 1) / 2] + rates[rates.Length / 2]) / 2;
                    return job with { ExpectedDuration = median == 0 ? null : TimeSpan.FromSeconds(job.InputBytes / median) };
                }).ToArray();
                history = _history.ToArray(); recent = _recent.ToArray(); observed = _observed; dropped = _dropped;
            }
            DatabaseOptionsModel options = _session.Options;
            LsmTreeModel model = await _session.RunAsync(async (db, ct) =>
            {
                VersionDescription version = db.DescribeCurrentVersion(); EngineStats stats = db.GetStats();
                if (version.Files.Count > 1000000) { throw new IOException("The version exceeds the one million file display limit."); }
                if (Current?.SessionId != id) { _tombstones.Clear(); }
                var live = version.Files.ToDictionary(f => f.Number, f => f.Level);
                foreach (ulong number in _tombstones.Keys.Where(number => !live.ContainsKey(number)).ToArray()) { _tombstones.Remove(number); }
                foreach (FileDescription file in version.Files.Where(f => !_tombstones.ContainsKey(f.Number)).OrderBy(f => f.Level).Take(32))
                {
                    try { await using SstInspection table = await db.OpenSstAsync(file.Number, ct: ct); _tombstones[file.Number] = table.Properties.Entries == 0 ? 0 : table.Properties.Tombstones / (double)table.Properties.Entries; }
                    catch (Exception error) when (error is ArgumentOutOfRangeException or IOException or StratumException) { _tombstones[file.Number] = double.NaN; }
                }
                lock (_gate)
                {
                    if (id != _identity) { throw new SessionClosedException(); }
                    var immutableWals = version.LiveWalNumbers.Where(n => n != version.LiveWalNumbers.Max()).ToHashSet();
                    _immutableWals.IntersectWith(immutableWals); _immutableWals.UnionWith(immutableWals);
                    foreach (LsmJobSource job in _jobs.Values.OrderBy(j => j.StartedAt).ToArray())
                    {
                        if (job.StartedAt > stats.CapturedAt) { continue; }
                        ulong? wal = _flushWals.TryGetValue(job.JobId, out ulong matchedWal) ? matchedWal : Current?.Jobs.FirstOrDefault(j => j.JobId == job.JobId)?.InputWalNumber;
                        if (job.Kind == EngineJobKind.Flush && wal is null)
                        {
                            wal = immutableWals.Where(n => !_flushWals.ContainsValue(n)).Order().Select(n => (ulong?)n).FirstOrDefault();
                            if (wal is { } number) { _flushWals[job.JobId] = number; }
                        }
                        bool finished = job.Kind == EngineJobKind.Compaction
                            ? job.InputFileNumbers.Count == 0 || !InputsAtBeginLevels(job, live)
                            : stats.ImmutableCount == 0 || (wal is not null && !immutableWals.Contains(wal.Value));
                        if (!finished) { continue; }
                        _jobs.Remove(job.JobId); _flushWals.Remove(job.JobId);
                    }
                    // Install precedes end-event dispatch. Missing inputs retire the visual job,
                    // but only an event gap is evidence that its end may have been dropped.
                    if (_dropped > _reconciledDropped)
                    {
                        for (int i = 0; i < _history.Count; i++)
                        {
                            if (_history[i].JobId is { } jobId && !_jobs.ContainsKey(jobId) && _history[i].End is null)
                            { _history[i] = _history[i] with { End = stats.CapturedAt }; }
                        }
                    }
                    _reconciledDropped = _dropped;
                    if (stats.CurrentStall == StallState.Normal)
                    {
                        for (int i = 0; i < _history.Count; i++) { if (_history[i].JobId is null && _history[i].End is null) { _history[i] = _history[i] with { End = stats.CapturedAt }; } }
                    }
                    jobs = jobs.Where(j => _jobs.ContainsKey(j.JobId)).ToArray(); history = _history.ToArray();
                }
                ulong active = version.LiveWalNumbers.Count == 0 ? 0 : version.LiveWalNumbers.Max();
                return LsmTreeModel.Create(new(id, version.Id, stats.VisibleSequence, stats.CapturedAt,
                    new(options.TargetFileBytes, options.Level1Bytes, options.LevelSizeMultiplier, options.L0CompactionTrigger),
                    version.Files.Select(f => new LsmFileSource(f.Number, f.Level, f.SizeBytes, f.SmallestKey.ToArray(), f.LargestKey.ToArray(), f.SmallestSequence, f.LargestSequence, _tombstones.TryGetValue(f.Number, out double ratio) && double.IsFinite(ratio) ? ratio : null)).ToArray(),
                    new(active, stats.ActiveMemTableBytes, options.MemTableBytes, version.LiveWalNumbers.Where(n => n != active).Order().ToArray(), stats.ImmutableMemTableBytes, options.MaxImmutableMemTables, stats.CurrentStall, options.L0SlowdownTrigger, options.L0StopTrigger), jobs));
            }, cancellationToken).ConfigureAwait(false);
            await _dispatcher.InvokeAsync(() =>
            {
                if (_disposed || id != _session.SessionId) { return; }
                LastError = null;
                if (IsLive || Current is null) { Current = model; }
                History = history; RecentEvents = recent; EventsObserved = observed; EventsDropped = dropped;
                Changed?.Invoke(this, EventArgs.Empty);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return; }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception error) { LastError = error.Message; System.Diagnostics.Trace.TraceError(error.ToString()); try { await _dispatcher.InvokeAsync(() => Changed?.Invoke(this, EventArgs.Empty)); } catch (Exception subscriberError) { System.Diagnostics.Trace.TraceError(subscriberError.ToString()); } }
        finally { _refresh.Release(); }
    }
    public void Dispose()
    {
        if (_disposed) { return; }
        _disposed = true; _session.StatusChanged -= SessionChanged; _events.Received -= Received; _stop.Cancel();
        _ = _polling.ContinueWith(_ => _stop.Dispose(), TaskScheduler.Default);
    }
}
