using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Stratum.Studio.Services.Encoding;
using Stratum.Studio.Services.Engine;
using Stratum.Studio.Services.Formatting;
using Stratum.Studio.Services.Keys;
using Stratum.Studio.Services.Navigation;
using Stratum.Studio.Services.Sessions;
using Stratum.Studio.Services.Snapshots;
using Stratum.Studio.Services.Ui;
using Stratum.Studio.Services.Writes;

namespace Stratum.Studio.ViewModels.Keys;

internal sealed class SnapshotChoiceViewModel(SnapshotId? id, string text) : ObservableObject
{
    public SnapshotId? Id { get; } = id;
    private string _text = text;
    public string Text { get => _text; set => SetProperty(ref _text, value); }
}
internal sealed record KeyRowViewModel(KeyRow Model, string OrdinalText, string KeyText, string SequenceText, string SizeText, string ValuePreviewText);
internal sealed partial class KeyExplorerViewModel : PageViewModel, IAsyncDisposable
{
    public const int PageSize = 200;
    private readonly IKeyBrowser _browser;
    private readonly ISnapshotService _snapshots;
    private readonly IEngineMonitor _monitor;
    private readonly IDatabaseSession _session;
    private readonly IClipboardService _clipboard;
    private readonly object _loadsGate = new();
    private CancellationTokenSource? _loads = new();
    private bool _active = true;
    private IKeyBrowseSession? _browse;
    private KeyPage? _page;
    private long _generation;
    private long _valueRequest;
    private long _lastPageRequest;
    private bool _disposed;
    private bool _selectionCleared;
    private readonly Func<bool> _hasPendingWork;
    [ObservableProperty] public partial KeyScanMode ScanMode { get; set; }
    [ObservableProperty] public partial ByteEncoding KeyEncoding { get; set; }
    [ObservableProperty] public partial string LowerBoundText { get; set; } = string.Empty;
    [ObservableProperty] public partial string UpperBoundText { get; set; } = string.Empty;
    [ObservableProperty] public partial string PrefixText { get; set; } = string.Empty;
    [ObservableProperty] public partial string SeekText { get; set; } = string.Empty;
    [ObservableProperty] public partial string? QueryError { get; private set; }
    public ObservableCollection<SnapshotChoiceViewModel> SnapshotChoices { get; } = [];
    [ObservableProperty] public partial SnapshotChoiceViewModel? SelectedSnapshot { get; set; } = new(null, "current");
    public ObservableCollection<KeyRowViewModel> Rows { get; } = [];
    [ObservableProperty] public partial KeyRowViewModel? SelectedRow { get; set; }
    [ObservableProperty] public partial string PageText { get; private set; } = string.Empty;
    [ObservableProperty] public partial string CacheText { get; private set; } = string.Empty;
    [ObservableProperty] public partial string IteratorText { get; private set; } = string.Empty;
    public string EncodingNote => KeyEncoding == ByteEncoding.Utf8 ? "keys shown as UTF-8; invalid sequences fall back to hex" : "keys shown as hex";
    [ObservableProperty] public partial bool IsLoading { get; private set; }
    public bool IsBusy => IsLoading;
    [ObservableProperty] public partial string? ErrorMessage { get; private set; }
    public ValueEditorViewModel Editor { get; }
    public PendingBatchViewModel Batch { get; }

