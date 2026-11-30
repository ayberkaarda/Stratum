using Stratum.Studio.Services.Sessions;
using Stratum.Studio.Services.Threading;

namespace Stratum.Studio.Services.Engine;

internal sealed class EngineMonitor : IEngineMonitor, IDisposable
{
    private readonly DatabaseSession _session;
    private readonly EngineEventHub _events;
    private readonly IUiDispatcher _dispatcher;
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationToken _token;
    private readonly Task _polling;
    private bool _disposed;
    private Task? _refresh;
    private bool _refreshRequested;
    private readonly TimeProvider _time;
    private int _eventRefreshPending;
    public EngineStatus? Current { get; private set; }
    public event EventHandler? StatusChanged;

    public EngineMonitor(DatabaseSession session, EngineEventHub events, IUiDispatcher dispatcher, TimeProvider time)
    {
        _time = time;
        _session = session;
        _events = events;
        _dispatcher = dispatcher;
        _token = _stop.Token;
        session.StatusChanged += SessionChanged;
        events.Received += EventReceived;
        _polling = Task.Run(async () =>
        {
            using PeriodicTimer timer = new(TimeSpan.FromSeconds(1), time);
            try
            {
                while (await timer.WaitForNextTickAsync(_token).ConfigureAwait(false))
                {
                    Task? refresh = null;
                    await _dispatcher.InvokeAsync(() => refresh = RefreshAsync(_token)).ConfigureAwait(false);
                    await refresh!.ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { return; }
        });
    }

    private void SessionChanged(object? sender, EventArgs args)
    {
        if (!_session.Status.IsOpen) { Current = null; StatusChanged?.Invoke(this, EventArgs.Empty); }
        else { _dispatcher.Post(() => RefreshAsync(_token).ContinueWith(ObserveFailure, TaskScheduler.Default)); }
    }
    private void ObserveFailure(Task task)
    {
        if (task.Exception is { } error)
        {
            _dispatcher.Post(() => { if (Current is { } status) { Current = status with { LastBackgroundError = error.GetBaseException().Message }; StatusChanged?.Invoke(this, EventArgs.Empty); } });
        }
    }
    private void EventReceived(EngineEvent value)
    {
        if (value.Job is not null && !_disposed && Interlocked.Exchange(ref _eventRefreshPending, 1) == 0)
        {
            _dispatcher.Post(() => RefreshEventsAsync().ContinueWith(ObserveFailure, TaskScheduler.Default));
        }
    }

    private async Task RefreshEventsAsync()
    {
        try { await Task.Delay(TimeSpan.FromMilliseconds(100), _time, _token); await RefreshAsync(_token); }
        catch (OperationCanceledException) when (_token.IsCancellationRequested) { }
        finally { Interlocked.Exchange(ref _eventRefreshPending, 0); }
    }

    public Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        _refreshRequested = true;
        if (_refresh is { IsCompleted: false }) { return _refresh.WaitAsync(cancellationToken); }
        _refresh = RefreshLoopAsync(_token);
        return _refresh.WaitAsync(cancellationToken);
    }

    private async Task RefreshLoopAsync(CancellationToken cancellationToken)
    {
        do { _refreshRequested = false; await RefreshCoreAsync(cancellationToken); }
        while (_refreshRequested && !_disposed && !cancellationToken.IsCancellationRequested);
    }

    private async Task RefreshCoreAsync(CancellationToken cancellationToken)
    {
        long id = _session.SessionId;
        if (id == 0 || _disposed) { return; }
        DatabaseOptionsModel options = _session.Options;
        try
        {
            EngineStatus sample = await _session.RunAsync((database, _) =>
            {
                EngineStats stats = database.GetStats();
                return new EngineStatus(id, stats.CapturedAt, database.DescribeCurrentVersion().Id, stats.VisibleSequence,
                    stats.CurrentStall, stats.IsFaulted, stats.LastBackgroundError, stats.ActiveMemTableBytes, options.MemTableBytes,
                    stats.ImmutableCount, options.MaxImmutableMemTables, stats.L0FileCount, options.L0SlowdownTrigger, options.L0StopTrigger,
                    (long)(stats.Metrics.FirstOrDefault(metric => metric.Name == "stratum.compaction.pending.bytes")?.Value ?? 0),
                    stats.SnapshotCount, stats.PinnedVersionCount, stats.PendingWriteRequests, stats.PendingWriteBytes, _events.Observed, _events.Dropped, _events.Jobs);
            }, cancellationToken);
            await _dispatcher.InvokeAsync(() =>
            {
                if (!_disposed && id == _session.SessionId) { Current = sample; StatusChanged?.Invoke(this, EventArgs.Empty); }
            });
        }
        catch (SessionClosedException) { return; }
        catch (OperationCanceledException) when (_disposed || id != _session.SessionId) { return; }
        catch (StratumException error) when (error.Code == StratumErrorCode.Disposed) { return; }
        catch (Exception error) when (error is StratumException or IOException)
        {
            await _dispatcher.InvokeAsync(() =>
            {
                if (!_disposed && id == _session.SessionId && Current is { } status)
                {
                    Current = status with { LastBackgroundError = error.Message };
                    StatusChanged?.Invoke(this, EventArgs.Empty);
                }
            });
        }
    }

    public void Dispose()
    {
        if (_disposed) { return; }
        _disposed = true;
        _session.StatusChanged -= SessionChanged;
        _events.Received -= EventReceived;
        _stop.Cancel();
        _polling.ContinueWith(_ => _stop.Dispose(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}
