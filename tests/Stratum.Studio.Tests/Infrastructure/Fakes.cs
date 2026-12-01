using Stratum.Studio.Services.Engine;
using Stratum.Studio.Services.Sessions;
using Stratum.Studio.Services.Threading;

namespace Stratum.Studio.Tests.Infrastructure;

/// <summary>Runs dispatched work inline; used where tests already run on the UI thread.</summary>
internal sealed class InlineUiDispatcher : IUiDispatcher
{
    public bool CheckAccess() => true;

    public void Post(Action action) => action();

    public Task InvokeAsync(Action action)
    {
        action();
        return Task.CompletedTask;
    }
}

/// <summary>Session double whose status is driven by the test.</summary>
internal sealed class FakeDatabaseSession : IDatabaseSession
{
    private long _nextSessionId = 1;

    public SessionStatus Status { get; private set; } = SessionStatus.Initial;

    public DatabaseOptionsModel Options { get; private set; } = DatabaseOptionsModel.Default;

    public event EventHandler? StatusChanged;

    public int CloseCalls { get; private set; }

    public void SetStatus(SessionStatus status)
    {
        Status = status;
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    public SessionInfo OpenSession(string name, string directoryPath, bool readOnly = false, string label = "default")
    {
        SessionInfo info = new(_nextSessionId++, name, directoryPath, readOnly, label, DateTimeOffset.UnixEpoch);
        SetStatus(Status with { State = SessionState.Open, Session = info, LastFailure = null });
        return info;
    }

    public Task<DirectoryProbe> ProbeAsync(string directoryPath, CancellationToken cancellationToken = default) =>
        Task.FromResult(new DirectoryProbe(directoryPath, DirectoryProbeKind.Missing, null, null, null, 0, 0, [], 0));

    public IReadOnlyList<OptionIssue> Validate(DatabaseOptionsModel options) => [];

    public Task<OpenOutcome> OpenAsync(OpenRequest request, CancellationToken cancellationToken = default)
    {
        Options = request.Options;
        SessionInfo info = OpenSession(Path.GetFileName(request.DirectoryPath), request.DirectoryPath, request.Options.ReadOnly, request.Options.MetricsLabel);
        return Task.FromResult(new OpenOutcome(info, null));
    }

    public Task<CloseSummary?> CloseAsync(CancellationToken cancellationToken = default)
    {
        CloseCalls++;
        SessionInfo? session = Status.Session;
        if (session is null)
        {
            return Task.FromResult<CloseSummary?>(null);
        }

        CloseSummary summary = new(session.Name, session.DirectoryPath, true, 0, DateTimeOffset.UnixEpoch, null);
        SetStatus(new SessionStatus(SessionState.Closed, null, PendingWork.None, summary, null));
        return Task.FromResult<CloseSummary?>(summary);
    }
}

/// <summary>Engine monitor double whose sample is set by the test.</summary>
internal sealed class FakeEngineMonitor : IEngineMonitor
{
    public EngineStatus? Current { get; private set; }

    public event EventHandler? StatusChanged;

    public void Publish(EngineStatus? status)
    {
        Current = status;
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    public Task RefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
}

/// <summary>In-memory recent database list.</summary>
internal sealed class FakeRecentDatabaseStore : IRecentDatabaseStore
{
    private readonly List<RecentDatabase> _items = [];

    public IReadOnlyList<RecentDatabase> Items => _items;

    public event EventHandler? Changed;

    public int LoadCalls { get; private set; }

    public Task LoadAsync(CancellationToken cancellationToken = default)
    {
        LoadCalls++;
        return Task.CompletedTask;
    }

    public Task RecordAsync(RecentDatabase entry, CancellationToken cancellationToken = default)
    {
        _items.RemoveAll(item => item.DirectoryPath == entry.DirectoryPath);
        _items.Insert(0, entry);
        Changed?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }

    public Task RemoveAsync(string directoryPath, CancellationToken cancellationToken = default)
    {
        _items.RemoveAll(item => item.DirectoryPath == directoryPath);
        Changed?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }
}