    public KeyExplorerViewModel(IKeyBrowser browser, IKeyWriter writer, ISnapshotService snapshots, IEngineMonitor monitor, IDatabaseSession session, IClipboardService clipboard) : base(PageKey.KeyExplorer)
    {
        _browser = browser; _snapshots = snapshots; _monitor = monitor; _session = session; _clipboard = clipboard;
        Batch = new(writer, RefreshAfterWriteAsync, () => _session.Status.Session?.SessionId ?? 0); Editor = new(writer, Batch, RefreshAfterWriteAsync, () => _session.Status.Session?.SessionId ?? 0);
        _hasPendingWork = () => Batch.Operations.Count > 0;
        PendingWorkInteraction.For(session).Register(_hasPendingWork, Batch.TryApplyAsync, () => Batch.ClearCommand.Execute(null), () => Batch.ErrorMessage);
        snapshots.Changed += ChoicesChanged; monitor.StatusChanged += ChoicesChanged; session.StatusChanged += SessionChanged;
        ChoicesChanged(this, EventArgs.Empty); SetWriteContext();
    }
    partial void OnScanModeChanged(KeyScanMode value) => ValidateQuery();
    partial void OnKeyEncodingChanged(ByteEncoding value)
    {
        ValidateQuery(); OnPropertyChanged(nameof(EncodingNote));
        if (_page is { } page) { Display(page); }
        SetWriteContext();
    }
    partial void OnLowerBoundTextChanged(string value) => ValidateQuery();
    partial void OnUpperBoundTextChanged(string value) => ValidateQuery();
    partial void OnPrefixTextChanged(string value) => ValidateQuery();
    partial void OnSeekTextChanged(string value) => ValidateQuery();
    partial void OnSelectedSnapshotChanged(SnapshotChoiceViewModel? value)
    {
        if (value is null) { _selectionCleared = true; }
        SetWriteContext();
    }
    partial void OnSelectedRowChanged(KeyRowViewModel? value)
    {
        long request = ++_valueRequest;
        Editor.InvalidateLoad();
        CopyKeyCommand.NotifyCanExecuteChanged();
        if (Editor.IsEditing) { return; }
        if (value is null) { Editor.Load(null); return; }
        _ = LoadValueAsync(value.Model.Key, request);
    }
    private async Task LoadValueAsync(ReadOnlyMemory<byte> key, long request)
    {
        IKeyBrowseSession? browse = _browse;
        if (browse is null) { return; }
        CancellationToken token = LoadToken;
        long generation = _generation;
        long editorVersion = Editor.LoadVersion;
        long sessionId = _session.Status.Session?.SessionId ?? 0;
        try
        {
            ValueRecord? value = await browse.ReadValueAsync(key, token);
            if (!Editor.IsEditing && editorVersion == Editor.LoadVersion && !_disposed && generation == _generation && request == _valueRequest && sessionId == _session.Status.Session?.SessionId) { await Editor.LoadAsync(value, token); }
        }
        catch (Exception error) when (error is OperationCanceledException or InvalidOperationException or IOException)
        {
            if (generation == _generation && request == _valueRequest && !_disposed) { ErrorMessage = error.Message; }
        }
    }
    private void ChoicesChanged(object? sender, EventArgs args)
    {
        if (_disposed) { return; }
        SnapshotId? selected = SelectedSnapshot?.Id;
        List<SnapshotChoiceViewModel> choices = [new(null, $"current \u00b7 seq {DisplayFormat.Count(_monitor.Current?.VisibleSequence ?? 0)}")];
        choices.AddRange(_snapshots.Snapshots.Select(snapshot => new SnapshotChoiceViewModel(snapshot.Id, $"{snapshot.Label} \u00b7 seq {DisplayFormat.Count(snapshot.Sequence)}")));
        for (int index = SnapshotChoices.Count - 1; index >= 0; index--) { if (!choices.Any(choice => choice.Id == SnapshotChoices[index].Id)) { SnapshotChoices.RemoveAt(index); } }
        for (int index = 0; index < choices.Count; index++)
        {
            SnapshotChoiceViewModel choice = choices[index];
            SnapshotChoiceViewModel? existing = SnapshotChoices.FirstOrDefault(item => item.Id == choice.Id);
            if (existing is null) { SnapshotChoices.Insert(index, choice); }
            else { existing.Text = choice.Text; if (SnapshotChoices.IndexOf(existing) != index) { SnapshotChoices.Move(SnapshotChoices.IndexOf(existing), index); } }
        }
        SelectedSnapshot = SnapshotChoices.FirstOrDefault(choice => choice.Id == selected) ?? (selected is not null ? SelectedSnapshot : SnapshotChoices[0]);
    }
    private void SessionChanged(object? sender, EventArgs args)
    {
        if (_disposed || !_active) { return; }
        SetWriteContext();
        if (!_session.Status.IsOpen)
        {
            ++_generation; ++_valueRequest; ReplaceLoads(new());
            IKeyBrowseSession? browse = _browse; _browse = null; _page = null;
            Rows.Clear(); SelectedRow = null; Editor.Load(null); IsLoading = false; PageText = string.Empty; NotifyCommands();
            if (browse is not null) { _ = ReleaseBrowseAsync(browse); }
        }
    }
    private async Task ReleaseBrowseAsync(IKeyBrowseSession browse)
    {
        try { await browse.DisposeAsync(); }
        catch (Exception error) { if (!_disposed) { ErrorMessage = error.Message; } }
    }
    private void SetWriteContext()
    {
        bool writable = _session.Status.IsOpen && _session.Status.Session?.IsReadOnly == false && SelectedSnapshot?.Id is null && (_browse is null || _browse.Snapshot is null);
        Editor.SetContext(writable, SelectedSnapshot?.Id is null ? "current" : SelectedSnapshot?.Text ?? "current", KeyEncoding);
        Batch.SetCanWrite(writable);
    }
    private KeyQuery? ValidateQuery()
    {
        QueryError = null;
        ReadOnlyMemory<byte>? Parse(string text, bool optional)
        {
            if (optional && text.Length == 0) { return null; }
            if (!ByteText.TryParse(text, KeyEncoding, out byte[] bytes, out string? error)) { QueryError ??= error; return null; }
            return bytes;
        }
        KeyQuery query = ScanMode switch
        {
            KeyScanMode.Range => new(ScanMode, Parse(LowerBoundText, true), Parse(UpperBoundText, true), null, null),
            KeyScanMode.Prefix => new(ScanMode, null, null, Parse(PrefixText, false), null),
            _ => new(ScanMode, null, null, null, Parse(SeekText, false)),
        };
        return QueryError is null ? query : null;
    }
    private bool CanPrevious() => !IsLoading && _page?.HasPrevious == true;
    private bool CanNext() => !IsLoading && _page?.HasNext == true;
    private bool CanCopy() => SelectedRow is not null;
    private void NotifyCommands() { PreviousPageCommand.NotifyCanExecuteChanged(); NextPageCommand.NotifyCanExecuteChanged(); CopyKeyCommand.NotifyCanExecuteChanged(); OnPropertyChanged(nameof(IsBusy)); }
    [RelayCommand]
    private Task ScanAsync(CancellationToken cancellationToken) => RunAsync(async token =>
    {
        if (ValidateQuery() is not { } query) { return; }
        await ReplaceBrowseAsync(query, token);
        if (_browse is { } browse) { Apply(await browse.FirstAsync(token)); }
    }, cancellationToken, true);
    private async Task ReplaceBrowseAsync(KeyQuery query, CancellationToken token)
    {
        if (SelectedSnapshot is null || _selectionCleared)
        {
            _selectionCleared = false;
            SelectedSnapshot = SnapshotChoices[0];
            ErrorMessage = "The selected snapshot was removed; showing the live view.";
        }
        SnapshotId? snapshot = SelectedSnapshot?.Id;
        IKeyBrowseSession? old = _browse; _browse = null;
        if (old is not null) { await old.DisposeAsync(); }
        long generation = _generation;
        IKeyBrowseSession browse = await _browser.StartAsync(query, snapshot, PageSize, token);
        if (generation != _generation || _disposed) { await browse.DisposeAsync(); return; }
        _browse = browse; _lastPageRequest = 0; SetWriteContext();
    }
    [RelayCommand] private Task FirstPageAsync(CancellationToken cancellationToken) => PageAsync((browse, token) => browse.FirstAsync(token), cancellationToken);
    [RelayCommand(CanExecute = nameof(CanPrevious))] private Task PreviousPageAsync(CancellationToken cancellationToken) => PageAsync((browse, token) => browse.PreviousAsync(token), cancellationToken);
    [RelayCommand(CanExecute = nameof(CanNext))] private Task NextPageAsync(CancellationToken cancellationToken) => PageAsync((browse, token) => browse.NextAsync(token), cancellationToken);
    [RelayCommand] private Task LastPageAsync(CancellationToken cancellationToken) => PageAsync((browse, token) => browse.LastAsync(token), cancellationToken);
    private Task PageAsync(Func<IKeyBrowseSession, CancellationToken, Task<KeyPage>> load, CancellationToken cancellationToken) => RunAsync(async token => { if (_browse is { } browse) { Apply(await load(browse, token)); } }, cancellationToken);
    private void Apply(KeyPage page)
    {
        if (_browse?.BrowseId != page.BrowseId || page.RequestId <= _lastPageRequest || _disposed || !_session.Status.IsOpen || (page.SessionId != 0 && page.SessionId != _session.Status.Session?.SessionId)) { return; }
        _lastPageRequest = page.RequestId; _page = page; Display(page);
    }
    private void Display(KeyPage page)
    {
        Rows.Clear(); SelectedRow = null;
        foreach (KeyRow row in page.Rows) { Rows.Add(new(row, row.Ordinal?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty, ByteText.Format(row.Key.Span, KeyEncoding), DisplayFormat.Count(row.Sequence), DisplayFormat.Bytes(row.ValueSize), ByteText.Preview(row.ValuePreview.Span, ByteEncoding.Utf8))); }
        string direction = page.Direction == PageDirection.Forward ? "forward" : "backward";
        PageText = page.PageNumber is { } number && page.Rows.Count > 0 ? $"page {number} \u00b7 rows {page.Rows[0].Ordinal}\u2013{page.Rows[^1].Ordinal} \u00b7 {direction} iterator" : $"rows from seek \u00b7 {direction} iterator";
        if (_browse is { } browse)
        {
            KeyBrowseStats stats = browse.Stats;
            CacheText = $"pages {stats.FirstCachedPage}\u2013{stats.LastCachedPage} cached \u00b7 {DisplayFormat.Count(stats.DecodedKeys)} keys decoded";
            IteratorText = stats.IteratorMoveMedian is { } median ? $"iterator move p50 {median.TotalMicroseconds:0} \u00b5s" : "iterator move p50 unavailable";
        }
        NotifyCommands();
    }
    private async Task RunAsync(Func<CancellationToken, Task> action, CancellationToken cancellationToken, bool replace = false)
    {
        if (_disposed || !_active) { return; }
        if (replace) { ++_generation; ReplaceLoads(new()); }
        long generation = _generation;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, LoadToken);
        IsLoading = true; ErrorMessage = null; NotifyCommands();
        try { await action(linked.Token); }
        catch (Exception error) when (error is IOException or InvalidOperationException or OperationCanceledException or ArgumentException)
        {
            if (generation == _generation && !_disposed) { ErrorMessage = error.Message; }
        }
        finally { if (generation == _generation && !_disposed) { IsLoading = false; NotifyCommands(); } }
    }
    [RelayCommand(CanExecute = nameof(CanCopy))] private Task CopyKeyAsync(CancellationToken cancellationToken) => RunAsync(async token => { if (SelectedRow is { } row) { await _clipboard.SetTextAsync(row.KeyText, token); } }, cancellationToken);
    private Task RefreshAfterWriteAsync() => RunAsync(async token =>
    {
        if (SelectedSnapshot?.Id is not null || _browse is null) { return; }
        KeyQuery query = _browse.Query;
        ReadOnlyMemory<byte>? anchor = _page?.Rows.Count > 0 ? _page.Rows[0].Key : null;
        await ReplaceBrowseAsync(query, token);
        if (_browse is not { } browse) { return; }
        KeyPage page = anchor is { } key ? await browse.SeekAsync(key, token) : await browse.FirstAsync(token);
        Apply(page);
    }, CancellationToken.None, true);
    public override async Task OnNavigatedToAsync(object? parameter, CancellationToken cancellationToken = default)
    {
        if (_disposed) { return; }
        _active = true;
        if (parameter is SnapshotId id) { SelectedSnapshot = SnapshotChoices.FirstOrDefault(choice => choice.Id == id) ?? SelectedSnapshot; }
        await ScanAsync(cancellationToken);
    }
    public override async Task OnNavigatedFromAsync()
    {
        _active = false;
        ++_generation; ++_valueRequest; ReplaceLoads(null);
        IKeyBrowseSession? browse = _browse; _browse = null;
        if (browse is not null) { await browse.DisposeAsync(); }
        Rows.Clear(); SelectedRow = null; IsLoading = false;
    }
    public async ValueTask DisposeAsync()
    {
        if (_disposed) { return; }
        _disposed = true;
        _snapshots.Changed -= ChoicesChanged; _monitor.StatusChanged -= ChoicesChanged; _session.StatusChanged -= SessionChanged;
        PendingWorkInteraction.For(_session).Unregister(_hasPendingWork);
        await OnNavigatedFromAsync();
    }
    private void ReplaceLoads(CancellationTokenSource? replacement)
    {
        CancellationTokenSource? previous;
        lock (_loadsGate) { previous = Interlocked.Exchange(ref _loads, replacement); }
        if (previous is null) { return; }
        try { previous.Cancel(); }
        finally { previous.Dispose(); }
    }
    private CancellationToken LoadToken
    {
        get
        {
            lock (_loadsGate) { return _loads?.Token ?? new CancellationToken(true); }
        }
    }
}
