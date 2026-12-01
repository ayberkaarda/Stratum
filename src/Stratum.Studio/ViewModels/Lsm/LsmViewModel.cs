using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Stratum.Studio.Controls;
using Stratum.Studio.Services.Encoding;
using Stratum.Studio.Services.Engine;
using Stratum.Studio.Services.Formatting;
using Stratum.Studio.Services.Inspection;
using Stratum.Studio.Services.Lsm;
using Stratum.Studio.Services.Navigation;
using Stratum.Studio.Services.Sessions;
using Stratum.Studio.ViewModels.Inspection;
using Stratum.Studio.ViewModels.Shell;

namespace Stratum.Studio.ViewModels.Lsm;

internal sealed partial class LsmViewModel : PageViewModel, IDisposable
{
    private readonly ILsmProjection _projection;
    private readonly IEngineMaintenance _maintenance;
    private readonly ISstInspector _inspector;
    private readonly IDatabaseSession _session;
    private readonly INavigationService _navigation;
    private readonly TimeProvider _time;
    private CancellationTokenSource? _details;
    private bool _disposed;
    public LsmTreeModel? Tree => _projection.Current;
    public string Summary => Tree is { } tree ? $"version {tree.VersionId} \u00b7 {DisplayFormat.Count(tree.FileCount)} live files \u00b7 {DisplayFormat.Bytes(tree.TotalBytes)} \u00b7 bytewise comparer" : "Open a database to view its LSM tree";
    [ObservableProperty] public partial bool IsLive { get; set; } = true;
    [ObservableProperty] public partial ulong? SelectedFileNumber { get; set; }
    [ObservableProperty] public partial SelectedFileViewModel? SelectedFile { get; private set; }
    [ObservableProperty] public partial bool IsBusy { get; private set; }
    [ObservableProperty] public partial string? ErrorMessage { get; private set; }
    public ObservableCollection<RunningJobViewModel> RunningJobs { get; } = [];
    public ObservableCollection<EngineEventViewModel> Events { get; } = [];
    public string EventsCaption => $"{DisplayFormat.Count(_projection.EventsObserved)} observed \u00b7 {DisplayFormat.Count(_projection.EventsDropped)} dropped";
    public JobTimelineViewModel Timeline { get; } = new();
    public bool CanMaintain => _session.Status.IsOpen && !_session.Status.Session!.IsReadOnly && !IsBusy;
    public LsmViewModel(ILsmProjection projection, IEngineMaintenance maintenance, ISstInspector inspector, IDatabaseSession session, INavigationService navigation, TimeProvider time) : base(PageKey.LsmTree)
    {
        _projection = projection; _maintenance = maintenance; _inspector = inspector; _session = session; _navigation = navigation; _time = time;
        IsLive = projection.IsLive; projection.Changed += Changed; session.StatusChanged += Changed; RefreshPresentation();
    }
    partial void OnIsLiveChanged(bool value) => _projection.IsLive = value;
    partial void OnIsBusyChanged(bool value) { OnPropertyChanged(nameof(CanMaintain)); FlushCommand.NotifyCanExecuteChanged(); CompactRangeCommand.NotifyCanExecuteChanged(); }
    partial void OnSelectedFileNumberChanged(ulong? value)
    {
        _details?.Cancel(); _details?.Dispose(); _details = new();
        SelectedFile = null;
        _selectedBounds = null;
        if (value is { } number && Tree?.TryGetFile(number, out LsmFile? file) == true && file is not null)
        {
            SelectedFile = new(file, file.FileName, new($"L{file.Level}", BadgeKind.Accent), file.SizeText, $"{DisplayFormat.Count(file.SizeBytes)} bytes", $"{DisplayFormat.Count(file.SmallestSequence)} \u2013 {DisplayFormat.Count(file.LargestSequence)}", file.SmallestKeyText, file.LargestKeyText, null, null, null, null, null, null);
            _ = LoadDetailsAsync(number, Tree.SessionId, _details.Token);
        }
        OpenSelectedCommand.NotifyCanExecuteChanged();
    }
    private async Task LoadDetailsAsync(ulong number, long id, CancellationToken ct)
    {
        try
        {
            InspectionOutcome<ISstInspectionSession> outcome = await _inspector.OpenLiveAsync(number, ct);
            if (outcome.Value is not { } inspection) { return; }
            await using (inspection)
            {
                if (_disposed || ct.IsCancellationRequested || SelectedFileNumber != number || Tree?.SessionId != id || SelectedFile is not { } selected) { return; }
                SstPropertiesInfo p = inspection.Overview.Properties; SstBloomInfo b = inspection.Overview.Bloom;
                _selectedBounds = (number, p.SmallestKey, p.LargestKey.ToArray().Concat(new byte[] { 0 }).ToArray());
                SstBlockInfo[] data = inspection.Overview.Blocks.Where(block => block.Kind == BlockKind.Data).ToArray(); long stored = data.Sum(block => block.StoredBytes);
                SelectedFile = selected with { EntriesText = DisplayFormat.Count(p.Entries), TombstonesText = $"{DisplayFormat.Count(p.Tombstones)} {(p.Entries == 0 ? 0 : 100 * p.Tombstones / (double)p.Entries).ToString("0.0", CultureInfo.InvariantCulture)}%", CompressionText = string.Create(CultureInfo.InvariantCulture, $"{p.CompressorName} \u00b7 {(stored == 0 ? 0 : data.Sum(block => block.UncompressedBytes) / (double)stored):0.##}\u00d7 data blocks"), DataBlocksText = DisplayFormat.Count(p.DataBlocks), BloomText = $"{p.FilterBitsPerKey} bits/key \u00b7 {b.KeyProbes} probes \u00b7 {DisplayFormat.Bytes(b.KeyBits / 8)}", CreatedText = p.CreatedAt.ToString("yyyy-MM-dd HH:mm:ss'Z'", CultureInfo.InvariantCulture) };
            }
        }
        catch (Exception error) when (error is OperationCanceledException or ObjectDisposedException or IOException or StratumException) { if (!ct.IsCancellationRequested && !_disposed) { ErrorMessage = error.Message; } }
    }
    private void Changed(object? sender, EventArgs args) { if (!_disposed) { RefreshPresentation(); } }
    private void RefreshPresentation()
    {
        if (SelectedFileNumber is { } number && Tree?.Contains(number) != true) { SelectedFileNumber = null; }
        HashSet<ulong> liveJobs = Tree?.Jobs.Select(j => j.JobId).ToHashSet() ?? [];
        for (int i = RunningJobs.Count - 1; i >= 0; i--) { if (!liveJobs.Contains(RunningJobs[i].JobId)) { RunningJobs.RemoveAt(i); } }
        if (Tree is { } tree)
        {
            foreach (LsmJob job in tree.Jobs)
            {
                bool flush = job.Kind == EngineJobKind.Flush;
                RunningJobViewModel row = new(job.JobId, new($"{job.Kind} #{job.JobId}", flush ? BadgeKind.Flush : BadgeKind.Compaction), flush ? job.InputWalNumber is { } wal ? $"{wal:D6}.log \u2192 L0" : "\u2013" : $"L{job.SourceLevel} \u2192 L{job.TargetLevel} \u00b7 {job.InputFileNumbers.Length} inputs, {DisplayFormat.Bytes(job.InputBytes)}", string.Create(CultureInfo.InvariantCulture, $"{DisplayFormat.Bytes(job.InputBytes)} \u00b7 {(_time.GetUtcNow() - job.StartedAt).TotalSeconds:0.0} s"));
                int index = RunningJobs.ToList().FindIndex(j => j.JobId == job.JobId);
                if (index < 0) { RunningJobs.Add(row); } else if (RunningJobs[index] != row) { RunningJobs[index] = row; }
            }
        }
        var recentIds = _projection.RecentEvents.Select(e => e.Id).ToHashSet();
        for (int i = Events.Count - 1; i >= 0; i--) { if (!recentIds.Contains(Events[i].Id)) { Events.RemoveAt(i); } }
        foreach (EngineEventItem item in _projection.RecentEvents.Reverse()) { if (Events.Any(e => e.Id == item.Id)) { continue; } Events.Insert(0, new(item.Id, item.Timestamp.ToString("HH:mm:ss", CultureInfo.InvariantCulture), new(item.Kind.ToString(), item.Kind is EngineEventKind.FlushBegin or EngineEventKind.FlushEnd ? BadgeKind.Flush : item.Kind is EngineEventKind.CompactionBegin or EngineEventKind.CompactionEnd ? BadgeKind.Compaction : BadgeKind.Neutral), $"#{item.Id}", item.Detail)); }
        if (_projection.LastError is { } error) { ErrorMessage = error; }
        Timeline.Update(_projection.History, _time.GetUtcNow());
        OnPropertyChanged(nameof(Tree)); OnPropertyChanged(nameof(Summary)); OnPropertyChanged(nameof(EventsCaption)); OnPropertyChanged(nameof(CanMaintain)); FlushCommand.NotifyCanExecuteChanged(); CompactRangeCommand.NotifyCanExecuteChanged();
    }
    [RelayCommand] private void SelectFile(LsmFile? file) => SelectedFileNumber = file?.Number;
    [RelayCommand] private Task OpenFileAsync(LsmFile? file, CancellationToken cancellationToken) => file is null ? Task.CompletedTask : _navigation.NavigateAsync(PageKey.SstInspector, new SstTarget.Live(file.Number), cancellationToken);
    private bool HasSelection() => SelectedFile is not null;
    [RelayCommand(CanExecute = nameof(HasSelection))] private Task OpenSelectedAsync(CancellationToken cancellationToken) => OpenFileAsync(SelectedFile?.File, cancellationToken);
    [RelayCommand(CanExecute = nameof(CanMaintain))] private Task FlushAsync(CancellationToken cancellationToken) => MaintainAsync(() => _maintenance.FlushAsync(cancellationToken));
    [RelayCommand(CanExecute = nameof(CanMaintain))]
    private async Task CompactRangeAsync(CancellationToken cancellationToken)
    {
        if (SelectedFile is not { } selected) { await MaintainAsync(() => _maintenance.CompactRangeAsync(null, null, cancellationToken)); return; }
        if (_selectedBounds is not { } known || known.Number != selected.File.Number)
        {
            await LoadDetailsAsync(selected.File.Number, Tree?.SessionId ?? 0, cancellationToken);
        }
        if (_selectedBounds is not { } bounds || bounds.Number != selected.File.Number) { ErrorMessage = "The selected file is no longer available."; return; }
        await MaintainAsync(() => _maintenance.CompactRangeAsync(bounds.Start, bounds.End, cancellationToken));
    }
    private (ulong Number, ReadOnlyMemory<byte> Start, ReadOnlyMemory<byte> End)? _selectedBounds;
    private async Task MaintainAsync(Func<Task<MaintenanceOutcome>> work)
    {
        IsBusy = true; ErrorMessage = null;
        try { MaintenanceOutcome result = await work(); ErrorMessage = result.Message; }
        finally { IsBusy = false; }
    }
    [RelayCommand] private Task RefreshAsync(CancellationToken cancellationToken) => _projection.RefreshAsync(cancellationToken);
    public override async Task OnNavigatedToAsync(object? parameter, CancellationToken cancellationToken)
    {
        await RefreshAsync(cancellationToken);
        if (parameter is ulong number) { SelectedFileNumber = number; }
    }
    public void Dispose() { _disposed = true; _details?.Cancel(); _details?.Dispose(); _projection.Changed -= Changed; _session.StatusChanged -= Changed; }
}

