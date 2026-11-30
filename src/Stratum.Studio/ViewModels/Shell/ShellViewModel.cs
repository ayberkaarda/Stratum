using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Stratum.Studio.Controls;
using Stratum.Studio.Services.Engine;
using Stratum.Studio.Services.Formatting;
using Stratum.Studio.Services.Navigation;
using Stratum.Studio.Services.Runtime;
using Stratum.Studio.Services.Sessions;
using Stratum.Studio.Services.Theming;

namespace Stratum.Studio.ViewModels.Shell;

/// <summary>
/// The main window: navigation pane, top bar with the database selector and engine state badges,
/// the current section, and the status bar. All state is projected from the session, the engine
/// monitor and the recent database list; the shell performs no engine work itself.
/// </summary>
internal sealed partial class ShellViewModel : ObservableObject, IDisposable
{
    private readonly INavigationService _navigation;
    private readonly IDatabaseSession _session;
    private readonly IEngineMonitor _monitor;
    private readonly IRecentDatabaseStore _recent;
    private readonly IThemeService _theme;
    private readonly IStudioInfo _info;
    private readonly List<NavigationItemViewModel> _items = [];
    private string? _commandNotice;
    private string? _dismissedNotice;
    private readonly Dictionary<string, DatabaseMenuEntry> _menuEntries = new(Services.Sessions.DatabasePath.Comparer);
    public PendingWorkInteraction PendingWork => PendingWorkInteraction.For(_session);
    [ObservableProperty] public partial string? Notice { get; private set; }

    /// <summary>Creates the shell.</summary>
    public ShellViewModel(
        INavigationService navigation,
        IDatabaseSession session,
        IEngineMonitor monitor,
        IRecentDatabaseStore recent,
        IThemeService theme,
        IStudioInfo info)
    {
        ArgumentNullException.ThrowIfNull(navigation);
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(monitor);
        ArgumentNullException.ThrowIfNull(recent);
        ArgumentNullException.ThrowIfNull(theme);
        ArgumentNullException.ThrowIfNull(info);
        _navigation = navigation;
        _session = session;
        _monitor = monitor;
        _recent = recent;
        _theme = theme;
        _info = info;

        List<NavigationGroupViewModel> groups = [];
        foreach (IGrouping<string, PageDescriptor> group in PageCatalog.All.GroupBy(static d => d.Group))
        {
            List<NavigationItemViewModel> items = [];
            foreach (PageDescriptor descriptor in group)
            {
                NavigationItemViewModel item = new(descriptor, navigation);
                items.Add(item);
                _items.Add(item);
            }

            groups.Add(new NavigationGroupViewModel(group.Key, items));
        }

        NavigationGroups = groups;

        _navigation.Navigated += OnNavigated;
        _navigation.AvailabilityChanged += OnAvailabilityChanged;
        _session.StatusChanged += OnSessionChanged;
        _monitor.StatusChanged += OnMonitorChanged;
        _recent.Changed += OnRecentChanged;
        _theme.Changed += OnThemeChanged;

        CurrentPage = navigation.CurrentPage;
        IsDarkTheme = theme.IsDark;
        Project();
    }

    /// <summary>Gets the navigation groups in display order.</summary>
    public IReadOnlyList<NavigationGroupViewModel> NavigationGroups { get; }

    /// <summary>Gets the current section view model.</summary>
    [ObservableProperty]
    public partial PageViewModel? CurrentPage { get; private set; }

    /// <summary>Gets a value indicating whether a session is open or closing.</summary>
    [ObservableProperty]
    public partial bool HasSession { get; private set; }

    /// <summary>Gets the database name shown in the selector.</summary>
    [ObservableProperty]
    public partial string DatabaseName { get; private set; } = string.Empty;

    /// <summary>Gets the database directory shown in the selector.</summary>
    [ObservableProperty]
    public partial string DatabasePath { get; private set; } = string.Empty;

    /// <summary>Gets the text shown instead of the selector while no session is open.</summary>
    [ObservableProperty]
    public partial string NoSessionText { get; private set; } = "No database open";

    /// <summary>Gets the session badge.</summary>
    [ObservableProperty]
    public partial BadgeViewModel? SessionBadge { get; private set; }

