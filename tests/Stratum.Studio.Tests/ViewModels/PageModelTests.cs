using Avalonia;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Stratum.Studio.App;
using Stratum.Studio.Services;
using Stratum.Studio.Services.Encoding;
using Stratum.Studio.Services.Navigation;
using Stratum.Studio.Services.Sessions;
using Stratum.Studio.Services.Threading;
using Stratum.Studio.Services.Ui;
using Stratum.Studio.Tests.Infrastructure;
using Stratum.Studio.Tests.Services;
using Stratum.Studio.ViewModels.Connection;
using Stratum.Studio.ViewModels.Keys;
using Stratum.Studio.ViewModels.Shell;
using Stratum.Studio.ViewModels.Snapshots;
using Xunit;

namespace Stratum.Studio.Tests.ViewModels;

public sealed class PageModelTests
{
    [Fact]
    public Task Connection_reopening_reports_disk_size_and_loads_effective_options() => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new();
        Assert.True((await fixture.OpenAsync()).Succeeded);
        await fixture.Writer.PutAsync("key"u8.ToArray(), new byte[8192]);
        await fixture.Session.CloseAsync();
        DatabaseOptionsModel effective = DatabaseOptionsModel.Default with
        {
            MemTableBytes = 32 * 1024 * 1024 + 1,
            SyncInterval = TimeSpan.FromMilliseconds(1750),
            ParanoidChecks = true,
            Compression = BlockCompression.None,
            MetricsLabel = "reopened",
        };
        using ConnectionViewModel model = new(fixture.Session, fixture.Recent, new FolderPicker(fixture.DatabasePath), new FakeTimeProvider());
        Assert.True((await fixture.OpenAsync(OpenMode.OpenExisting, effective)).Succeeded);
        long size = new DirectoryInfo(fixture.DatabasePath).EnumerateFiles().Sum(file => file.Length);
        Assert.True(size > 8192);
        Assert.Equal(size, Assert.Single(fixture.Recent.Items).SizeBytes);
        Assert.Equal(Stratum.Studio.Services.Formatting.DisplayFormat.Bytes(size), Assert.Single(model.RecentDatabases).SizeText);
        Assert.Equal(effective, model.Options.TryBuild());
        using ConnectionViewModel recreated = new(fixture.Session, fixture.Recent, new FolderPicker(fixture.DatabasePath), new FakeTimeProvider());
        Assert.Equal(effective, recreated.Options.TryBuild());
        OptionFieldViewModel label = recreated.Options.Groups.SelectMany(group => group.Fields).Single(field => field.Name == "MetricsLabel");
        label.Text = "next-session";
        fixture.Session.DismissNotice();
        Assert.Equal("next-session", recreated.Options.TryBuild()?.MetricsLabel);
        recreated.Options.ResetCommand.Execute(null);
        Assert.Equal(DatabaseOptionsModel.Default, recreated.Options.TryBuild());
        await fixture.Session.CloseAsync();
        Assert.Equal(new DirectoryInfo(fixture.DatabasePath).EnumerateFiles().Sum(file => file.Length), Assert.Single(fixture.Recent.Items).SizeBytes);
        effective = effective with { ReadOnly = true, MetricsLabel = "read-only" };
        Assert.True((await fixture.OpenAsync(OpenMode.OpenExisting, effective)).Succeeded);
        Assert.Equal(effective, recreated.Options.TryBuild());
        Assert.NotNull(Assert.Single(fixture.Recent.Items).SizeBytes);
    });

    [Theory]
    [InlineData(0, "0 pinned versions")]
    [InlineData(1, "1 pinned version")]
    [InlineData(2, "2 pinned versions")]
    public Task Snapshots_summary_uses_the_pinned_version_count(int count, string expected) => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new();
        FakeEngineMonitor monitor = new();
        monitor.Publish(ShellHarness.SampleStatus(new FakeDatabaseSession().OpenSession("database", "database")) with { PinnedVersionCount = count });
        using SnapshotsViewModel model = new(fixture.Snapshots, monitor, new Navigation(), new FakeTimeProvider(), fixture.Dispatcher);
        Assert.EndsWith(expected, model.Summary, StringComparison.Ordinal);
        monitor.Publish(monitor.Current! with { PinnedVersionCount = 1 });
        Assert.EndsWith("1 pinned version", model.Summary, StringComparison.Ordinal);
    });

    [Fact]
    public Task Options_parse_units_validate_reset_and_follow_open_mode() => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new();
        OptionsEditorViewModel options = new(fixture.Session);
        Assert.Equal(DatabaseOptionsModel.Default, options.TryBuild());
        OptionFieldViewModel Field(string name) => options.Groups.SelectMany(group => group.Fields).First(option => option.Name == name);
        Field("MemTableBytes").Text = "64 MiB";
        Field("SyncInterval").Text = "2 s";
        Assert.Equal(67108864, options.TryBuild()?.MemTableBytes); Assert.Equal(TimeSpan.FromSeconds(2), options.TryBuild()?.SyncInterval);
        Assert.Equal(2, options.ChangedCount);
        Field("BlockCacheShards").Text = "3";
        Assert.Null(options.TryBuild()); Assert.True(Field("BlockCacheShards").HasErrors); Assert.Equal(1, options.InvalidCount);
        Field("MemTableBytes").Text = "overflow GiB"; Assert.Null(options.TryBuild());
        options.SetContext(OpenMode.CreateNew, "example.prefix"); Assert.True(Field("CreateIfMissing").IsOn); Assert.Equal("example.prefix", Field("PrefixExtractor").Text);
        options.ResetCommand.Execute(null); Assert.Equal(0, options.ChangedCount); Assert.Equal(0, options.InvalidCount); Assert.Equal(DatabaseOptionsModel.Default, options.TryBuild());
    });

    [Fact]
    public Task Connection_commands_recent_selection_probe_and_close_are_headless() => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new();
        FakeTimeProvider time = new();
        using ConnectionViewModel model = new(fixture.Session, fixture.Recent, new FolderPicker(fixture.DatabasePath), time);
        Assert.False(model.OpenCommand.CanExecute(null));
        await model.BrowseCommand.ExecuteAsync(null); Assert.Equal(fixture.DatabasePath, model.DirectoryPath);
        model.Mode = OpenMode.CreateNew;
        await model.OpenCommand.ExecuteAsync(null); Assert.Equal(SessionState.Open, model.SessionState); Assert.Null(model.ErrorMessage);
        Assert.Single(model.RecentDatabases); Assert.True(model.CloseCommand.CanExecute(null));
        await model.CloseCommand.ExecuteAsync(null); Assert.Equal(SessionState.Closed, model.SessionState);
        model.SelectedRecent = model.RecentDatabases[0]; Assert.Equal(OpenMode.OpenExisting, model.Mode);
        await model.OpenReadOnlyCommand.ExecuteAsync(null); Assert.True(fixture.Session.IsReadOnly);
        await model.CloseCommand.ExecuteAsync(null);
        await model.RemoveRecentCommand.ExecuteAsync(model.RecentDatabases[0]); Assert.Empty(model.RecentDatabases);
        await model.OnNavigatedToAsync(fixture.DatabasePath, TestContext.Current.CancellationToken);
        time.Advance(TimeSpan.FromMilliseconds(300));
        await model.ProbeTask;
        Assert.NotNull(model.Probe); Assert.Contains("stratum.bytewise", model.ProbeSummary, StringComparison.Ordinal);
    });

    [Fact]
    public Task Explorer_edits_batches_refreshes_and_blocks_snapshot_writes() => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new(); await fixture.OpenAsync();
        await fixture.Writer.PutAsync("a"u8.ToArray(), "{\"v\":1}"u8.ToArray());
        Clipboard clipboard = new();
        await using KeyExplorerViewModel model = new(fixture.Browser, fixture.Writer, fixture.Snapshots, new FakeEngineMonitor(), fixture.Session, clipboard);
        await model.OnNavigatedToAsync(null, TestContext.Current.CancellationToken);
        Assert.Single(model.Rows); Assert.Contains("page 1", model.PageText, StringComparison.Ordinal);
        model.SelectedRow = model.Rows[0];
        await UntilAsync(() => model.Editor.HasValue);
        Assert.Equal("UTF-8, JSON", model.Editor.EncodingText); Assert.NotNull(model.Editor.JsonText);
        await model.CopyKeyCommand.ExecuteAsync(null); Assert.Equal("a", clipboard.Text);
        model.Editor.EditCommand.Execute(null); model.Editor.EditEncoding = ByteEncoding.Hex; model.Editor.EditText = "f";
        Assert.Equal("Odd number of hex digits", model.Editor.EditError); Assert.False(model.Editor.PutNowCommand.CanExecute(null));
        model.Editor.EditText = "32"; model.Editor.AddPutToBatchCommand.Execute(null); Assert.Single(model.Batch.Operations);
        model.Editor.NewKeyCommand.Execute(null); model.Editor.KeyText = "b"; model.Editor.EditText = "33"; model.Editor.AddPutToBatchCommand.Execute(null);
        Assert.Equal(2, model.Batch.Operations.Count); await model.Batch.ApplyCommand.ExecuteAsync(null);
        Assert.Empty(model.Batch.Operations); Assert.Equal(2, model.Rows.Count); Assert.Null(model.Batch.ErrorMessage);
        Stratum.Studio.Services.Snapshots.SnapshotInfo snapshot = await fixture.Snapshots.AcquireAsync("retained");
        await model.OnNavigatedToAsync(snapshot.Id, TestContext.Current.CancellationToken);
        Assert.False(model.Editor.CanWrite); Assert.False(model.Batch.ApplyCommand.CanExecute(null));
        await model.OnNavigatedFromAsync(); Assert.Empty(model.Rows); Assert.Equal(0, Assert.Single(fixture.Snapshots.Snapshots).ExplorerCount);
    });

    [Fact]
    public Task Explorer_reports_invalid_queries_and_pages_both_directions() => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new(); await fixture.OpenAsync();
        await fixture.Writer.ApplyBatchAsync(Enumerable.Range(0, 450).Select(index => new Stratum.Studio.Services.Writes.BatchOperation(Stratum.Studio.Services.Writes.BatchOperationKind.Put, System.Text.Encoding.UTF8.GetBytes(index.ToString("D4", System.Globalization.CultureInfo.InvariantCulture)), "value"u8.ToArray())).ToArray());
        await using KeyExplorerViewModel model = new(fixture.Browser, fixture.Writer, fixture.Snapshots, new FakeEngineMonitor(), fixture.Session, new Clipboard());
        model.KeyEncoding = ByteEncoding.Hex; model.LowerBoundText = "g";
        await model.ScanCommand.ExecuteAsync(null); Assert.NotNull(model.QueryError); Assert.Empty(model.Rows);
        model.LowerBoundText = string.Empty; await model.ScanCommand.ExecuteAsync(null);
        Assert.Equal(200, model.Rows.Count); Assert.True(model.NextPageCommand.CanExecute(null)); Assert.False(model.PreviousPageCommand.CanExecute(null));
        await model.NextPageCommand.ExecuteAsync(null); Assert.Contains("page 2", model.PageText, StringComparison.Ordinal);
        await model.PreviousPageCommand.ExecuteAsync(null); Assert.Contains("page 1", model.PageText, StringComparison.Ordinal);
        await model.LastPageCommand.ExecuteAsync(null); Assert.False(model.NextPageCommand.CanExecute(null)); Assert.All(model.Rows, row => Assert.Empty(row.OrdinalText));
    });

    [Fact]
    public Task Snapshots_show_details_navigate_release_and_update_sequence_line() => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new(); await fixture.OpenAsync();
        Navigation navigation = new();
        using SnapshotsViewModel model = new(fixture.Snapshots, new FakeEngineMonitor(), navigation, TimeProvider.System, fixture.Dispatcher);
        model.NewLabel = "before"; await model.AcquireCommand.ExecuteAsync(null);
        SnapshotRowViewModel row = Assert.Single(model.Snapshots); Assert.Equal("before", row.Label); Assert.True(row.IsOldest);
        model.Selected = row; Assert.Equal("0", model.SelectedSequenceText); Assert.StartsWith("yes", model.OldestLiveText, StringComparison.Ordinal);
        Assert.Equal(2, model.SequenceLine.Marks.Count);
        await model.ExploreCommand.ExecuteAsync(row); Assert.Equal(PageKey.KeyExplorer, navigation.Key); Assert.Equal(row.Id, navigation.Parameter);
        await model.ReleaseCommand.ExecuteAsync(row); Assert.Empty(model.Snapshots); Assert.Null(model.SelectedSequenceText); Assert.Null(model.ErrorMessage);
    });

    [Fact]
    public Task Composition_resolves_shell_and_all_three_pages() => Headless.RunAsync(async () =>
    {
        await using ServiceProvider provider = CompositionRoot.Build(Application.Current!);
        Assert.NotNull(provider.GetRequiredService<ShellViewModel>());
        IPageFactory pages = provider.GetRequiredService<IPageFactory>();
        Assert.IsType<ConnectionViewModel>(pages.Create(PageKey.Connection));
        await ((KeyExplorerViewModel)pages.Create(PageKey.KeyExplorer)).DisposeAsync();
        ((SnapshotsViewModel)pages.Create(PageKey.Snapshots)).Dispose();
    });

    private static async Task UntilAsync(Func<bool> completed)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        while (!completed()) { await Task.Delay(10, deadline.Token); }
    }
    private sealed class FolderPicker(string path) : IFolderPicker
    {
        public Task<string?> PickFolderAsync(string title, CancellationToken cancellationToken = default) { cancellationToken.ThrowIfCancellationRequested(); return Task.FromResult<string?>(path); }
    }
    private sealed class Clipboard : IClipboardService
    {
        public string? Text { get; private set; }
        public Task SetTextAsync(string text, CancellationToken cancellationToken = default) { cancellationToken.ThrowIfCancellationRequested(); Text = text; return Task.CompletedTask; }
    }
    private sealed class Navigation : INavigationService
    {
        public PageViewModel? CurrentPage { get; private set; }
        public PageKey Key { get; private set; }
        public object? Parameter { get; private set; }
        public event EventHandler? Navigated;
        public event EventHandler? AvailabilityChanged;
        public bool CanNavigate(PageKey key) => key is PageKey.KeyExplorer or PageKey.Snapshots;
        public Task<bool> NavigateAsync(PageKey key, object? parameter = null, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!CanNavigate(key)) { return Task.FromResult(false); }
            Key = key; Parameter = parameter; CurrentPage = null; Navigated?.Invoke(this, EventArgs.Empty); AvailabilityChanged?.Invoke(this, EventArgs.Empty);
            return Task.FromResult(true);
        }
    }
}
