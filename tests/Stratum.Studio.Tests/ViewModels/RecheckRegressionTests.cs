using Stratum.Studio.Services.Encoding;
using Stratum.Studio.Services.Keys;
using Stratum.Studio.Services.Sessions;
using Stratum.Studio.Services.Snapshots;
using Stratum.Studio.Services.Ui;
using Stratum.Studio.Tests.Infrastructure;
using Stratum.Studio.Tests.Services;
using Stratum.Studio.ViewModels.Keys;

namespace Stratum.Studio.Tests.ViewModels;

public sealed class RecheckRegressionTests
{
    [Fact]
    public Task Removed_selection_falls_back_to_live_with_notice() => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new(); await fixture.OpenAsync();
        await fixture.Writer.PutAsync("a"u8.ToArray(), "old"u8.ToArray());
        SnapshotInfo snapshot = await fixture.Snapshots.AcquireAsync("old");
        await using KeyExplorerViewModel explorer = new(fixture.Browser, fixture.Writer, fixture.Snapshots, new FakeEngineMonitor(), fixture.Session, new Clipboard());
        await explorer.OnNavigatedToAsync(snapshot.Id);
        await fixture.Writer.PutAsync("b"u8.ToArray(), "live"u8.ToArray());
        // Model the two-way selector clearing its selection when its item is removed.
        explorer.SnapshotChoices.CollectionChanged += (_, _) =>
        {
            if (!explorer.SnapshotChoices.Any(choice => choice.Id == snapshot.Id)) { explorer.SelectedSnapshot = null; }
        };
        await fixture.Snapshots.ReleaseAsync(snapshot.Id);
        await explorer.ScanCommand.ExecuteAsync(null);
        Assert.NotNull(explorer.SelectedSnapshot); Assert.Null(explorer.SelectedSnapshot.Id);
        Assert.Contains("live", explorer.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(2, explorer.Rows.Count); Assert.True(explorer.Editor.CanWrite);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Large_values_can_be_deleted_directly_or_in_batch(bool batched) => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new(); await fixture.OpenAsync();
        byte[] key = "big"u8.ToArray(); byte[] value = new byte[2 * ValueEditorViewModel.PreviewByteLimit];
        Assert.True((await fixture.Writer.PutAsync(key, value)).Succeeded);
        PendingBatchViewModel batch = new(fixture.Writer, () => Task.CompletedTask); batch.SetCanWrite(true);
        ValueEditorViewModel editor = new(fixture.Writer, batch, () => Task.CompletedTask);
        editor.SetContext(true, "current", ByteEncoding.Utf8); await editor.LoadAsync(new(key, value, 1, 1));
        Assert.False(editor.EditCommand.CanExecute(null));
        Assert.True(editor.DeleteCommand.CanExecute(null)); Assert.True(editor.AddDeleteToBatchCommand.CanExecute(null));
        if (batched)
        {
            editor.AddDeleteToBatchCommand.Execute(null);
            Assert.Empty(Assert.Single(batch.Operations).Model.Value.ToArray());
            await batch.ApplyCommand.ExecuteAsync(null); Assert.Null(batch.ErrorMessage);
        }
        else { await editor.DeleteCommand.ExecuteAsync(null); Assert.Null(editor.EditError); }
        await using IKeyBrowseSession browse = await fixture.Browser.StartAsync(KeyQuery.All, null, 10);
        Assert.Null(await browse.ReadValueAsync(key));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Delayed_value_read_cannot_replace_a_new_key_or_edit(bool newKey) => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new(); await fixture.OpenAsync();
        DelayedBrowse browser = new();
        await using KeyExplorerViewModel explorer = new(browser, fixture.Writer, fixture.Snapshots, new FakeEngineMonitor(), fixture.Session, new Clipboard());
        await explorer.ScanCommand.ExecuteAsync(null);
        await explorer.Editor.LoadAsync(new("previous"u8.ToArray(), "value"u8.ToArray(), 1, 1));
        explorer.SelectedRow = explorer.Rows[0];
        if (newKey) { explorer.Editor.NewKeyCommand.Execute(null); explorer.Editor.KeyText = "draft"; }
        else { explorer.Editor.EditCommand.Execute(null); }
        explorer.Editor.EditText = "unsaved";
        // Complete inline on the UI context, exercising the continuation after ReadValueAsync.
        browser.Value.SetResult(new("late"u8.ToArray(), "stale"u8.ToArray(), 1, 1));
        await Task.Yield(); await explorer.Editor.PresentationTask;
        Assert.True(explorer.Editor.IsEditing); Assert.Equal(newKey, explorer.Editor.IsNewKey);
        Assert.Equal("unsaved", explorer.Editor.EditText);
        Assert.Equal(newKey ? "draft" : "previous", explorer.Editor.KeyText);
    });

    private sealed class Clipboard : IClipboardService
    {
        public Task SetTextAsync(string text, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
    private sealed class DelayedBrowse : IKeyBrowser, IKeyBrowseSession
    {
        public TaskCompletionSource<ValueRecord?> Value { get; } = new();
        public long BrowseId => 1;
        public KeyQuery Query => KeyQuery.All;
        public SnapshotId? Snapshot => null;
        public ulong ViewSequence => 1;
        public int PageSize => 200;
        public KeyBrowseStats Stats => new(1, 1, 1, 1, null);
        public Task<IKeyBrowseSession> StartAsync(KeyQuery query, SnapshotId? snapshot, int pageSize, CancellationToken cancellationToken = default) => Task.FromResult<IKeyBrowseSession>(this);
        public Task<KeyPage> FirstAsync(CancellationToken cancellationToken = default) => Task.FromResult(new KeyPage(1, 1, 1, [new(1, "late"u8.ToArray(), 1, 5, "stale"u8.ToArray())], false, false, PageDirection.Forward));
        public Task<KeyPage> LastAsync(CancellationToken cancellationToken = default) => FirstAsync(cancellationToken);
        public Task<KeyPage> NextAsync(CancellationToken cancellationToken = default) => FirstAsync(cancellationToken);
        public Task<KeyPage> PreviousAsync(CancellationToken cancellationToken = default) => FirstAsync(cancellationToken);
        public Task<KeyPage> SeekAsync(ReadOnlyMemory<byte> target, CancellationToken cancellationToken = default) => FirstAsync(cancellationToken);
        public Task<ValueRecord?> ReadValueAsync(ReadOnlyMemory<byte> key, CancellationToken cancellationToken = default) => Value.Task;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
