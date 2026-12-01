using Stratum.Studio.Services.Engine;
using Stratum.Studio.Services.Threading;

namespace Stratum.Studio.Services.Sessions;

internal sealed class DatabaseSession(IUiDispatcher dispatcher, IRecentDatabaseStore recent, EngineEventHub events, TimeProvider time) : IDatabaseSession, IDatabaseAccess, IAsyncDisposable
{
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly object _gate = new();
    private readonly List<IAsyncDisposable> _resources = [];
    private StratumDb? _database;
    private CancellationTokenSource _workCancellation = new();
    private long _nextId;
    private int _disposed;
    public SessionStatus Status { get; private set; } = SessionStatus.Initial;
    public long SessionId => Status.IsOpen ? Status.Session!.SessionId : 0;
    public bool IsReadOnly => Status.Session?.IsReadOnly ?? false;
    public DatabaseOptionsModel Options { get; private set; } = DatabaseOptionsModel.Default;
    public string? Notice { get; private set; }
    public event EventHandler? StatusChanged;
    public void DismissNotice() { Notice = null; StatusChanged?.Invoke(this, EventArgs.Empty); }

    public IReadOnlyList<OptionIssue> Validate(DatabaseOptionsModel options) => DatabaseOptions.Validate(options);
    private Task PublishAsync(SessionStatus status) => dispatcher.InvokeAsync(() => { Status = status; StatusChanged?.Invoke(this, EventArgs.Empty); });

    public async Task<OpenOutcome> OpenAsync(OpenRequest request, CancellationToken cancellationToken = default)
    {
        await _lifecycle.WaitAsync(CancellationToken.None);
        try
        {
            Notice = null;
            await CloseCoreAsync(cancellationToken);
            Notice = null;
            await PublishAsync(Status with { State = SessionState.Opening, LastFailure = null });
            StratumDb? opened = null;
            bool existed = false;
            try
            {
                IReadOnlyList<OptionIssue> issues = Validate(request.Options);
                if (issues.Count != 0) { throw new ArgumentException(string.Join("; ", issues.Select(issue => $"{issue.OptionName}: {issue.Message}"))); }
                events.Reset();
                opened = await Task.Run(async () =>
                {
                    existed = File.Exists(Path.Combine(request.DirectoryPath, "CURRENT"));
                    return await StratumDb.OpenAsync(request.DirectoryPath, DatabaseOptions.ToEngine(request.Options, request.Mode, events), cancellationToken).ConfigureAwait(false);
                }, cancellationToken);
                SessionInfo info = new(_nextId + 1, Path.GetFileName(Path.TrimEndingDirectorySeparator(request.DirectoryPath)), Path.GetFullPath(request.DirectoryPath), request.Options.ReadOnly, request.Options.MetricsLabel, time.GetUtcNow());
                await RecordRecentAsync(new(info.DirectoryPath, info.Name, time.GetUtcNow(), null, RecentDatabaseState.NotClosedCleanly));
                await dispatcher.InvokeAsync(() =>
                {
                    CancellationTokenSource previous;
                    lock (_gate)
                    {
                        previous = Interlocked.Exchange(ref _workCancellation, new());
                        _database = opened;
                    }
                    try { previous.Cancel(); }
                    finally { previous.Dispose(); }
                    Options = request.Options;
                    _nextId = info.SessionId;
                });
                await PublishAsync(new(SessionState.Open, info, PendingWork.None, Status.LastClose, null));
                return new(info, null);
            }
            catch (Exception error)
            {
                string message = error.Message;
                if (opened is not null)
                {
                    try { await Task.Run(async () => await opened.DisposeAsync().ConfigureAwait(false), CancellationToken.None); }
                    catch (Exception cleanupError) { message += "; " + cleanupError.Message; }
                    lock (_gate) { _database = null; }
                }
                OpenFailureKind kind = error switch
                {
                    StratumException { Code: StratumErrorCode.Locked } => OpenFailureKind.Locked,
                    StratumException { Code: StratumErrorCode.IdentityMismatch } => OpenFailureKind.IdentityMismatch,
                    StratumException { Code: StratumErrorCode.Corruption } => OpenFailureKind.Corruption,
                    OperationCanceledException => OpenFailureKind.Canceled,
                    ArgumentException => OpenFailureKind.InvalidOptions,
                    _ when opened is null && request.Mode == OpenMode.OpenExisting && !existed => OpenFailureKind.NotFound,
                    _ when opened is null && request.Mode == OpenMode.CreateNew && existed => OpenFailureKind.AlreadyExists,
                    _ => OpenFailureKind.Io,
                };
                OpenFailure failure = new(kind, request.DirectoryPath, message);
                await PublishAsync(new(SessionState.Closed, null, PendingWork.None, Status.LastClose, failure));
                return new(null, failure);
            }
        }
        finally { _lifecycle.Release(); }
    }

