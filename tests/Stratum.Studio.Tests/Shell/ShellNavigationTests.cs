using Avalonia.Controls;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Stratum.Studio.Controls;
using Stratum.Studio.Services.Navigation;
using Stratum.Studio.Services.Sessions;
using Stratum.Studio.Services.Theming;
using Stratum.Studio.Tests.Infrastructure;
using Stratum.Studio.ViewModels.Shell;
using Stratum.Studio.Views;

namespace Stratum.Studio.Tests.Shell;

/// <summary>View-model-first navigation, session gating and the shell projections.</summary>
public sealed class ShellNavigationTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public Task Initialize_loads_recent_list_and_shows_connection() => Headless.RunAsync(async () =>
    {
        await using var harness = ShellHarness.Create();

        await harness.Shell.InitializeAsync(Token);

        Assert.Equal(1, harness.Recent.LoadCalls);
        TestConnectionPage page = harness.GetPage<TestConnectionPage>();
        Assert.Same(page, harness.Shell.CurrentPage);
        Assert.Equal(["to"], page.Calls);
        Assert.True(Item(harness, PageKey.Connection).IsCurrent);
    });

    [Fact]
    public Task Navigation_entries_follow_registration_and_session_state() => Headless.RunAsync(async () =>
    {
        await using var harness = ShellHarness.Create();
        await harness.Shell.InitializeAsync(Token);

        Assert.True(Item(harness, PageKey.Connection).IsAvailable);
        Assert.True(Item(harness, PageKey.SstInspector).IsAvailable);
        Assert.False(Item(harness, PageKey.KeyExplorer).IsAvailable);
        Assert.False(Item(harness, PageKey.Snapshots).IsAvailable);
        Assert.False(Item(harness, PageKey.WalInspector).IsAvailable);
        Assert.False(Item(harness, PageKey.KeyExplorer).NavigateCommand.CanExecute(null));
        Assert.False(await harness.Navigation.NavigateAsync(PageKey.KeyExplorer, null, Token));

        harness.Session.OpenSession("telemetry-db", "/data/telemetry-db");

        Assert.True(Item(harness, PageKey.KeyExplorer).IsAvailable);
        Assert.True(Item(harness, PageKey.Snapshots).IsAvailable);
        Assert.False(Item(harness, PageKey.LsmTree).IsAvailable);
        Assert.False(Item(harness, PageKey.WalInspector).IsAvailable);
    });

    [Fact]
    public Task Navigate_command_switches_pages_and_passes_lifecycle_calls() => Headless.RunAsync(async () =>
    {
        await using var harness = ShellHarness.Create();
        await harness.Shell.InitializeAsync(Token);
        harness.Session.OpenSession("telemetry-db", "/data/telemetry-db");
        TestConnectionPage connection = harness.GetPage<TestConnectionPage>();

        await Item(harness, PageKey.KeyExplorer).NavigateCommand.ExecuteAsync(null);

        TestKeyExplorerPage explorer = harness.GetPage<TestKeyExplorerPage>();
        Assert.Same(explorer, harness.Shell.CurrentPage);
        Assert.Equal(["to", "from"], connection.Calls);
        Assert.Equal(["to"], explorer.Calls);
        Assert.True(Item(harness, PageKey.KeyExplorer).IsCurrent);
        Assert.False(Item(harness, PageKey.Connection).IsCurrent);

        await harness.Navigation.NavigateAsync(PageKey.Connection, "/data/other", Token);

        Assert.Same(connection, harness.Shell.CurrentPage);
        Assert.Equal("/data/other", connection.LastParameter);
        Assert.Equal(["to", "from"], explorer.Calls);
    });

    [Fact]
    public Task Closing_the_session_returns_to_connection_and_disposes_session_pages() => Headless.RunAsync(async () =>
    {
        await using var harness = ShellHarness.Create();
        await harness.Shell.InitializeAsync(Token);
        harness.Session.OpenSession("telemetry-db", "/data/telemetry-db");
        await harness.Navigation.NavigateAsync(PageKey.Snapshots, null, Token);
        TestSnapshotsPage snapshots = harness.GetPage<TestSnapshotsPage>();

        await harness.Shell.CloseDatabaseCommand.ExecuteAsync(null);

        Assert.Equal(1, harness.Session.CloseCalls);
        Assert.True(snapshots.IsDisposed);
        Assert.Equal(["to", "from"], snapshots.Calls);
        Assert.IsType<TestConnectionPage>(harness.Shell.CurrentPage);
        Assert.False(Item(harness, PageKey.Snapshots).IsAvailable);
        Assert.False(harness.Shell.CloseDatabaseCommand.CanExecute(null));

        harness.Session.OpenSession("telemetry-db", "/data/telemetry-db");
        await harness.Navigation.NavigateAsync(PageKey.Snapshots, null, Token);
        Assert.NotSame(snapshots, harness.Shell.CurrentPage);
    });

    [Fact]
    public Task Without_registered_sections_nothing_is_navigable() => Headless.RunAsync(async () =>
    {
        await using var harness = ShellHarness.Create(registerPages: false);
        harness.Session.OpenSession("telemetry-db", "/data/telemetry-db");

        await harness.Shell.InitializeAsync(Token);

        Assert.Null(harness.Shell.CurrentPage);
        Assert.All(harness.Shell.NavigationGroups.SelectMany(static g => g.Items), static item => Assert.False(item.IsAvailable));
    });

    [Fact]
    public Task Navigation_groups_follow_the_design() => Headless.RunAsync(async () =>
    {
        await using var harness = ShellHarness.Create();

        Assert.Equal(["Database", "Engine", "Files", "Tools"], harness.Shell.NavigationGroups.Select(static g => g.Title));
        Assert.Equal(
            ["Connection", "Key explorer", "Snapshots", "LSM tree", "Metrics", "SSTable inspector", "WAL inspector", "Workload lab"],
            harness.Shell.NavigationGroups.SelectMany(static g => g.Items).Select(static i => i.Title));
    });

    [Fact]
    public Task Open_session_projects_badges_and_status_bar() => Headless.RunAsync(async () =>
    {
        await using var harness = ShellHarness.Create();
        SessionInfo session = harness.Session.OpenSession("telemetry-db", "/data/telemetry-db", label: "telemetry");
        harness.Monitor.Publish(ShellHarness.SampleStatus(session));

        ShellViewModel shell = harness.Shell;
        Assert.True(shell.HasSession);
        Assert.Equal("telemetry-db", shell.DatabaseName);
        Assert.Equal("/data/telemetry-db", shell.DatabasePath);
        Assert.Equal(new BadgeViewModel("Open, read-write", BadgeKind.Valid), shell.SessionBadge);
        Assert.Equal(new BadgeViewModel("Writes normal", BadgeKind.Neutral), shell.StallBadge);
        Assert.Equal(
            [new BadgeViewModel("Flush #411", BadgeKind.Flush), new BadgeViewModel("Compaction #412 L1→L2", BadgeKind.Compaction)],
            shell.JobBadges);
        Assert.Equal("seq 18,442,907", shell.SequenceText);
        Assert.Equal(
            [
                "version 3127", "visible seq 18,442,907", "memtable 21.4/32 MiB", "immutable 1/2", "L0 4 files",
                "pending compaction 412 MiB", "snapshots 2", "events 88,412 · 0 dropped",
            ],
            shell.StatusSegments.Select(static s => s.Label + s.Value + s.Suffix));
        Assert.EndsWith(" · label telemetry", shell.StatusTrailer, StringComparison.Ordinal);
        Assert.StartsWith("Stratum.Engine ", shell.StatusTrailer, StringComparison.Ordinal);
    });

    [Theory]
    [InlineData(StallState.Slowdown, "Writes slowed", nameof(BadgeKind.Slowdown))]
    [InlineData(StallState.Stopped, "Writes stopped", nameof(BadgeKind.Stopped))]
    public Task Stall_states_use_their_state_badges(StallState stall, string text, string kind) => Headless.RunAsync(async () =>
    {
        await using var harness = ShellHarness.Create();
        SessionInfo session = harness.Session.OpenSession("telemetry-db", "/data/telemetry-db");

        harness.Monitor.Publish(ShellHarness.SampleStatus(session, stall));

        Assert.Equal(new BadgeViewModel(text, Enum.Parse<BadgeKind>(kind)), harness.Shell.StallBadge);
    });

    [Fact]
    public Task Faulted_engine_and_read_only_sessions_change_the_session_badge() => Headless.RunAsync(async () =>
    {
        await using var harness = ShellHarness.Create();
        SessionInfo session = harness.Session.OpenSession("fixture", "/data/fixture", readOnly: true);
        Assert.Equal(new BadgeViewModel("Open, read-only", BadgeKind.Neutral), harness.Shell.SessionBadge);

        harness.Monitor.Publish(ShellHarness.SampleStatus(session, faulted: true));

        Assert.Equal(new BadgeViewModel("Background failure", BadgeKind.Corruption), harness.Shell.SessionBadge);
    });

    [Fact]
    public Task Samples_of_a_previous_session_are_ignored() => Headless.RunAsync(async () =>
    {
        await using var harness = ShellHarness.Create();
        SessionInfo first = harness.Session.OpenSession("a", "/data/a");
        await harness.Session.CloseAsync(Token);
        harness.Session.OpenSession("b", "/data/b");

        harness.Monitor.Publish(ShellHarness.SampleStatus(first));

        Assert.Null(harness.Shell.StallBadge);
        Assert.Empty(harness.Shell.JobBadges);
        Assert.Equal(string.Empty, harness.Shell.SequenceText);
    });

    [Fact]
    public Task Closing_state_reports_pending_writes_and_last_close() => Headless.RunAsync(async () =>
    {
        await using var harness = ShellHarness.Create();
        SessionInfo session = harness.Session.OpenSession("telemetry-db", "/data/telemetry-db");

        harness.Session.SetStatus(new SessionStatus(SessionState.Closing, session, new PendingWork(3, 4096, 1, 1), null, null));
        Assert.Equal(new BadgeViewModel("Closing · 3 pending writes", BadgeKind.Neutral), harness.Shell.SessionBadge);
        Assert.False(harness.Shell.CloseDatabaseCommand.CanExecute(null));

        CloseSummary summary = new("telemetry-db", "/data/telemetry-db", true, 3, DateTimeOffset.UnixEpoch, null);
        harness.Session.SetStatus(new SessionStatus(SessionState.Closed, null, PendingWork.None, summary, null));

        Assert.False(harness.Shell.HasSession);
        Assert.Null(harness.Shell.SessionBadge);
        Assert.Equal(
            ["no session", "recent 0", "last close telemetry-db · clean · drained 3 pending writes"],
            harness.Shell.StatusSegments.Select(static s => s.Label + s.Value + s.Suffix));
        Assert.DoesNotContain("label", harness.Shell.StatusTrailer, StringComparison.Ordinal);
    });

    [Fact]
    public Task Database_menu_lists_other_recent_databases_and_opens_connection_with_the_path() => Headless.RunAsync(async () =>
    {
        await using var harness = ShellHarness.Create();
        await harness.Shell.InitializeAsync(Token);
        await harness.Recent.RecordAsync(new RecentDatabase("/data/telemetry-db", "telemetry-db", DateTimeOffset.UnixEpoch, null, RecentDatabaseState.ClosedCleanly), Token);
        await harness.Recent.RecordAsync(new RecentDatabase("/data/lab", "lab", DateTimeOffset.UnixEpoch, null, RecentDatabaseState.ClosedCleanly), Token);
        harness.Session.OpenSession("telemetry-db", "/data/telemetry-db");

        Assert.Equal(["lab", "Open another database…"], harness.Shell.DatabaseMenu.Select(static e => e.Title));

        await harness.Shell.DatabaseMenu[0].Command.ExecuteAsync(null);

        TestConnectionPage connection = harness.GetPage<TestConnectionPage>();
        Assert.Equal("/data/lab", connection.LastParameter);
    });

    [Fact]
    public Task Theme_toggle_switches_the_application_variant() => Headless.RunAsync(async () =>
    {
        await using var harness = ShellHarness.Create();
        harness.Theme.Apply(ThemeChoice.Light);
        Assert.False(harness.Shell.IsDarkTheme);
        Assert.Equal("Switch to dark theme", harness.Shell.ThemeToggleText);

        harness.Shell.ToggleThemeCommand.Execute(null);

        Assert.True(harness.Shell.IsDarkTheme);
        Assert.Equal(ThemeVariant.Dark, Avalonia.Application.Current!.ActualThemeVariant);
        Assert.Equal("Switch to light theme", harness.Shell.ThemeToggleText);
    });

    [Fact]
    public Task Shell_view_hosts_the_view_registered_for_the_current_page() => Headless.RunAsync(async () =>
    {
        await using var harness = ShellHarness.Create();
        await harness.Shell.InitializeAsync(Token);
        ShellView view = new() { DataContext = harness.Shell };
        Window window = new() { Width = 1440, Height = 900, Content = view };
        window.DataTemplates.Add(harness.Pages);
        window.Show();

        ContentControl host = view.GetVisualDescendants().OfType<ContentControl>().Single(static c => c.Name == "PageHost");
        Assert.IsType<TestPageView>(host.Presenter?.Child);
        Assert.IsType<TestConnectionPage>(host.Presenter!.Child!.DataContext);

        harness.Session.OpenSession("telemetry-db", "/data/telemetry-db");
        await harness.Navigation.NavigateAsync(PageKey.KeyExplorer, null, Token);
        window.UpdateLayout();

        Assert.IsType<TestKeyExplorerPage>(host.Presenter!.Child!.DataContext);
        window.Close();
    });

    private static NavigationItemViewModel Item(ShellHarness harness, PageKey key) =>
        harness.Shell.NavigationGroups.SelectMany(static g => g.Items).Single(i => i.Key == key);
}