    /// <summary>Gets the write stall badge, or <see langword="null"/> before the first engine sample.</summary>
    [ObservableProperty]
    public partial BadgeViewModel? StallBadge { get; private set; }

    /// <summary>Gets the visible sequence, for example <c>seq 18,442,907</c>.</summary>
    [ObservableProperty]
    public partial string SequenceText { get; private set; } = string.Empty;

    /// <summary>Gets badges for the running flush and compaction jobs.</summary>
    public ObservableCollection<BadgeViewModel> JobBadges { get; } = [];

    /// <summary>Gets the database selector menu: recent databases and the connection section.</summary>
    public ObservableCollection<DatabaseMenuEntry> DatabaseMenu { get; } = [];

    /// <summary>Gets the status bar items.</summary>
    public ObservableCollection<StatusSegment> StatusSegments { get; } = [];

    /// <summary>Gets the right-aligned status bar text.</summary>
    [ObservableProperty]
    public partial string StatusTrailer { get; private set; } = string.Empty;

    /// <summary>Gets a value indicating whether the dark theme is in effect.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ThemeToggleText))]
    public partial bool IsDarkTheme { get; private set; }

    /// <summary>Gets the accessible label of the theme toggle.</summary>
    public string ThemeToggleText => IsDarkTheme ? "Switch to light theme" : "Switch to dark theme";

    /// <summary>
    /// Loads the recent database list and shows the first available section, the connection
    /// section when it is registered.
    /// </summary>
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await _recent.LoadAsync(cancellationToken);
        if (_navigation.CurrentPage is not null)
        {
            return;
        }