internal sealed partial class JobTimelineViewModel : ObservableObject
{
    public TimeSpan Window { get; } = TimeSpan.FromMinutes(5);
    [ObservableProperty] public partial IReadOnlyList<TimelineSpanViewModel> Flushes { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<TimelineSpanViewModel> Compactions { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<TimelineSpanViewModel> Stalls { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<string> AxisLabels { get; private set; } = [];
    public void Update(IReadOnlyList<JobSpan> history, DateTimeOffset now)
    {
        TimelineSpanViewModel Convert(JobSpan span) => new(span.Kind, Math.Clamp((span.Start - now + Window).TotalSeconds / Window.TotalSeconds, 0, 1), Math.Clamp(((span.End ?? now) - now + Window).TotalSeconds / Window.TotalSeconds, 0, 1), span.Kind is JobSpanKind.Slowdown or JobSpanKind.Stopped ? string.Create(CultureInfo.InvariantCulture, $"{span.Kind.ToString().ToLowerInvariant()} {((span.End ?? now) - span.Start).TotalSeconds:0.0} s \u00b7 {span.Detail}") : null);
        Flushes = history.Where(s => s.Kind == JobSpanKind.Flush).Select(Convert).ToArray(); Compactions = history.Where(s => s.Kind == JobSpanKind.Compaction).Select(Convert).ToArray(); Stalls = history.Where(s => s.Kind is JobSpanKind.Slowdown or JobSpanKind.Stopped).Select(Convert).ToArray();
        AxisLabels = ["\u22125:00", "\u22124:00", "\u22123:00", "\u22122:00", "\u22121:00", now.ToString("HH:mm:ss", CultureInfo.InvariantCulture)];
    }
}
