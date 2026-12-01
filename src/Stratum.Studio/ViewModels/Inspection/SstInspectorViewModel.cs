using System.Collections.ObjectModel;
using System.Globalization;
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

internal sealed partial class SstInspectorViewModel : PageViewModel, IAsyncDisposable
{
    private readonly ISstInspector _inspector;
    private readonly IFilePicker _files;
    private readonly INavigationService _navigation;
    private readonly IDatabaseSession _session;
    private ISstInspectionSession? _inspection;
    private CancellationTokenSource? _open;
    private CancellationTokenSource? _block;
    private bool _disposed;
    private bool _loadingLive;
    [ObservableProperty] public partial InspectorState State { get; private set; }
    public new string Title => _inspection?.Overview.FileName ?? "SSTable inspector";
    public string? PathText => _inspection?.Overview.FilePath;
    public BadgeViewModel? LevelBadge => _inspection?.Overview.Level is { } level ? new($"L{level}", BadgeKind.Accent) : null;
    public BadgeViewModel? OriginBadge => _inspection is null ? null : new(IsLive ? "live, pinned by inspector" : "standalone, read-only", BadgeKind.Neutral);
    [ObservableProperty] public partial IReadOnlyList<FileLayoutSegment> Layout { get; private set; } = [];
    [ObservableProperty] public partial string LayoutCaption { get; private set; } = string.Empty;
    [ObservableProperty] public partial IReadOnlyList<KeyValueRowViewModel> Footer { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<KeyValueRowViewModel> Properties { get; private set; } = [];
    [ObservableProperty] public partial string PropertiesCaption { get; private set; } = string.Empty;
    [ObservableProperty] public partial IReadOnlyList<KeyValueRowViewModel> Bloom { get; private set; } = [];
    [ObservableProperty] public partial SstTab Tab { get; set; }
    [ObservableProperty] public partial IReadOnlyList<SstBlockRowViewModel> Blocks { get; private set; } = [];
    [ObservableProperty] public partial SstBlockRowViewModel? SelectedBlock { get; set; }
    [ObservableProperty] public partial string BlocksCaption { get; private set; } = string.Empty;
    public ObservableCollection<SstEntryRowViewModel> Entries { get; } = [];
    [ObservableProperty] public partial string EntriesCaption { get; private set; } = string.Empty;
    [ObservableProperty] public partial bool ShowValueBytes { get; set; }
    [ObservableProperty] public partial IReadOnlyList<SstIndexRowViewModel> Index { get; private set; } = [];
    public ObservableCollection<FindingRowViewModel> Findings { get; } = [];
    [ObservableProperty] public partial bool IsVerifying { get; private set; }
    [ObservableProperty] public partial BadgeViewModel? VerifyBadge { get; private set; }
    [ObservableProperty] public partial bool IsBusy { get; private set; }
    [ObservableProperty] public partial string? ErrorMessage { get; private set; }
    public bool IsLive => _inspection?.Overview.Origin == InspectionOrigin.LiveFile;
    public SstInspectorViewModel(ISstInspector inspector, IFilePicker files, INavigationService navigation, IDatabaseSession session) : base(PageKey.SstInspector)
    { _inspector = inspector; _files = files; _navigation = navigation; _session = session; session.StatusChanged += SessionChanged; }
    private void SessionChanged(object? sender, EventArgs args) { if (!_session.Status.IsOpen && (IsLive || _loadingLive)) { VerifyCommand.Cancel(); _open?.Cancel(); _block?.Cancel(); _ = ReleaseLiveAsync(); } }
    private async Task ReleaseLiveAsync() { await ReleaseAsync(); Clear(); }
    private void Clear()
    {
        State = InspectorState.Empty; IsBusy = false; SelectedBlock = null; Blocks = []; Index = []; Layout = []; Footer = []; Properties = []; Bloom = []; Entries.Clear(); Findings.Clear(); VerifyBadge = null;
        LayoutCaption = string.Empty; PropertiesCaption = string.Empty; BlocksCaption = string.Empty; EntriesCaption = string.Empty; NotifyIdentity();
    }
    private void NotifyIdentity() { OnPropertyChanged(nameof(Title)); OnPropertyChanged(nameof(PathText)); OnPropertyChanged(nameof(LevelBadge)); OnPropertyChanged(nameof(OriginBadge)); OnPropertyChanged(nameof(IsLive)); ShowInLsmCommand.NotifyCanExecuteChanged(); VerifyCommand.NotifyCanExecuteChanged(); }
    public override async Task OnNavigatedToAsync(object? parameter, CancellationToken cancellationToken)
    { if (parameter is SstTarget target) { await OpenAsync(target, cancellationToken); } }
    private async Task OpenAsync(SstTarget target, CancellationToken ct)
    {
        VerifyCommand.Cancel(); _open?.Cancel(); _open?.Dispose(); _open = CancellationTokenSource.CreateLinkedTokenSource(ct); CancellationToken token = _open.Token;
        _block?.Cancel(); await ReleaseAsync(); Clear(); State = InspectorState.Loading; IsBusy = true; ErrorMessage = null;
        _loadingLive = target is SstTarget.Live;
        long id = _session.Status.Session?.SessionId ?? 0;
        ISstInspectionSession? pending = null;
        try
        {
            InspectionOutcome<ISstInspectionSession> result = target is SstTarget.Live live ? await _inspector.OpenLiveAsync(live.FileNumber, token) : await _inspector.OpenFileAsync(((SstTarget.Path)target).FilePath, token);
            if (_disposed || token.IsCancellationRequested || target is SstTarget.Live && (id != _session.Status.Session?.SessionId || !_session.Status.IsOpen)) { if (result.Value is { } late) { await late.DisposeAsync(); } return; }
            if (result.Value is null) { State = InspectorState.Failed; ErrorMessage = result.Failure?.Message; return; }
            pending = result.Value;
            SstOverview overview = result.Value.Overview;
            (SstBlockRowViewModel[] Blocks, SstIndexRowViewModel[] Index, List<FileLayoutSegment> Layout) rows = await Task.Run(() => (Blocks: overview.Blocks.Select(block => new SstBlockRowViewModel(block, InspectionPresentation.Number(block.Ordinal), block.Kind.ToString(), InspectionPresentation.Number(block.Handle.Offset), DisplayFormat.Bytes(block.StoredBytes), DisplayFormat.Bytes(block.UncompressedBytes), string.Create(CultureInfo.InvariantCulture, $"{block.Ratio:0.##}\u00d7"), block.Compression.ToString(), InspectionPresentation.Checksum(block.Checksum))).ToArray(), Index: overview.Index.Select(entry => new SstIndexRowViewModel(entry, InspectionPresentation.Number(entry.Ordinal), InspectionPresentation.Bytes(entry.Separator), $"block {entry.BlockOrdinal} @ {InspectionPresentation.Number(entry.Block.Offset)}")).ToArray(), Layout: BuildLayout(overview, null)), token);
            if (_disposed || token.IsCancellationRequested) { return; }
            _inspection = result.Value; pending = null; Blocks = rows.Blocks; Index = rows.Index; Layout = rows.Layout; Populate(overview); State = InspectorState.Loaded; NotifyIdentity();
        }
        catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or NotSupportedException or IOException or StratumException or OperationCanceledException or ObjectDisposedException) { if (!token.IsCancellationRequested) { State = InspectorState.Failed; ErrorMessage = error.Message; } }
        finally { if (pending is not null) { await pending.DisposeAsync(); } if (!token.IsCancellationRequested) { IsBusy = false; } }
    }
    private void Populate(SstOverview overview)
    {
        SstPropertiesInfo p = overview.Properties;

        LayoutCaption = $"{DisplayFormat.Count(overview.CapturedBytes)} bytes \u00b7 format version {overview.Footer.FormatVersion} \u00b7 blocks in write order, each followed by a 5-byte trailer";
        Footer = [new("Format version", overview.Footer.FormatVersion.ToString(CultureInfo.InvariantCulture), null), new("Magic", $"0x{overview.Footer.Magic:X16}", overview.Footer.MagicMatches ? "matches" : "invalid"), new("Index", $"{DisplayFormat.Count(overview.Footer.Index.Offset)} + {DisplayFormat.Count(overview.Footer.Index.Length)}", null), new("Metaindex", $"{DisplayFormat.Count(overview.Footer.Metaindex.Offset)} + {DisplayFormat.Count(overview.Footer.Metaindex.Length)}", null)];
        Properties = [new("Entries", DisplayFormat.Count(p.Entries), null), new("Tombstones", DisplayFormat.Count(p.Tombstones), null), new("Smallest key", InspectionPresentation.Bytes(p.SmallestKey), null), new("Largest key", InspectionPresentation.Bytes(p.LargestKey), null), new("Smallest sequence", DisplayFormat.Count(p.SmallestSequence), null), new("Largest sequence", DisplayFormat.Count(p.LargestSequence), null), new("Raw key bytes", DisplayFormat.Count(p.RawKeyBytes), null), new("Raw value bytes", DisplayFormat.Count(p.RawValueBytes), null), new("Comparer", p.ComparerName, null), new("Compressor", p.CompressorName, null), new("Prefix extractor", p.PrefixExtractorName ?? "\u2013", null), new("Created", p.CreatedAt.ToString("u", CultureInfo.InvariantCulture), null), new("Data blocks", DisplayFormat.Count(p.DataBlocks), null), new("Filter bits/key", p.FilterBitsPerKey.ToString(CultureInfo.InvariantCulture), null)];
        PropertiesCaption = $"{p.RequiredPresent} of {p.RequiredTotal} required present";
        SstBloomInfo b = overview.Bloom;
        Bloom = [new("Key filter", $"{DisplayFormat.Bytes(b.KeyBits / 8)} \u00b7 {b.KeyProbes} probes", null), new("Prefix filter", $"{DisplayFormat.Bytes(b.PrefixBits / 8)} \u00b7 {b.PrefixProbes} probes", b.PrefixExtractorName), new("Expected false positive rate", b.ExpectedFalsePositiveRate?.ToString("P2", CultureInfo.InvariantCulture) ?? "\u2013", null)];

        long stored = overview.Blocks.Where(block => block.Kind == BlockKind.Data).Sum(block => block.StoredBytes); long uncompressed = overview.Blocks.Where(block => block.Kind == BlockKind.Data).Sum(block => block.UncompressedBytes);
        BlocksCaption = string.Create(CultureInfo.InvariantCulture, $"data ratio {(stored == 0 ? 0 : uncompressed / (double)stored):0.##}\u00d7 \u00b7 {overview.Blocks.Count(block => block.Kind == BlockKind.Data && block.Compression == BlockCompression.None)} block{(overview.Blocks.Count(block => block.Kind == BlockKind.Data && block.Compression == BlockCompression.None) == 1 ? "" : "s")} stored uncompressed");

    }
    partial void OnSelectedBlockChanged(SstBlockRowViewModel? value)
    {
        _block?.Cancel(); _block?.Dispose(); _block = new(); Entries.Clear();
        if (_inspection is { } current) { Layout = BuildLayout(current.Overview, value?.Model); }
        if (value is not null && _inspection is { } inspection && value.Model.Kind is not (BlockKind.KeyFilter or BlockKind.PrefixFilter)) { _ = LoadBlockAsync(inspection, value.Model.Ordinal, _block.Token); }
    }
    private static List<FileLayoutSegment> BuildLayout(SstOverview overview, SstBlockInfo? selected)
    {
        List<FileLayoutSegment> segments = [];
        SstBlockInfo[] data = overview.Blocks.Where(b => b.Kind == BlockKind.Data).OrderBy(b => b.Handle.Offset).ToArray();
        if (data.Length > 0)
        {
            long stored = data.Sum(b => b.StoredBytes);
            long raw = data.Sum(b => b.UncompressedBytes);
            string label = string.Create(CultureInfo.InvariantCulture, $"data blocks {DisplayFormat.Count(data[0].Ordinal)} \u2013 {DisplayFormat.Count(data[^1].Ordinal)} \u00b7 {stored / 1048576.0:0.00} MiB stored \u00b7 {raw / 1048576.0:0.0} MiB uncompressed");
            segments.Add(new(FileLayoutKind.Data, data[0].Handle.Offset, data[^1].Handle.Offset + data[^1].Handle.Length + 5 - data[0].Handle.Offset, label, false));
        }
        foreach (SstBlockInfo block in overview.Blocks.Where(b => b.Kind != BlockKind.Data))
        {
            string name = block.Kind switch { BlockKind.KeyFilter => "filter.key.xxh3", BlockKind.PrefixFilter => "filter.prefix.xxh3", _ => block.Kind.ToString().ToLowerInvariant() };
            segments.Add(new((FileLayoutKind)block.Kind, block.Handle.Offset, block.Handle.Length + 5, $"{name} @{DisplayFormat.Count(block.Handle.Offset)} \u00b7 {DisplayFormat.Count(block.StoredBytes)} B", selected?.Ordinal == block.Ordinal));
        }
        segments.Add(new(FileLayoutKind.Footer, overview.Footer.Footer.Offset, overview.Footer.Footer.Length, $"footer @{DisplayFormat.Count(overview.Footer.Footer.Offset)} \u00b7 {DisplayFormat.Count(overview.Footer.Footer.Length)} B", false));
        if (selected is { Kind: BlockKind.Data })
        {
            segments.Add(new(FileLayoutKind.Data, selected.Handle.Offset, selected.Handle.Length + 5, $"data block {DisplayFormat.Count(selected.Ordinal)}", true));
        }
        return segments;
    }
    private async Task LoadBlockAsync(ISstInspectionSession inspection, int ordinal, CancellationToken ct)
    {
        try
        {
            SstEntryPage page = await inspection.ReadBlockAsync(ordinal, cancellationToken: ct);
            if (_disposed || ct.IsCancellationRequested || inspection != _inspection) { return; }
            Entries.Clear(); foreach (SstEntryInfo entry in page.Entries) { Entries.Add(Entry(entry)); }
            EntriesCaption = $"{page.Entries.Count} entries \u00b7 decoded on demand{(page.IsComplete ? string.Empty : " \u00b7 limited to 512")}";
        }
        catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or NotSupportedException or IOException or StratumException or OperationCanceledException or ObjectDisposedException) { if (!ct.IsCancellationRequested) { ErrorMessage = error.Message; } }
    }
    private SstEntryRowViewModel Entry(SstEntryInfo entry) => new(entry, InspectionPresentation.Number(entry.Ordinal), InspectionPresentation.Bytes(entry.Key), DisplayFormat.Count(entry.Sequence), InspectionPresentation.Type(entry.Type), ShowValueBytes ? InspectionPresentation.Bytes(entry.Value) : DisplayFormat.Bytes(entry.Value.Length), entry.Type == EntryType.Delete);
    partial void OnShowValueBytesChanged(bool value) { SstEntryInfo[] entries = Entries.Select(row => row.Model).ToArray(); Entries.Clear(); foreach (SstEntryInfo entry in entries) { Entries.Add(Entry(entry)); } }
    [RelayCommand] private async Task OpenFileAsync(CancellationToken cancellationToken) { string? path = await _files.PickFileAsync("Open SSTable", [new("SSTable", ["*.sst"])], cancellationToken); if (path is not null) { await OpenAsync(new SstTarget.Path(path), cancellationToken); } }
    private bool CanVerify() => _inspection is not null && !IsVerifying;
    [RelayCommand(CanExecute = nameof(CanVerify), IncludeCancelCommand = true)]
    private async Task VerifyAsync(CancellationToken cancellationToken)
    {
        if (_inspection is not { } inspection) { return; }
        IsVerifying = true; VerifyCommand.NotifyCanExecuteChanged(); VerifyBadge = new($"Verifying {inspection.Overview.Blocks.Count} blocks", BadgeKind.Accent);
        try
        {
            VerifyResult result = await inspection.VerifyAsync(cancellationToken); if (_disposed || inspection != _inspection) { return; }
            Findings.Clear(); foreach (FindingInfo finding in result.Findings) { Findings.Add(InspectionPresentation.Finding(finding)); }
            int invalid = result.Findings.Count(f => f.Severity == FindingSeverity.Error); VerifyBadge = new(result.Complete ? $"{invalid} invalid" : "Verification incomplete", result.IsValid && result.Complete ? BadgeKind.Valid : BadgeKind.Corruption);
        }
        catch (OperationCanceledException) { VerifyBadge = null; }
        catch (Exception error) { VerifyBadge = null; ErrorMessage = error.Message; }
        finally { IsVerifying = false; VerifyCommand.NotifyCanExecuteChanged(); }
    }
    [RelayCommand(CanExecute = nameof(IsLive))] private async Task ShowInLsmAsync(CancellationToken cancellationToken) => await _navigation.NavigateAsync(PageKey.LsmTree, _inspection?.Overview.FileNumber, cancellationToken);
    private async Task ReleaseAsync() { ISstInspectionSession? old = _inspection; _inspection = null; if (old is not null) { try { await old.DisposeAsync(); } catch (Exception error) { ErrorMessage = error.Message; } } }
    public async ValueTask DisposeAsync() { _disposed = true; _session.StatusChanged -= SessionChanged; VerifyCommand.Cancel(); _open?.Cancel(); _block?.Cancel(); VerifyCommand.Cancel(); await ReleaseAsync(); _open?.Dispose(); _block?.Dispose(); }
}

