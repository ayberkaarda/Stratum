using Stratum.Studio.Services.Encoding;
using Stratum.Studio.Services.Keys;
using Stratum.Studio.Services.Navigation;
using Stratum.Studio.Services.Sessions;
using Stratum.Studio.Services.Snapshots;
using Stratum.Studio.Services.Writes;
using Stratum.Studio.Tests.Infrastructure;
using Stratum.Studio.Tests.Services;
using Stratum.Studio.ViewModels.Connection;
using Stratum.Studio.ViewModels.Keys;
using Stratum.Studio.ViewModels.Shell;
using Stratum.Studio.ViewModels.Snapshots;

namespace Stratum.Studio.Tests.ViewModels;

public sealed class ViewModelReviewTests
{
    [Fact]
    public Task Close_and_reopen_wait_for_batch_confirmation_and_honor_keep() => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new(); await fixture.OpenAsync();
        await using KeyExplorerViewModel explorer = CreateExplorer(fixture);
        explorer.Batch.Add(new(BatchOperationKind.Put, "a"u8.ToArray(), "b"u8.ToArray()), ByteEncoding.Utf8);
        using ConnectionViewModel connection = new(fixture.Session, fixture.Recent, new NoFolders(), TimeProvider.System);
        Task close = connection.CloseCommand.ExecuteAsync(null);
        Assert.True(connection.PendingWork.ConfirmationPending); Assert.True(fixture.Session.Status.IsOpen);
        connection.PendingWork.KeepCommand.Execute(null); await close;
        Assert.True(fixture.Session.Status.IsOpen); Assert.Single(explorer.Batch.Operations);
        connection.DirectoryPath = fixture.DatabasePath;
        long id = fixture.Session.SessionId;
        Task reopen = connection.OpenCommand.ExecuteAsync(null);
        Assert.True(connection.PendingWork.ConfirmationPending); Assert.Equal(id, fixture.Session.SessionId);
        connection.PendingWork.KeepCommand.Execute(null); await reopen; Assert.Equal(id, fixture.Session.SessionId);
        close = connection.CloseCommand.ExecuteAsync(null); connection.PendingWork.DiscardCommand.Execute(null); await close;
        Assert.Equal(SessionState.Closed, fixture.Session.Status.State);
        Assert.Empty(explorer.Batch.Operations);
        await fixture.OpenAsync(OpenMode.OpenExisting);
        await explorer.ScanCommand.ExecuteAsync(null);
        Assert.Empty(explorer.Batch.Operations); Assert.Empty(explorer.Rows);
        await connection.CloseCommand.ExecuteAsync(null);
        Assert.False(connection.PendingWork.ConfirmationPending);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Confirmation_apply_commits_before_close_or_reopen_and_honors_sync(bool reopen) => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new(); await fixture.OpenAsync();
        DelayedWriter writer = new(fixture.Writer);
        await using KeyExplorerViewModel explorer = new(fixture.Browser, writer, fixture.Snapshots, new FakeEngineMonitor(), fixture.Session, new Clipboard());
        explorer.Batch.Sync = SyncMode.Always;
        explorer.Batch.Add(new(BatchOperationKind.Put, "a"u8.ToArray(), "b"u8.ToArray()), ByteEncoding.Utf8);
        using ConnectionViewModel connection = new(fixture.Session, fixture.Recent, new NoFolders(), TimeProvider.System);
        connection.DirectoryPath = fixture.DatabasePath; connection.Mode = OpenMode.OpenExisting;
        long id = fixture.Session.SessionId;
        Task action = reopen ? connection.OpenCommand.ExecuteAsync(null) : connection.CloseCommand.ExecuteAsync(null);
        Task apply = connection.PendingWork.ApplyCommand.ExecuteAsync(null);
        await writer.Arrived.Task.WaitAsync(TestContext.Current.CancellationToken);
        Assert.True(connection.PendingWork.IsApplying); Assert.True(connection.PendingWork.ConfirmationPending);
        Assert.False(connection.PendingWork.DiscardCommand.CanExecute(null)); Assert.False(connection.PendingWork.KeepCommand.CanExecute(null)); Assert.False(connection.PendingWork.ApplyCommand.CanExecute(null));
        connection.PendingWork.DiscardCommand.Execute(null); connection.PendingWork.KeepCommand.Execute(null);
        Assert.False(action.IsCompleted); Assert.Equal(id, fixture.Session.SessionId); Assert.Single(explorer.Batch.Operations);
        writer.Resume.SetResult(); await apply; await action;
        Assert.Equal(SyncMode.Always, writer.Sync); Assert.Empty(explorer.Batch.Operations);
        Assert.False(connection.PendingWork.IsApplying); Assert.False(connection.PendingWork.ConfirmationPending);
        if (reopen) { Assert.NotEqual(id, fixture.Session.SessionId); }
        else { Assert.False(fixture.Session.Status.IsOpen); await fixture.OpenAsync(OpenMode.OpenExisting); }
        await using IKeyBrowseSession browse = await fixture.Browser.StartAsync(KeyQuery.All, null, 10);
        Assert.Equal("b"u8.ToArray(), (await browse.ReadValueAsync("a"u8.ToArray()))!.Value.ToArray());
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Confirmation_apply_failure_keeps_batch_and_cancels_close_or_reopen(bool reopen) => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new();
        await fixture.OpenAsync(options: DatabaseOptionsModel.Default with { MaxBatchBytes = 128, GroupCommitBytes = 128 });
        await using KeyExplorerViewModel explorer = CreateExplorer(fixture);
        explorer.Batch.Add(new(BatchOperationKind.Put, "a"u8.ToArray(), new byte[256]), ByteEncoding.Utf8);
        using ConnectionViewModel connection = new(fixture.Session, fixture.Recent, new NoFolders(), TimeProvider.System);
        connection.DirectoryPath = fixture.DatabasePath; connection.Mode = OpenMode.OpenExisting;
        long id = fixture.Session.SessionId;
        Task action = reopen ? connection.OpenCommand.ExecuteAsync(null) : connection.CloseCommand.ExecuteAsync(null);
        await connection.PendingWork.ApplyCommand.ExecuteAsync(null);
        Assert.True(connection.PendingWork.ConfirmationPending); Assert.False(action.IsCompleted);
        Assert.False(string.IsNullOrWhiteSpace(explorer.Batch.ErrorMessage)); Assert.Equal(explorer.Batch.ErrorMessage, connection.PendingWork.ApplyError);
        connection.PendingWork.KeepCommand.Execute(null); await action;
        Assert.Equal(id, fixture.Session.SessionId); Assert.True(fixture.Session.Status.IsOpen); Assert.Single(explorer.Batch.Operations);
        Assert.False(connection.PendingWork.IsApplying); Assert.False(connection.PendingWork.ConfirmationPending);
        await explorer.ScanCommand.ExecuteAsync(null); Assert.Empty(explorer.Rows);
        Task retry = connection.CloseCommand.ExecuteAsync(null);
        Assert.True(connection.PendingWork.ConfirmationPending);
        connection.PendingWork.KeepCommand.Execute(null); await retry;
    });

    [Fact]
    public Task Discard_clears_every_holder_before_reopen() => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new(); await fixture.OpenAsync();
        await using KeyExplorerViewModel first = CreateExplorer(fixture);
        await using KeyExplorerViewModel second = CreateExplorer(fixture);
        first.Batch.Add(new(BatchOperationKind.Put, "a"u8.ToArray(), "b"u8.ToArray()), ByteEncoding.Utf8);
        second.Batch.Add(new(BatchOperationKind.Put, "c"u8.ToArray(), "d"u8.ToArray()), ByteEncoding.Utf8);
        using ConnectionViewModel connection = new(fixture.Session, fixture.Recent, new NoFolders(), TimeProvider.System);
        connection.DirectoryPath = fixture.DatabasePath; connection.Mode = OpenMode.OpenExisting;
        bool clearedBeforeClose = false;
        fixture.Session.StatusChanged += (_, _) =>
        {
            if (fixture.Session.Status.State == SessionState.Closing) { clearedBeforeClose = first.Batch.Operations.Count == 0 && second.Batch.Operations.Count == 0; }
        };
        Task reopen = connection.OpenCommand.ExecuteAsync(null);
        connection.PendingWork.DiscardCommand.Execute(null); await reopen;
        Assert.True(clearedBeforeClose); Assert.True(fixture.Session.Status.IsOpen);
        Assert.Empty(first.Batch.Operations); Assert.Empty(second.Batch.Operations);
        await first.ScanCommand.ExecuteAsync(null); Assert.Empty(first.Rows);
        Assert.True(await connection.PendingWork.ConfirmAsync(TestContext.Current.CancellationToken));
    });

    [Fact]
    public Task Refresh_after_write_seeks_to_the_old_page_anchor_in_one_page() => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new(); await fixture.OpenAsync();
        await fixture.Writer.ApplyBatchAsync(Enumerable.Range(0, 650).Select(index => new BatchOperation(BatchOperationKind.Put, System.Text.Encoding.UTF8.GetBytes(index.ToString("D4", System.Globalization.CultureInfo.InvariantCulture)), "value"u8.ToArray())).ToArray());
        CountingBrowser browser = new(fixture.Browser);
        await using KeyExplorerViewModel explorer = CreateExplorer(fixture, browser);
        await explorer.ScanCommand.ExecuteAsync(null); await explorer.NextPageCommand.ExecuteAsync(null); await explorer.NextPageCommand.ExecuteAsync(null);
        string anchor = explorer.Rows[0].KeyText;
        explorer.Batch.Add(new(BatchOperationKind.Put, "0600"u8.ToArray(), "updated"u8.ToArray()), ByteEncoding.Utf8);
        await explorer.Batch.ApplyCommand.ExecuteAsync(null);
        Assert.Equal(anchor, explorer.Rows[0].KeyText); Assert.Equal(1, browser.Last!.SeekCalls); Assert.Equal(0, browser.Last.FirstCalls); Assert.Equal(0, browser.Last.NextCalls);
    });

    [Fact]
    public Task Large_value_preview_is_bounded_and_stale_formatting_cannot_replace_new_value() => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new();
        PendingBatchViewModel batch = new(fixture.Writer, () => Task.CompletedTask);
        ValueEditorViewModel editor = new(fixture.Writer, batch, () => Task.CompletedTask);
        editor.SetContext(true, "current", ByteEncoding.Utf8);
        byte[] large = Enumerable.Repeat((byte)'x', ValueEditorViewModel.PreviewByteLimit * 2).ToArray();
        Task loading = editor.LoadAsync(new("large"u8.ToArray(), large, 1, 1));
        Assert.False(loading.IsCompleted); // the UI has yielded before formatting can publish
        await loading;
        Assert.Contains("truncated", editor.Utf8Text, StringComparison.Ordinal); Assert.True(editor.Utf8Text.Length < large.Length); Assert.Null(editor.JsonText);
        Assert.False(editor.EditCommand.CanExecute(null));
        Task stale = editor.LoadAsync(new("large"u8.ToArray(), large, 1, 1));
        await editor.LoadAsync(new("small"u8.ToArray(), "{}"u8.ToArray(), 2, 2)); await stale;
        Assert.Equal("small", editor.KeyText); Assert.NotNull(editor.JsonText);
    });

    [Fact]
    public Task Monitor_ticks_preserve_snapshot_rows_choices_and_menu_commands() => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new(); await fixture.OpenAsync();
        FakeEngineMonitor monitor = new();
        await using var harness = ShellHarness.Create();
        await harness.Recent.RecordAsync(new(fixture.DatabasePath, "other", DateTimeOffset.UtcNow, null, RecentDatabaseState.ClosedCleanly));
        SessionInfo info = harness.Session.OpenSession("active", Path.Combine(fixture.Root, "active"));
        DatabaseMenuEntry menu = harness.Shell.DatabaseMenu[0];
        await using KeyExplorerViewModel explorer = CreateExplorer(fixture, monitor: monitor);
        await fixture.Snapshots.AcquireAsync("retained");
        using SnapshotsViewModel snapshots = new(fixture.Snapshots, monitor, harness.Navigation, TimeProvider.System, fixture.Dispatcher);
        SnapshotRowViewModel row = snapshots.Snapshots[0]; snapshots.Selected = row;
        SnapshotChoiceViewModel choice = explorer.SnapshotChoices[1];
        int resets = 0;
        explorer.SnapshotChoices.CollectionChanged += (_, _) => resets++;
        snapshots.Snapshots.CollectionChanged += (_, _) => resets++;
        harness.Shell.DatabaseMenu.CollectionChanged += (_, _) => resets++;
        monitor.Publish(ShellHarness.SampleStatus(fixture.Session.Status.Session!));
        harness.Monitor.Publish(ShellHarness.SampleStatus(info));
        Assert.Equal(0, resets); Assert.Same(row, snapshots.Selected); Assert.Same(choice, explorer.SnapshotChoices[1]); Assert.Same(menu, harness.Shell.DatabaseMenu[0]);
        await harness.Recent.RecordAsync(harness.Recent.Items[0] with { Name = "renamed" });
        Assert.Same(menu, harness.Shell.DatabaseMenu[0]); Assert.Equal("renamed", menu.Title);
    });

    [Fact]
    public Task Released_snapshot_rescan_reports_error_and_keeps_writes_disabled() => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new(); await fixture.OpenAsync();
        SnapshotInfo snapshot = await fixture.Snapshots.AcquireAsync("retained");
        await using KeyExplorerViewModel explorer = CreateExplorer(fixture);
        await explorer.OnNavigatedToAsync(snapshot.Id, TestContext.Current.CancellationToken);
        await fixture.Snapshots.ReleaseAsync(snapshot.Id);
        await explorer.ScanCommand.ExecuteAsync(null);
        Assert.NotNull(explorer.ErrorMessage); Assert.Equal(snapshot.Id, explorer.SelectedSnapshot?.Id); Assert.False(explorer.Editor.CanWrite);
    });

    [Fact]
    public Task Closed_explorer_clears_page_and_can_be_reused_after_reopen() => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new(); await fixture.OpenAsync();
        await fixture.Writer.ApplyBatchAsync(Enumerable.Range(0, 201).Select(index => new BatchOperation(BatchOperationKind.Put, BitConverter.GetBytes(index), "value"u8.ToArray())).ToArray());
        await using KeyExplorerViewModel explorer = CreateExplorer(fixture);
        await explorer.ScanCommand.ExecuteAsync(null); Assert.True(explorer.NextPageCommand.CanExecute(null));
        await fixture.Session.CloseAsync(); explorer.KeyEncoding = ByteEncoding.Hex;
        Assert.Empty(explorer.Rows); Assert.False(explorer.NextPageCommand.CanExecute(null));
        await fixture.OpenAsync(OpenMode.OpenExisting); await explorer.FirstPageCommand.ExecuteAsync(null); Assert.Null(explorer.ErrorMessage);
        await explorer.ScanCommand.ExecuteAsync(null); Assert.NotEmpty(explorer.Rows);
    });

    [Fact]
    public Task Encoding_and_refresh_preserve_an_edit_in_progress() => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new(); await fixture.OpenAsync();
        await fixture.Writer.PutAsync("a"u8.ToArray(), "b"u8.ToArray());
        await using KeyExplorerViewModel explorer = CreateExplorer(fixture);
        await explorer.ScanCommand.ExecuteAsync(null);
        explorer.Editor.NewKeyCommand.Execute(null); explorer.Editor.KeyText = "draft"; explorer.Editor.EditText = "unsaved";
        explorer.KeyEncoding = ByteEncoding.Hex;
        await explorer.FirstPageCommand.ExecuteAsync(null);
        Assert.True(explorer.Editor.IsEditing); Assert.Equal("unsaved", explorer.Editor.EditText); Assert.Equal("draft", explorer.Editor.KeyText);
    });

    [Fact]
    public Task Shell_close_failure_is_a_notice_and_shell_confirmation_keeps_batch() => Headless.RunAsync(async () =>
    {
        await using var harness = ShellHarness.Create();
        ThrowingSession session = new();
        using ShellViewModel shell = new(harness.Navigation, session, harness.Monitor, harness.Recent, harness.Theme, new StudioInfo());
        await shell.CloseDatabaseCommand.ExecuteAsync(null); Assert.Equal("close failed", shell.Notice);
        shell.DismissNoticeCommand.Execute(null); harness.Monitor.Publish(null); Assert.Null(shell.Notice);
        Func<bool> pending = () => true; shell.PendingWork.Register(pending);
        Task close = shell.CloseDatabaseCommand.ExecuteAsync(null); Assert.True(shell.PendingWork.ConfirmationPending);
        shell.PendingWork.KeepCommand.Execute(null); await close; Assert.Equal(1, session.CloseCalls);
        shell.PendingWork.Unregister(pending);
    });

    [Fact]
    public Task Shell_skips_current_database_with_equivalent_path_spellings() => Headless.RunAsync(async () =>
    {
        await using var harness = ShellHarness.Create();
        string path = Path.Combine(Path.GetTempPath(), "studio-path");
        harness.Session.OpenSession("active", path);
        string alias = (OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path) + Path.DirectorySeparatorChar;
        await harness.Recent.RecordAsync(new(alias, "same", DateTimeOffset.UtcNow, null, RecentDatabaseState.ClosedCleanly));
        Assert.Single(harness.Shell.DatabaseMenu); Assert.Equal("Connection", harness.Shell.DatabaseMenu[0].Detail);
    });

    [Fact]
    public Task Committed_session_changed_write_gives_feedback_in_editor_and_batch() => Headless.RunAsync(async () =>
    {
        int refreshes = 0;
        Task Refresh() { refreshes++; return Task.CompletedTask; }
        ChangedWriter writer = new();
        PendingBatchViewModel batch = new(writer, Refresh, () => 2); batch.SetCanWrite(true);
        batch.Add(new(BatchOperationKind.Put, "a"u8.ToArray(), "b"u8.ToArray()), ByteEncoding.Utf8);
        await batch.ApplyCommand.ExecuteAsync(null);
        Assert.Empty(batch.Operations); Assert.Contains("committed", batch.ErrorMessage, StringComparison.Ordinal);
        ValueEditorViewModel editor = new(writer, batch, Refresh, () => 2); editor.SetContext(true, "current", ByteEncoding.Utf8);
        await editor.LoadAsync(new("a"u8.ToArray(), "b"u8.ToArray(), 1, 1));
        editor.EditCommand.Execute(null); await editor.PutNowCommand.ExecuteAsync(null);
        Assert.False(editor.IsEditing); Assert.Contains("committed", editor.EditError, StringComparison.Ordinal); Assert.Equal(0, refreshes);
    });

    [Fact]
    public Task Navigation_release_failure_is_observed_and_old_release_cannot_dispose_reopened_page() => Headless.RunAsync(async () =>
    {
        FakeDatabaseSession session = new(); session.OpenSession("old", Path.GetTempPath());
        DelayedPageFactory factory = new(); using NavigationService navigation = new(factory, session);
        await navigation.NavigateAsync(PageKey.KeyExplorer);
        var old = (DelayedPage)navigation.CurrentPage!;
        await session.CloseAsync(); Task release = navigation.ReleaseTask;
        session.OpenSession("new", Path.GetTempPath()); await navigation.NavigateAsync(PageKey.KeyExplorer);
        var current = (DelayedPage)navigation.CurrentPage!;
        old.Resume.SetResult(); await release;
        Assert.NotSame(old, current); Assert.True(old.Disposed); Assert.False(current.Disposed); Assert.Equal("release failed", navigation.ErrorMessage);
        navigation.DismissError(); Assert.Null(navigation.ErrorMessage);
        await session.CloseAsync();
        current.Resume.SetResult(); await navigation.ReleaseTask;
        Assert.NotNull(navigation.ErrorMessage);
        session.OpenSession("third", Path.GetTempPath());
        await navigation.NavigateAsync(PageKey.KeyExplorer);
        Assert.Null(navigation.ErrorMessage);
    });

    private static KeyExplorerViewModel CreateExplorer(ServiceDatabase fixture, IKeyBrowser? browser = null, FakeEngineMonitor? monitor = null) => new(browser ?? fixture.Browser, fixture.Writer, fixture.Snapshots, monitor ?? new(), fixture.Session, new Clipboard());
    private sealed class Clipboard : Stratum.Studio.Services.Ui.IClipboardService
    {
        public Task SetTextAsync(string text, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
    private sealed class NoFolders : Stratum.Studio.Services.Ui.IFolderPicker
    {
        public Task<string?> PickFolderAsync(string title, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
    }
    private sealed class StudioInfo : Stratum.Studio.Services.Runtime.IStudioInfo
    {
        public string EngineVersion => "test";
        public string StudioVersion => "test";
    }
    private sealed class DelayedWriter(IKeyWriter inner) : IKeyWriter
    {
        public TaskCompletionSource Arrived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public SyncMode? Sync { get; private set; }
        public Task<WriteOutcome> PutAsync(ReadOnlyMemory<byte> key, ReadOnlyMemory<byte> value, SyncMode? sync = null, CancellationToken cancellationToken = default) => inner.PutAsync(key, value, sync, cancellationToken);
        public Task<WriteOutcome> DeleteAsync(ReadOnlyMemory<byte> key, SyncMode? sync = null, CancellationToken cancellationToken = default) => inner.DeleteAsync(key, sync, cancellationToken);
        public async Task<WriteOutcome> ApplyBatchAsync(IReadOnlyList<BatchOperation> operations, SyncMode? sync = null, CancellationToken cancellationToken = default)
        {
            Sync = sync; Arrived.SetResult(); await Resume.Task.WaitAsync(cancellationToken);
            return await inner.ApplyBatchAsync(operations, sync, cancellationToken);
        }
    }
    private sealed class ChangedWriter : IKeyWriter
    {
        private static Task<WriteOutcome> Committed() => Task.FromResult(new WriteOutcome(true, null, "Write committed; the database session changed.", 1) { SessionId = 1, SessionChanged = true });
        public Task<WriteOutcome> PutAsync(ReadOnlyMemory<byte> key, ReadOnlyMemory<byte> value, SyncMode? sync = null, CancellationToken cancellationToken = default) => Committed();
        public Task<WriteOutcome> DeleteAsync(ReadOnlyMemory<byte> key, SyncMode? sync = null, CancellationToken cancellationToken = default) => Committed();
        public Task<WriteOutcome> ApplyBatchAsync(IReadOnlyList<BatchOperation> operations, SyncMode? sync = null, CancellationToken cancellationToken = default) => Committed();
    }
    private sealed class ThrowingSession : IDatabaseSession
    {
        private readonly FakeDatabaseSession _inner = new();
        public ThrowingSession() => _inner.OpenSession("db", Path.GetTempPath());
        public SessionStatus Status => _inner.Status;
        public DatabaseOptionsModel Options => _inner.Options;
        public event EventHandler? StatusChanged { add => _inner.StatusChanged += value; remove => _inner.StatusChanged -= value; }
        public int CloseCalls { get; private set; }
        public IReadOnlyList<OptionIssue> Validate(DatabaseOptionsModel options) => [];
        public Task<DirectoryProbe> ProbeAsync(string directoryPath, CancellationToken cancellationToken = default) => _inner.ProbeAsync(directoryPath, cancellationToken);
        public Task<OpenOutcome> OpenAsync(OpenRequest request, CancellationToken cancellationToken = default) => _inner.OpenAsync(request, cancellationToken);
        public Task<CloseSummary?> CloseAsync(CancellationToken cancellationToken = default) { CloseCalls++; throw new IOException("close failed"); }
    }
    private sealed class DelayedPageFactory : IPageFactory
    {
        public bool IsRegistered(PageKey key) => key is PageKey.KeyExplorer;
        public PageViewModel Create(PageKey key) => new DelayedPage();
    }
    private sealed class DelayedPage() : PageViewModel(PageKey.KeyExplorer), IAsyncDisposable
    {
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Disposed { get; private set; }
        public override async Task OnNavigatedFromAsync() { await Resume.Task; throw new IOException("release failed"); }
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }
    private sealed class CountingBrowser(IKeyBrowser inner) : IKeyBrowser
    {
        public CountingBrowse? Last { get; private set; }
        public async Task<IKeyBrowseSession> StartAsync(KeyQuery query, Stratum.Studio.Services.Snapshots.SnapshotId? snapshot, int pageSize, CancellationToken cancellationToken = default) => Last = new(await inner.StartAsync(query, snapshot, pageSize, cancellationToken));
    }
    private sealed class CountingBrowse(IKeyBrowseSession inner) : IKeyBrowseSession
    {
        public int FirstCalls { get; private set; }
        public int NextCalls { get; private set; }
        public int SeekCalls { get; private set; }
        public long BrowseId => inner.BrowseId;
        public KeyQuery Query => inner.Query;
        public Stratum.Studio.Services.Snapshots.SnapshotId? Snapshot => inner.Snapshot;
        public ulong ViewSequence => inner.ViewSequence;
        public int PageSize => inner.PageSize;
        public KeyBrowseStats Stats => inner.Stats;
        public Task<KeyPage> FirstAsync(CancellationToken cancellationToken = default) { FirstCalls++; return inner.FirstAsync(cancellationToken); }
        public Task<KeyPage> NextAsync(CancellationToken cancellationToken = default) { NextCalls++; return inner.NextAsync(cancellationToken); }
        public Task<KeyPage> PreviousAsync(CancellationToken cancellationToken = default) => inner.PreviousAsync(cancellationToken);
        public Task<KeyPage> LastAsync(CancellationToken cancellationToken = default) => inner.LastAsync(cancellationToken);
        public Task<KeyPage> SeekAsync(ReadOnlyMemory<byte> target, CancellationToken cancellationToken = default) { SeekCalls++; return inner.SeekAsync(target, cancellationToken); }
        public Task<ValueRecord?> ReadValueAsync(ReadOnlyMemory<byte> key, CancellationToken cancellationToken = default) => inner.ReadValueAsync(key, cancellationToken);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
