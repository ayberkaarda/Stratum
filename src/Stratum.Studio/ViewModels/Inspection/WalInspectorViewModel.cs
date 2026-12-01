using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Stratum.Studio.Controls;
using Stratum.Studio.Services.Formatting;
using Stratum.Studio.Services.Inspection;
using Stratum.Studio.Services.Navigation;
using Stratum.Studio.Services.Sessions;
using Stratum.Studio.Services.Ui;
using Stratum.Studio.ViewModels.Shell;

namespace Stratum.Studio.ViewModels.Inspection;

internal sealed partial class WalInspectorViewModel : PageViewModel, IAsyncDisposable
{
    private readonly ILogInspector _inspector;
    private readonly IFilePicker _files;
    private readonly IFileSaver _saver;
    private readonly IDatabaseSession _session;
    private ILogInspectionSession? _inspection;
    private CancellationTokenSource? _open;
    private CancellationTokenSource? _record;
    private bool _disposed;
    private bool _loadingLive;
    public string LiveCaption => _session.Status.IsOpen ? $"{_session.Status.Session!.Name}, live" : "no database open";
    public ObservableCollection<LogFileItemViewModel> LiveFiles { get; } = [];
    public ObservableCollection<LogFileItemViewModel> StandaloneFiles { get; } = [];
    [ObservableProperty] public partial LogFileItemViewModel? SelectedFile { get; set; }
    [ObservableProperty] public partial InspectorState State { get; private set; }
    [ObservableProperty] public partial BadgeViewModel? HeadlineBadge { get; private set; }
    [ObservableProperty] public partial string? Headline { get; private set; }
    [ObservableProperty] public partial string? HeadlineDetail { get; private set; }
    [ObservableProperty] public partial IReadOnlyList<LogBlockSegment> BlockMap { get; private set; } = [];
    [ObservableProperty] public partial string BlockMapCaption { get; private set; } = string.Empty;
    [ObservableProperty] public partial IReadOnlyList<LogRecordRowViewModel> Records { get; private set; } = [];
    [ObservableProperty] public partial string RecordsCaption { get; private set; } = string.Empty;
    [ObservableProperty] public partial LogRecordRowViewModel? SelectedRecord { get; set; }
    [ObservableProperty] public partial BatchViewModel? Batch { get; private set; }
    [ObservableProperty] public partial VersionEditViewModel? Edit { get; private set; }
    [ObservableProperty] public partial string? ErrorMessage { get; private set; }
    [ObservableProperty] public partial bool IsBusy { get; private set; }
    public WalInspectorViewModel(ILogInspector inspector, IFilePicker files, IFileSaver saver, IDatabaseSession session, INavigationService navigation) : base(PageKey.WalInspector)
    { _inspector = inspector; _files = files; _saver = saver; _session = session; ArgumentNullException.ThrowIfNull(navigation); session.StatusChanged += SessionChanged; }
    private void SessionChanged(object? sender, EventArgs args)
    {
        OnPropertyChanged(nameof(LiveCaption));
        if (_session.Status.IsOpen) { _ = RefreshAsync(CancellationToken.None); }
        if (!_session.Status.IsOpen)
        {
            LiveFiles.Clear();
            if (_loadingLive || _inspection is { Overview.File.Role: not LogFileRole.Standalone }) { VerifyCommand.Cancel(); _open?.Cancel(); _record?.Cancel(); _ = CloseLiveAsync(); }
        }
    }
    private async Task CloseLiveAsync() { await ReleaseAsync(); SelectedFile = null; Clear(); }
    private void Clear()
    { State = InspectorState.Empty; IsBusy = false; Headline = null; HeadlineDetail = null; HeadlineBadge = null; BlockMap = []; Records = []; SelectedRecord = null; Batch = null; Edit = null; BlockMapCaption = string.Empty; RecordsCaption = string.Empty; }
    private static LogFileItemViewModel FileRow(LogFileItem file) => new(file, file.FileName,
        file.Role switch { LogFileRole.ActiveWal => "WAL \u00b7 active segment", LogFileRole.ImmutableWal => file.FlushJobId is { } job ? $"WAL \u00b7 flush #{job} pending" : "WAL \u00b7 immutable", LogFileRole.Manifest => "manifest", _ => Path.GetFileName(Path.GetDirectoryName(file.FilePath)) ?? string.Empty },
        DisplayFormat.Bytes(file.Bytes), new(file.Role == LogFileRole.ActiveWal ? "active" : file.FlushJobId is not null ? "flushing" : "Valid", file.Role == LogFileRole.ActiveWal ? BadgeKind.Accent : file.FlushJobId is not null ? BadgeKind.Flush : BadgeKind.Valid));
    partial void OnSelectedFileChanged(LogFileItemViewModel? value) { if (value is not null) { _ = OpenAsync(value.Model, CancellationToken.None); } }
    private async Task OpenAsync(LogFileItem file, CancellationToken ct)
    {
        VerifyCommand.Cancel(); _open?.Cancel(); _open?.Dispose(); _open = CancellationTokenSource.CreateLinkedTokenSource(ct); CancellationToken token = _open.Token;
        _record?.Cancel(); await ReleaseAsync(); Clear(); State = InspectorState.Loading; IsBusy = true; ErrorMessage = null; long id = _session.Status.Session?.SessionId ?? 0;
        _loadingLive = file.Role != LogFileRole.Standalone;
        try
        {
            InspectionOutcome<ILogInspectionSession> outcome = file.Role == LogFileRole.Standalone ? await _inspector.OpenFileAsync(file.FilePath, token) : await _inspector.OpenLiveAsync(file, token);
            if (_disposed || token.IsCancellationRequested || file.Role != LogFileRole.Standalone && (id != _session.Status.Session?.SessionId || !_session.Status.IsOpen)) { if (outcome.Value is { } late) { await late.DisposeAsync(); } return; }
            if (outcome.Value is null) { State = InspectorState.Failed; ErrorMessage = outcome.Failure?.Message; return; }
            _inspection = outcome.Value; Populate(outcome.Value.Overview); State = InspectorState.Loaded;
            if (file.Role == LogFileRole.Standalone)
            {
                LogFileItemViewModel? existing = StandaloneFiles.FirstOrDefault(row => row.Model.FilePath == file.FilePath);
                if (existing is not null) { StandaloneFiles.Remove(existing); }
                if (StandaloneFiles.Count == 16) { StandaloneFiles.RemoveAt(15); }
                StandaloneFiles.Insert(0, FileRow(outcome.Value.Overview.File) with { State = HeadlineBadge! });
            }
        }
        catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or NotSupportedException or IOException or StratumException or OperationCanceledException or ObjectDisposedException) { if (!token.IsCancellationRequested) { State = InspectorState.Failed; ErrorMessage = error.Message; } }
        finally { if (!token.IsCancellationRequested) { IsBusy = false; } }
    }
    private void Populate(LogOverview overview)
    {
        bool torn = overview.Records.Any(r => r.TornTail); bool invalid = overview.Findings.Any(f => f.Severity == FindingSeverity.Error) || overview.Records.Any(r => r.Checksum == ChecksumStatus.Invalid);
        HeadlineBadge = new(torn ? "Torn tail" : invalid ? "Invalid" : "Valid", torn ? BadgeKind.Slowdown : invalid ? BadgeKind.Corruption : BadgeKind.Valid);
        Headline = overview.DiscardOffset is { } offset ? $"Recovery would discard the last {DisplayFormat.Count(overview.DiscardBytes)} bytes from offset {DisplayFormat.Count(offset)}" : $"{DisplayFormat.Count(overview.Records.Count)} records captured";
        HeadlineDetail = overview.RecordsTruncated ? "Record limit reached; the list is incomplete." : $"{DisplayFormat.Count(overview.CapturedBytes)} bytes \u00b7 {overview.Findings.Count} findings";
        BlockMap = overview.BlockMap; BlockMapCaption = $"{(overview.CapturedBytes + 32767) / 32768} blocks \u00b7 {overview.Records.Sum(r => r.Fragments.Count)} fragments";
        Records = overview.Records.Select(record => new LogRecordRowViewModel(record, DisplayFormat.Count(record.Offset), DisplayFormat.Bytes(record.PhysicalBytes), record.TornTail ? "cut off" : string.Join(" ", record.Fragments.Select(f => f.Kind == FragmentKind.Full ? "Full" : f.Kind.ToString()[..1])), record.FirstSequence is { } sequence ? DisplayFormat.Count(sequence) : "\u2013", DisplayFormat.Count(record.EntryCount), InspectionPresentation.Checksum(record.Checksum))).ToArray();
        RecordsCaption = $"{DisplayFormat.Count(Records.Count)} records{(overview.RecordsTruncated ? " \u00b7 truncated" : string.Empty)}";
    }
    partial void OnSelectedRecordChanged(LogRecordRowViewModel? value)
    {
        _record?.Cancel(); _record?.Dispose(); _record = new(); Batch = null; Edit = null;
        if (value is not null && _inspection is { } inspection) { _ = LoadRecordAsync(inspection, value, _record.Token); }
    }
    private async Task LoadRecordAsync(ILogInspectionSession inspection, LogRecordRowViewModel row, CancellationToken ct)
    {
        try
        {
            if (inspection.Overview.File.Kind == LogKind.Wal)
            {
                IReadOnlyList<LogEntryInfo> entries = await inspection.ReadEntriesAsync(row.Model.Ordinal, ct);
                if (ct.IsCancellationRequested || _disposed || inspection != _inspection) { return; }
                Batch = new($"Batch at {row.Offset}", InspectionPresentation.Checksum(row.Model.Checksum), $"{entries.Count} operations \u00b7 sequence {row.FirstSequence}", entries.Select(e => new BatchEntryRowViewModel(DisplayFormat.Count(e.Ordinal), InspectionPresentation.Type(e.Type), InspectionPresentation.Bytes(e.Key), DisplayFormat.Bytes(e.Value.Length), e.Type == EntryType.Delete)).ToArray());
            }
            else
            {
                VersionEditInfo? edit = await inspection.ReadVersionEditAsync(row.Model.Ordinal, ct);
                if (ct.IsCancellationRequested || _disposed || inspection != _inspection || edit is null) { return; }
                Edit = new(edit.IsSnapshot ? "Version snapshot" : "Version edit", [new("Log number", edit.LogNumber?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "\u2013", null), new("Last sequence", edit.LastSequence?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "\u2013", null), new("Next file", edit.NextFileNumber?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "\u2013", null), new("Comparer", edit.ComparerName ?? "\u2013", null), new("Prefix extractor", edit.PrefixExtractorName ?? "\u2013", null)], edit.Added.Select(f => $"L{f.Level} \u00b7 {f.Number:D6}.sst \u00b7 {DisplayFormat.Bytes(f.Bytes)}").ToArray(), edit.Removed.Select(f => $"L{f.Level} \u00b7 {f.Number:D6}.sst").ToArray());
            }
        }
        catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or NotSupportedException or IOException or StratumException or OperationCanceledException or ObjectDisposedException) { if (!ct.IsCancellationRequested) { ErrorMessage = error.Message; } }
    }
    [RelayCommand]
    private async Task OpenFileAsync(CancellationToken cancellationToken)
    {
        string? path = await _files.PickFileAsync("Open WAL or manifest", [new("Log", ["*.log", "MANIFEST-*"])], cancellationToken);
        if (path is null) { return; }
        LogFileItem file = new(path, Path.GetFileName(path), Path.GetFileName(path).StartsWith("MANIFEST-", StringComparison.Ordinal) ? LogKind.Manifest : LogKind.Wal, LogFileRole.Standalone, null, 0, null);

        await OpenAsync(file, cancellationToken);
    }
    [RelayCommand(IncludeCancelCommand = true)]
    private async Task VerifyAsync(CancellationToken cancellationToken)
    {
        if (_inspection is not { } inspection) { return; }
        IsBusy = true; ErrorMessage = null;
        try
        {
            VerifyResult result = await inspection.VerifyAsync(cancellationToken);
            if (_disposed || inspection != _inspection) { return; }
            HeadlineBadge = new(result.Complete ? result.IsValid ? "Valid" : "Invalid" : "Incomplete", result.Complete && result.IsValid ? BadgeKind.Valid : BadgeKind.Corruption);
            HeadlineDetail = $"{result.Findings.Count} findings \u00b7 {DisplayFormat.Bytes(result.BytesChecked)} checked";
            _verified = result.Findings;
        }
        catch (OperationCanceledException) { HeadlineBadge = null; }
        catch (Exception error) { HeadlineBadge = null; ErrorMessage = error.Message; }
        finally { IsBusy = false; }
    }
    private IReadOnlyList<FindingInfo>? _verified;
    [RelayCommand]
    private async Task ExportFindingsAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (_inspection is not { } inspection) { return; }
            await using Stream? stream = await _saver.CreateAsync("Export findings", "log-findings.json", new("JSON", ["*.json"]), cancellationToken); if (stream is null) { return; }
            using Utf8JsonWriter writer = new(stream, new() { Indented = true }); writer.WriteStartObject(); writer.WriteString("file", inspection.Overview.File.FileName); writer.WriteStartArray("findings");
            foreach (FindingInfo finding in _verified ?? inspection.Overview.Findings)
            {
                writer.WriteStartObject(); writer.WriteString("severity", finding.Severity.ToString()); writer.WriteString("code", finding.Code); writer.WriteString("file", Path.GetFileName(finding.FileName)); writer.WriteNumber("offset", finding.Offset); writer.WriteNumber("length", finding.Length); writer.WriteString("message", finding.Message); writer.WriteEndObject();
            }
            writer.WriteEndArray(); writer.WriteEndObject(); await writer.FlushAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception error) { ErrorMessage = error.Message; }
    }
    [RelayCommand]
    private async Task RefreshAsync(CancellationToken cancellationToken)
    {
        try
        {
            IReadOnlyList<LogFileItem> files = await _inspector.ListLiveAsync(cancellationToken); if (_disposed) { return; }
            LiveFiles.Clear(); foreach (LogFileItem file in files) { LiveFiles.Add(FileRow(file)); }
            OnPropertyChanged(nameof(LiveCaption));
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { ErrorMessage = error.Message; }
    }
    public override async Task OnNavigatedToAsync(object? parameter, CancellationToken cancellationToken)
    {
        await RefreshAsync(cancellationToken);
        if (parameter is LogTarget.Path path) { await OpenAsync(new(path.FilePath, Path.GetFileName(path.FilePath), Path.GetFileName(path.FilePath).StartsWith("MANIFEST-", StringComparison.Ordinal) ? LogKind.Manifest : LogKind.Wal, LogFileRole.Standalone, null, 0, null), cancellationToken); }
        if (parameter is LogTarget.Live live) { LogFileItemViewModel? row = LiveFiles.FirstOrDefault(f => live.WalNumber is { } number ? f.Model.Number == number && f.Model.Kind == LogKind.Wal : f.Model.Kind == LogKind.Manifest); if (row is not null) { await OpenAsync(row.Model, cancellationToken); } }
    }
    private async Task ReleaseAsync() { ILogInspectionSession? old = _inspection; _inspection = null; _verified = null; if (old is not null) { try { await old.DisposeAsync(); } catch (Exception error) { ErrorMessage = error.Message; } } }
    public async ValueTask DisposeAsync() { _disposed = true; _session.StatusChanged -= SessionChanged; VerifyCommand.Cancel(); _open?.Cancel(); _record?.Cancel(); VerifyCommand.Cancel(); await ReleaseAsync(); _open?.Dispose(); _record?.Dispose(); }
}
