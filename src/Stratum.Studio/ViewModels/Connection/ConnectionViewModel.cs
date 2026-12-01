using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Stratum.Studio.Controls;
using Stratum.Studio.Services.Formatting;
using Stratum.Studio.Services.Navigation;
using Stratum.Studio.Services.Sessions;
using Stratum.Studio.Services.Ui;
using Stratum.Studio.ViewModels.Shell;

namespace Stratum.Studio.ViewModels.Connection;

internal sealed record RecentDatabaseItemViewModel(RecentDatabase Model, string Name, string DirectoryPath, string SizeText, string LastUsedText, BadgeViewModel State);

internal sealed partial class ConnectionViewModel : PageViewModel, IDisposable
{
    private readonly IDatabaseSession _session;
    private readonly IRecentDatabaseStore _recent;
    private readonly IFolderPicker _folders;
    private readonly TimeProvider _time;
    private CancellationTokenSource? _probeCancellation;
    private long _probeId;
    private long _optionsSessionId;
    public Task ProbeTask { get; private set; } = Task.CompletedTask;
    private bool _disposed;
    public ObservableCollection<RecentDatabaseItemViewModel> RecentDatabases { get; } = [];
    public OptionsEditorViewModel Options { get; }
    public PendingWorkInteraction PendingWork => PendingWorkInteraction.For(_session);
    [ObservableProperty] public partial RecentDatabaseItemViewModel? SelectedRecent { get; set; }
    [ObservableProperty] public partial OpenMode Mode { get; set; }
    [ObservableProperty] public partial string DirectoryPath { get; set; } = string.Empty;
    [ObservableProperty] public partial bool IsProbing { get; private set; }
    [ObservableProperty] public partial DirectoryProbe? Probe { get; private set; }
    [ObservableProperty] public partial string ProbeSummary { get; private set; } = string.Empty;
    [ObservableProperty] public partial string WalSummary { get; private set; } = string.Empty;
    [ObservableProperty] public partial BadgeViewModel? ProbeBadge { get; private set; }
    [ObservableProperty] public partial SessionState SessionState { get; private set; }
    [ObservableProperty] public partial string? ClosingText { get; private set; }
    [ObservableProperty] public partial string? ErrorMessage { get; private set; }
    [ObservableProperty] public partial bool IsBusy { get; private set; }
    public string RecentCaption { get; } = "stored for this user only";