    public async Task<CloseSummary?> CloseAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycle.WaitAsync(cancellationToken);
        try { Notice = null; return await CloseCoreAsync(cancellationToken); }
        finally { _lifecycle.Release(); }
    }

    private async Task<CloseSummary?> CloseCoreAsync(CancellationToken cancellationToken)
    {
        if (_database is not { } database || Status.Session is not { } info) { return null; }
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(5), time);
        using var drain = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        using CancellationTokenRegistration cancelWork = drain.Token.Register(() => _workCancellation.Cancel());
        await PublishAsync(Status with { State = SessionState.Closing });
        List<string> errors = [];
        IAsyncDisposable[] resources;
        lock (_gate) { resources = _resources.ToArray(); _resources.Clear(); }
        foreach (IAsyncDisposable resource in resources.Reverse())
        {
            try { await resource.DisposeAsync(); }
            catch (Exception error) { errors.Add(error.Message); }
        }
        EngineStats first = await Task.Run(database.GetStats);
        await PublishAsync(Status with { ClosingWork = new(first.PendingWriteRequests, first.PendingWriteBytes, first.ImmutableCount, events.Jobs.Count) });
        EngineStats latest = first;
        try
        {
            while (latest.PendingWriteRequests > 0 && !latest.IsFaulted)
            {

                await Task.Delay(TimeSpan.FromMilliseconds(100), time, drain.Token);
                latest = await Task.Run(database.GetStats);
                PendingWork work = new(latest.PendingWriteRequests, latest.PendingWriteBytes, latest.ImmutableCount, events.Jobs.Count);
                if (work != Status.ClosingWork) { await PublishAsync(Status with { ClosingWork = work }); }
            }
        }
        catch (OperationCanceledException) { Notice = "Close drain timed out or was canceled; background work is being canceled and the database is disposing safely."; }
        if (drain.IsCancellationRequested) { Notice = "Close drain timed out or was canceled; background work was canceled and the database is disposing safely."; }
        _workCancellation.Cancel();
        if (Notice is null && events.Jobs.Count > 0) { Notice = "Background work was canceled during close."; }
        try { await Task.Run(async () => await database.DisposeAsync().ConfigureAwait(false), CancellationToken.None); }
        catch (Exception error) { errors.Add(error.Message); }
        lock (_gate) { _database = null; }
        CloseSummary summary = new(info.Name, info.DirectoryPath, errors.Count == 0, first.PendingWriteRequests, time.GetUtcNow(), errors.Count == 0 ? null : string.Join("; ", errors));
        await PublishAsync(new(SessionState.Closed, null, PendingWork.None, summary, null));
        await RecordRecentAsync(new(info.DirectoryPath, info.Name, time.GetUtcNow(), null,
            info.IsReadOnly ? RecentDatabaseState.OpenedReadOnly : summary.Clean ? RecentDatabaseState.ClosedCleanly : RecentDatabaseState.NotClosedCleanly));
        return summary;
    }

    private async Task RecordRecentAsync(RecentDatabase entry)
    {
        try
        {
            long size = await Task.Run(() => new DirectoryInfo(entry.DirectoryPath).EnumerateFiles().Sum(file => file.Length));
            await recent.RecordAsync(entry with { SizeBytes = size }, CancellationToken.None);
        }
        catch (Exception error) { Notice = "Recent databases could not be saved: " + error.Message; }
        if (recent is RecentDatabaseStore { LoadError: { } errorMessage }) { Notice = errorMessage; }
        await dispatcher.InvokeAsync(() => StatusChanged?.Invoke(this, EventArgs.Empty));
    }
    public Task<T> RunAsync<T>(Func<StratumDb, CancellationToken, T> work, CancellationToken cancellationToken = default)
    {
        long id = SessionId;
        CancellationToken lifetime = WorkToken;
        return Task.Run(() =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime);
            linked.Token.ThrowIfCancellationRequested();
            StratumDb database;
            lock (_gate) { database = id != 0 && SessionId == id && _database is { } current ? current : throw new SessionClosedException(); }
            return work(database, linked.Token);
        }, cancellationToken);
    }

    public Task<T> RunAsync<T>(Func<StratumDb, CancellationToken, ValueTask<T>> work, CancellationToken cancellationToken = default)
    {
        long id = SessionId;
        CancellationToken lifetime = WorkToken;
        return Task.Run(async () =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime);
            linked.Token.ThrowIfCancellationRequested();
            StratumDb database;
            lock (_gate) { database = id != 0 && SessionId == id && _database is { } current ? current : throw new SessionClosedException(); }
            return await work(database, linked.Token).ConfigureAwait(false);
        }, cancellationToken);
    }

    public void Register(IAsyncDisposable resource)
    {
        lock (_gate) { if (SessionId == 0) { throw new SessionClosedException(); } _resources.Add(resource); }
    }
    public void Unregister(IAsyncDisposable resource) { lock (_gate) { _resources.Remove(resource); } }
    private CancellationToken WorkToken
    {
        get
        {
            lock (_gate) { return Volatile.Read(ref _disposed) != 0 ? new CancellationToken(true) : _workCancellation.Token; }
        }
    }
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) { return; }
        try { await CloseAsync(); }
        finally
        {
            lock (_gate)
            {
                try { _workCancellation.Cancel(); }
                finally { _workCancellation.Dispose(); }
            }
            _lifecycle.Dispose();
        }
    }

    public Task<DirectoryProbe> ProbeAsync(string directoryPath, CancellationToken cancellationToken = default) => Task.Run(async () =>
    {
        try
        {
            if (!Directory.Exists(directoryPath)) { return new DirectoryProbe(directoryPath, DirectoryProbeKind.Missing, null, null, null, 0, 0, [], 0); }
            FileInfo[] files = new DirectoryInfo(directoryPath).GetFiles();
            FileInfo[] tables = files.Where(file => file.Extension == ".sst").ToArray();
            FileInfo[] logs = files.Where(file => file.Extension == ".log").ToArray();
            string? manifest = File.Exists(Path.Combine(directoryPath, "CURRENT")) ? (await File.ReadAllTextAsync(Path.Combine(directoryPath, "CURRENT"), cancellationToken).ConfigureAwait(false)).Trim() : null;
            string? comparer = null;
            string? prefix = null;
            if (manifest is not null)
            {
                await using LogInspection inspection = await StratumInspection.OpenManifestAsync(Path.Combine(directoryPath, manifest), ct: cancellationToken).ConfigureAwait(false);
                await foreach (InspectedLogRecord record in inspection.ReadRecordsAsync(cancellationToken).ConfigureAwait(false))
                {
                    comparer = record.VersionEdit?.ComparerName ?? comparer;
                    prefix = record.VersionEdit?.PrefixExtractorName ?? prefix;
                }
            }
            return new DirectoryProbe(directoryPath, manifest is not null ? DirectoryProbeKind.Database : files.Length == 0 ? DirectoryProbeKind.Empty : DirectoryProbeKind.NotADatabase,
                manifest, comparer, prefix, tables.Length, tables.Sum(file => file.Length), logs.Select(file => file.Name).ToArray(), logs.Sum(file => file.Length));
        }
        catch (StratumException error) { throw new DatabaseOperationException(error.Message, error); }
    }, cancellationToken);
}