        foreach (PageDescriptor descriptor in PageCatalog.All)
        {
            if (_navigation.CanNavigate(descriptor.Key))
            {
                await _navigation.NavigateAsync(descriptor.Key, null, cancellationToken);
                return;
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _navigation.Navigated -= OnNavigated;
        _navigation.AvailabilityChanged -= OnAvailabilityChanged;
        _session.StatusChanged -= OnSessionChanged;
        _monitor.StatusChanged -= OnMonitorChanged;
        _recent.Changed -= OnRecentChanged;
        _theme.Changed -= OnThemeChanged;
    }

    [RelayCommand]
    private void ToggleTheme() => _theme.Apply(_theme.IsDark ? ThemeChoice.Light : ThemeChoice.Dark);

    [RelayCommand(CanExecute = nameof(CanCloseDatabase))]
    private async Task CloseDatabaseAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (!await PendingWork.ConfirmAsync(cancellationToken)) { return; }
            CloseSummary? summary = await _session.CloseAsync(cancellationToken);
            _commandNotice = summary?.Error;
        }
        catch (Exception error) { _commandNotice = error.Message; }
        finally { Project(); }
    }

    private bool CanCloseDatabase() => _session.Status.State == SessionState.Open;

    [RelayCommand]
    private void DismissNotice()
    {
        _dismissedNotice = Notice;
        _commandNotice = null;
        (_session as DatabaseSession)?.DismissNotice();
        (_navigation as NavigationService)?.DismissError();
        Project();
    }

    private void OnNavigated(object? sender, EventArgs e)
    {
        _commandNotice = null;
        CurrentPage = _navigation.CurrentPage;
        foreach (NavigationItemViewModel item in _items)
        {
            item.IsCurrent = CurrentPage is not null && item.Key == CurrentPage.Key;
        }
    }

    private void OnAvailabilityChanged(object? sender, EventArgs e)
    {
        Project();
        foreach (NavigationItemViewModel item in _items)
        {
            item.RefreshAvailability();
        }
    }

    private void OnSessionChanged(object? sender, EventArgs e)
    {
        _commandNotice = null;
        Project();
        CloseDatabaseCommand.NotifyCanExecuteChanged();
    }

    private void OnMonitorChanged(object? sender, EventArgs e) => Project();

    private void OnRecentChanged(object? sender, EventArgs e) => Project();

    private void OnThemeChanged(object? sender, EventArgs e) => IsDarkTheme = _theme.IsDark;

    private void Project()
    {
        SessionStatus status = _session.Status;
        SessionInfo? session = status.Session;
        EngineStatus? engine = session is null ? null : _monitor.Current;
        if (engine is not null && engine.SessionId != session!.SessionId)
        {
            engine = null;
        }

        string? noticeSource = (_session as DatabaseSession)?.Notice ?? (_navigation as NavigationService)?.ErrorMessage ?? (_recent as RecentDatabaseStore)?.LoadError ?? _commandNotice;
        if (noticeSource is null) { _dismissedNotice = null; }
        Notice = noticeSource == _dismissedNotice ? null : noticeSource;
        HasSession = session is not null;
        DatabaseName = session?.Name ?? string.Empty;
        DatabasePath = session?.DirectoryPath ?? string.Empty;
        NoSessionText = status.State == SessionState.Opening ? "Opening database\u2026" : "No database open";
        SessionBadge = CreateSessionBadge(status, engine);
        StallBadge = engine is null ? null : CreateStallBadge(engine.Stall);
        SequenceText = engine is null ? string.Empty : "seq " + DisplayFormat.Count(engine.VisibleSequence);

        ReplaceAll(JobBadges, CreateJobBadges(engine));
        ReplaceAll(DatabaseMenu, CreateDatabaseMenu(session));
        List<StatusSegment> segments = engine is null ? CreateIdleSegments(status) : CreateEngineSegments(engine);
        if (Notice is { } notice) { segments.Add(new("notice ", notice, string.Empty)); }
        ReplaceAll(StatusSegments, segments);
        StatusTrailer = session is null
            ? "Stratum.Engine " + _info.EngineVersion
            : "Stratum.Engine " + _info.EngineVersion + " \u00b7 label " + session.MetricsLabel;
    }

    private static BadgeViewModel? CreateSessionBadge(SessionStatus status, EngineStatus? engine)
    {
        switch (status.State)
        {
            case SessionState.Opening:
                return new BadgeViewModel("Opening", BadgeKind.Neutral);
            case SessionState.Closing:
                int pending = status.ClosingWork.WriteRequests;
                string text = pending == 0
                    ? "Closing"
                    : "Closing \u00b7 " + DisplayFormat.Count(pending) + (pending == 1 ? " pending write" : " pending writes");
                return new BadgeViewModel(text, BadgeKind.Neutral);
            case SessionState.Open when status.Session is not null:
                if (engine is { IsFaulted: true })
                {
                    return new BadgeViewModel("Background failure", BadgeKind.Corruption);
                }

                return status.Session.IsReadOnly
                    ? new BadgeViewModel("Open, read-only", BadgeKind.Neutral)
                    : new BadgeViewModel("Open, read-write", BadgeKind.Valid);
            default:
                return null;
        }
    }

    private static BadgeViewModel CreateStallBadge(StallState stall) => stall switch
    {
        StallState.Slowdown => new BadgeViewModel("Writes slowed", BadgeKind.Slowdown),
        StallState.Stopped => new BadgeViewModel("Writes stopped", BadgeKind.Stopped),
        _ => new BadgeViewModel("Writes normal", BadgeKind.Neutral),
    };

    private static List<BadgeViewModel> CreateJobBadges(EngineStatus? engine)
    {
        List<BadgeViewModel> badges = [];
        if (engine is null)
        {
            return badges;
        }

        foreach (RunningJob job in engine.RunningJobs.OrderBy(static j => j.JobId))
        {
            string id = "#" + job.JobId.ToString(CultureInfo.InvariantCulture);
            badges.Add(job.Kind == EngineJobKind.Flush
                ? new BadgeViewModel("Flush " + id, BadgeKind.Flush)
                : new BadgeViewModel(
                    string.Create(CultureInfo.InvariantCulture, $"Compaction {id} L{job.SourceLevel ?? job.TargetLevel - 1}\u2192L{job.TargetLevel}"),
                    BadgeKind.Compaction));
        }

        return badges;
    }

    private List<DatabaseMenuEntry> CreateDatabaseMenu(SessionInfo? session)
    {
        List<DatabaseMenuEntry> entries = [];
        foreach (RecentDatabase recent in _recent.Items)
        {
            if (session is not null && Services.Sessions.DatabasePath.Comparer.Equals(Services.Sessions.DatabasePath.Normalize(recent.DirectoryPath), Services.Sessions.DatabasePath.Normalize(session.DirectoryPath)))
            {
                continue;
            }

            string path = recent.DirectoryPath;
            if (!_menuEntries.TryGetValue(path, out DatabaseMenuEntry? entry))
            {
                entry = new DatabaseMenuEntry(recent.Name, path, new AsyncRelayCommand(ct => _navigation.NavigateAsync(PageKey.Connection, path, ct)));
                _menuEntries[path] = entry;
            }
            entry.Title = recent.Name;
            entries.Add(entry);
        }

        if (!_menuEntries.TryGetValue("Connection", out DatabaseMenuEntry? connection))
        {
            connection = new DatabaseMenuEntry("Open another database\u2026", "Connection", new AsyncRelayCommand(ct => _navigation.NavigateAsync(PageKey.Connection, null, ct)));
            _menuEntries["Connection"] = connection;
        }
        entries.Add(connection);
        return entries;
    }

    private List<StatusSegment> CreateIdleSegments(SessionStatus status)
    {
        List<StatusSegment> segments =
        [
            new(status.State == SessionState.Opening ? "opening" : "no session", string.Empty, string.Empty),
            new("recent ", DisplayFormat.Count(_recent.Items.Count), string.Empty),
        ];

        if (status.LastClose is { } close)
        {
            string drained = DisplayFormat.Count(close.DrainedWriteRequests);
            string outcome = close.Clean ? "clean" : "not clean";
            segments.Add(new StatusSegment(
                "last close ",
                close.Name,
                " \u00b7 " + outcome + " \u00b7 drained " + drained + (close.DrainedWriteRequests == 1 ? " pending write" : " pending writes")));
        }

        if (status.LastFailure is { } failure && status.State == SessionState.Closed)
        {
            segments.Add(new StatusSegment("last open failed ", Path.GetFileName(failure.DirectoryPath.TrimEnd('/', '\\')), " \u00b7 " + Describe(failure.Kind)));
        }

        return segments;
    }

    private static List<StatusSegment> CreateEngineSegments(EngineStatus engine)
    {
        (string memUsed, string memOfTotal) = DisplayFormat.BytesOf(engine.ActiveMemTableBytes, engine.MemTableBudgetBytes);
        return
        [
            new("version ", engine.VersionId.ToString(CultureInfo.InvariantCulture), string.Empty),
            new("visible seq ", DisplayFormat.Count(engine.VisibleSequence), string.Empty),
            new("memtable ", memUsed, memOfTotal),
            new("immutable ", DisplayFormat.Count(engine.ImmutableCount), "/" + DisplayFormat.Count(engine.MaxImmutableCount)),
            new("L0 ", DisplayFormat.Count(engine.L0FileCount), engine.L0FileCount == 1 ? " file" : " files"),
            new("pending compaction ", DisplayFormat.Bytes(engine.PendingCompactionBytes), string.Empty),
            new("snapshots ", DisplayFormat.Count(engine.SnapshotCount), string.Empty),
            new("events ", DisplayFormat.Count(engine.EventsObserved), " \u00b7 " + DisplayFormat.Count(engine.EventsDropped) + " dropped"),
        ];
    }

    private static string Describe(OpenFailureKind kind) => kind switch
    {
        OpenFailureKind.Locked => "locked by another process",
        OpenFailureKind.NotFound => "no database",
        OpenFailureKind.AlreadyExists => "already exists",
        OpenFailureKind.IdentityMismatch => "comparer mismatch",
        OpenFailureKind.Corruption => "corruption",
        OpenFailureKind.InvalidOptions => "invalid options",
        OpenFailureKind.Io => "I/O error",
        _ => "canceled",
    };

    private static void ReplaceAll<T>(ObservableCollection<T> target, List<T> items)
    {
        if (target.SequenceEqual(items))
        {
            return;
        }

        for (int index = target.Count - 1; index >= 0; index--) { if (!items.Contains(target[index])) { target.RemoveAt(index); } }
        for (int index = 0; index < items.Count; index++)
        {
            int existing = target.IndexOf(items[index]);
            if (existing < 0) { target.Insert(index, items[index]); }
            else if (existing != index) { target.Move(existing, index); }
        }
    }
}