    public ConnectionViewModel(IDatabaseSession session, IRecentDatabaseStore recent, IFolderPicker folders, TimeProvider time) : base(PageKey.Connection)
    {
        _session = session; _recent = recent; _folders = folders; _time = time;
        Options = new(session);
        Options.Changed += OptionsChanged;
        session.StatusChanged += SessionChanged;
        recent.Changed += RecentChanged;
        SessionChanged(this, EventArgs.Empty);
        RecentChanged(this, EventArgs.Empty);
    }
    partial void OnSelectedRecentChanged(RecentDatabaseItemViewModel? value)
    {
        if (value is not null) { Mode = OpenMode.OpenExisting; DirectoryPath = value.DirectoryPath; }
    }
    partial void OnModeChanged(OpenMode value) { Options.SetContext(value, Probe?.PrefixExtractorName); ErrorMessage = null; NotifyCommands(); }
    partial void OnDirectoryPathChanged(string value)
    {
        if (_disposed) { return; }
        ErrorMessage = null;
        CancellationTokenSource next = new();
        CancellationToken token = next.Token;
        CancelProbe(next);
        long id = ++_probeId;
        ProbeTask = ProbePathAsync(value, id, token);
        NotifyCommands();
    }
    private async Task ProbePathAsync(string path, long id, CancellationToken token)
    {
        try
        {
            IsProbing = true;
            await Task.Delay(TimeSpan.FromMilliseconds(300), _time, token);
            DirectoryProbe probe = await _session.ProbeAsync(path, token);
            if (_disposed || id != _probeId) { return; }
            Probe = probe;
            ProbeSummary = probe.Kind == DirectoryProbeKind.Database ? $"CURRENT \u2192 {probe.ManifestFileName} \u00b7 comparer {probe.ComparerName} \u00b7 {DisplayFormat.Count(probe.TableFileCount)} tables \u00b7 {DisplayFormat.Bytes(probe.TableBytes)}" : probe.Kind.ToString();
            WalSummary = probe.WalFileNames.Count == 0 ? "No WAL to replay" : $"WAL to replay {string.Join(", ", probe.WalFileNames)} \u00b7 {DisplayFormat.Bytes(probe.WalBytes)}";
            ProbeBadge = probe.Kind switch
            {
                DirectoryProbeKind.Database => new("Database found", BadgeKind.Valid),
                DirectoryProbeKind.NotADatabase => new("Not a database", BadgeKind.Slowdown),
                DirectoryProbeKind.Empty => new("Empty directory", BadgeKind.Neutral),
                _ => new("Directory does not exist", BadgeKind.Neutral),
            };
            Options.SetContext(Mode, probe.PrefixExtractorName);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or DatabaseOperationException)
        {
            if (id == _probeId && !_disposed) { ErrorMessage = error.Message; }
        }
        finally { if (id == _probeId && !_disposed) { IsProbing = false; } }
    }
    private void OptionsChanged(object? sender, EventArgs args) { ErrorMessage = null; NotifyCommands(); }
    private void SessionChanged(object? sender, EventArgs args)
    {
        SessionState = _session.Status.State;
        if (_session.Status.IsOpen && _session.Status.Session is { } session && session.SessionId != _optionsSessionId)
        {
            _optionsSessionId = session.SessionId;
            Options.Load(_session.Options);
        }
        PendingWork work = _session.Status.ClosingWork;
        ClosingText = SessionState == SessionState.Closing ? $"Draining {work.WriteRequests} pending writes \u00b7 {work.ImmutableMemTables} immutable MemTable" : null;
        ErrorMessage = _session.Status.LastFailure?.Message ?? (_session as DatabaseSession)?.Notice;
        NotifyCommands();
    }
    private void RecentChanged(object? sender, EventArgs args)
    {
        ErrorMessage = (_recent as RecentDatabaseStore)?.LoadError ?? ErrorMessage;
        RecentDatabases.Clear();
        foreach (RecentDatabase entry in _recent.Items)
        {
            BadgeViewModel state = entry.State switch
            {
                RecentDatabaseState.ClosedCleanly => new("Closed cleanly", BadgeKind.Valid),
                RecentDatabaseState.NotClosedCleanly => new("Unclean shutdown, WAL replay on open", BadgeKind.Slowdown),
                RecentDatabaseState.LockedByAnotherProcess => new("Locked by another process", BadgeKind.Stopped),
                RecentDatabaseState.OpenedReadOnly => new("Read-only", BadgeKind.Neutral),
                _ => new("Open failed", BadgeKind.Corruption),
            };
            DateTimeOffset local = TimeZoneInfo.ConvertTime(entry.LastUsedAt, _time.LocalTimeZone);
            int days = (_time.GetLocalNow().Date - local.Date).Days;
            string used = days switch { 0 => "today " + local.ToString("HH:mm", CultureInfo.InvariantCulture), 1 => "yesterday " + local.ToString("HH:mm", CultureInfo.InvariantCulture), _ => local.ToString("dd MMM HH:mm", CultureInfo.InvariantCulture) };
            RecentDatabases.Add(new(entry, entry.Name, entry.DirectoryPath, entry.SizeBytes is { } size ? DisplayFormat.Bytes(size) : "unknown", used, state));
        }
    }
    private bool CanOpen() => !IsBusy && !string.IsNullOrWhiteSpace(DirectoryPath) && Options.InvalidCount == 0 && SessionState is SessionState.Closed or SessionState.Open;
    private bool CanClose() => !IsBusy && SessionState == SessionState.Open;
    [RelayCommand] private void DismissError() { (_session as DatabaseSession)?.DismissNotice(); ErrorMessage = null; }
    private void NotifyCommands() { OpenCommand.NotifyCanExecuteChanged(); OpenReadOnlyCommand.NotifyCanExecuteChanged(); CloseCommand.NotifyCanExecuteChanged(); }
    [RelayCommand] private async Task BrowseAsync(CancellationToken cancellationToken) => await ExecuteAsync(async () => { string? path = await _folders.PickFolderAsync("Select database directory", cancellationToken); if (path is not null) { DirectoryPath = path; } });
    [RelayCommand(CanExecute = nameof(CanOpen))] private Task OpenAsync(CancellationToken cancellationToken) => OpenCoreAsync(false, cancellationToken);
    [RelayCommand(CanExecute = nameof(CanOpen))] private Task OpenReadOnlyAsync(CancellationToken cancellationToken) => OpenCoreAsync(true, cancellationToken);
    private Task OpenCoreAsync(bool readOnly, CancellationToken token) => ExecuteAsync(async () =>
    {
        if (Options.TryBuild() is not { } options || !await PendingWork.ConfirmAsync(token)) { return; }
        OpenOutcome result = await _session.OpenAsync(new(DirectoryPath, readOnly ? OpenMode.OpenExisting : Mode, options with { ReadOnly = readOnly || options.ReadOnly }), token);
        ErrorMessage = result.Failure?.Message ?? (_session as DatabaseSession)?.Notice;
    });
    [RelayCommand(CanExecute = nameof(CanClose))] private Task CloseAsync(CancellationToken cancellationToken) => ExecuteAsync(async () => { if (!await PendingWork.ConfirmAsync(cancellationToken)) { return; } CloseSummary? summary = await _session.CloseAsync(cancellationToken); ErrorMessage = summary?.Error ?? (_session as DatabaseSession)?.Notice; });
    [RelayCommand] private Task RemoveRecentAsync(RecentDatabaseItemViewModel? item, CancellationToken cancellationToken) => ExecuteAsync(async () => { if (item is not null) { await _recent.RemoveAsync(item.DirectoryPath, cancellationToken); } });
    private async Task ExecuteAsync(Func<Task> action)
    {
        IsBusy = true; ErrorMessage = null; NotifyCommands();
        try { await action(); }
        catch (Exception error) when (error is IOException or InvalidOperationException or OperationCanceledException or UnauthorizedAccessException) { ErrorMessage = error.Message; }
        finally { IsBusy = false; NotifyCommands(); }
    }
    public override Task OnNavigatedToAsync(object? parameter, CancellationToken cancellationToken = default)
    {
        if (parameter is string path) { Mode = OpenMode.OpenExisting; DirectoryPath = path; }
        return Task.CompletedTask;
    }
    public void Dispose()
    {
        if (_disposed) { return; }
        _disposed = true; ++_probeId; CancelProbe(null);
        _session.StatusChanged -= SessionChanged; _recent.Changed -= RecentChanged; Options.Changed -= OptionsChanged;
    }
    private void CancelProbe(CancellationTokenSource? replacement)
    {
        CancellationTokenSource? previous = Interlocked.Exchange(ref _probeCancellation, replacement);
        if (previous is null) { return; }
        try { previous.Cancel(); }
        finally { previous.Dispose(); }
    }
}
