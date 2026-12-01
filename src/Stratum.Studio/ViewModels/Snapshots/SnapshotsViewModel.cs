using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Stratum.Studio.Services.Engine;
using Stratum.Studio.Services.Formatting;
using Stratum.Studio.Services.Navigation;
using Stratum.Studio.Services.Sessions;
using Stratum.Studio.Services.Snapshots;
using Stratum.Studio.Services.Threading;

namespace Stratum.Studio.ViewModels.Snapshots;

internal sealed class SnapshotRowViewModel(SnapshotId id, string label, string sequenceText, string acquiredText, string ageText, string writesSinceText, string usedByText, bool isOldest) : ObservableObject
{
    public SnapshotId Id { get; } = id;
    public string Label { get; } = label;
    public string SequenceText { get; } = sequenceText;
    public string AcquiredText { get; } = acquiredText;
    private string _ageText = ageText;
    private string _writesSinceText = writesSinceText;
    private string _usedByText = usedByText;
    private bool _isOldest = isOldest;
    public string AgeText { get => _ageText; set => SetProperty(ref _ageText, value); }
    public string WritesSinceText { get => _writesSinceText; set => SetProperty(ref _writesSinceText, value); }
    public string UsedByText { get => _usedByText; set => SetProperty(ref _usedByText, value); }
    public bool IsOldest { get => _isOldest; set => SetProperty(ref _isOldest, value); }
}
internal sealed record SequenceMark(string Label, ulong Sequence, bool IsVisibleSequence);
internal sealed partial class SequenceLineViewModel : ObservableObject
{
    [ObservableProperty] public partial ulong Start { get; private set; }
    [ObservableProperty] public partial ulong End { get; private set; }
    [ObservableProperty] public partial IReadOnlyList<SequenceMark> Marks { get; private set; } = [];
    [ObservableProperty] public partial string RetainedText { get; private set; } = string.Empty;
    public void Update(IReadOnlyList<SnapshotInfo> snapshots, ulong visible)
    {
        ulong oldest = snapshots.Count == 0 ? visible : Math.Min(visible, snapshots[0].Sequence);
        ulong span = visible - oldest;
        ulong margin = span / 20;
        Start = oldest >= margin ? oldest - margin : 0;
        End = visible;
        Marks = snapshots.Select(snapshot => new SequenceMark(snapshot.Label, snapshot.Sequence, false)).Append(new("visible", visible, true)).ToArray();
        RetainedText = $"retained for snapshots: {DisplayFormat.Count(span)} sequences of history";
    }
}

internal sealed partial class SnapshotsViewModel : PageViewModel, IDisposable
{
    private readonly ISnapshotService _snapshots;
    private readonly IEngineMonitor _monitor;
    private readonly INavigationService _navigation;
    private readonly TimeProvider _time;
    private readonly ITimer _timer;
    private bool _disposed;
    private long _sessionId;
    public ObservableCollection<SnapshotRowViewModel> Snapshots { get; } = [];
    public SequenceLineViewModel SequenceLine { get; } = new();
    [ObservableProperty] public partial string Summary { get; private set; } = string.Empty;
    [ObservableProperty] public partial string NewLabel { get; set; } = string.Empty;
    [ObservableProperty] public partial SnapshotRowViewModel? Selected { get; set; }
    [ObservableProperty] public partial string? SelectedSequenceText { get; private set; }
    [ObservableProperty] public partial string? AcquiredAtText { get; private set; }
    [ObservableProperty] public partial string? VisibleNowText { get; private set; }
    [ObservableProperty] public partial string? BehindByText { get; private set; }
    [ObservableProperty] public partial string? OldestLiveText { get; private set; }
    [ObservableProperty] public partial string? ReleaseImpactText { get; private set; }
    [ObservableProperty] public partial string? ErrorMessage { get; private set; }
    [ObservableProperty] public partial bool IsBusy { get; private set; }

    public SnapshotsViewModel(ISnapshotService snapshots, IEngineMonitor monitor, INavigationService navigation, TimeProvider time, IUiDispatcher? dispatcher = null) : base(PageKey.Snapshots)
    {
        _snapshots = snapshots; _monitor = monitor; _navigation = navigation; _time = time;
        _sessionId = monitor.Current?.SessionId ?? 0;
        snapshots.Changed += Changed; monitor.StatusChanged += Changed;
        IUiDispatcher ui = dispatcher ?? new AvaloniaUiDispatcher();
        _timer = time.CreateTimer(_ => ui.Post(() => { if (!_disposed) { Refresh(); } }), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        Refresh();
    }
    partial void OnSelectedChanged(SnapshotRowViewModel? value) => UpdateDetails();
    private void Changed(object? sender, EventArgs args)
    {
        if (_monitor.Current is { } status)
        {
            if (_sessionId != 0 && status.SessionId != _sessionId) { return; }
            _sessionId = status.SessionId;
        }
        if (!_disposed) { Refresh(); }
    }
    private static string Age(TimeSpan age) => age.TotalHours >= 1 ? $"{(int)age.TotalHours} h {age.Minutes} m" : age.TotalMinutes >= 1 ? $"{(int)age.TotalMinutes} m" : $"{Math.Max(0, (int)age.TotalSeconds)} s";
    private void Refresh()
    {
        SnapshotId? selected = Selected?.Id;
        ulong visible = _monitor.Current?.VisibleSequence ?? (_snapshots.Snapshots.Count > 0 ? _snapshots.Snapshots[^1].Sequence : 0);
        for (int index = Snapshots.Count - 1; index >= 0; index--) { if (!_snapshots.Snapshots.Any(snapshot => snapshot.Id == Snapshots[index].Id)) { Snapshots.RemoveAt(index); } }
        foreach (SnapshotInfo snapshot in _snapshots.Snapshots)
        {
            string age = Age(_time.GetUtcNow() - snapshot.AcquiredAt);
            string writes = DisplayFormat.Count(visible >= snapshot.Sequence ? visible - snapshot.Sequence : 0);
            string used = snapshot.ExplorerCount > 0 ? "Key explorer" : "Studio";
            bool oldest = snapshot == _snapshots.Snapshots[0];
            SnapshotRowViewModel? row = Snapshots.FirstOrDefault(item => item.Id == snapshot.Id);
            if (row is null) { Snapshots.Add(new(snapshot.Id, snapshot.Label, DisplayFormat.Count(snapshot.Sequence), snapshot.AcquiredAt.ToString("yyyy-MM-dd HH:mm:ss'Z'", CultureInfo.InvariantCulture), age, writes, used, oldest)); }
            else { row.AgeText = age; row.WritesSinceText = writes; row.UsedByText = used; row.IsOldest = oldest; }
        }
        Selected = Snapshots.FirstOrDefault(row => row.Id == selected);
        int pinnedVersions = _monitor.Current?.PinnedVersionCount ?? 0;
        Summary = $"{Snapshots.Count} live \u00b7 oldest retained sequence {DisplayFormat.Count(_snapshots.Snapshots.Count > 0 ? _snapshots.Snapshots[0].Sequence : visible)} \u00b7 {pinnedVersions} pinned {(pinnedVersions == 1 ? "version" : "versions")}";
        SequenceLine.Update(_snapshots.Snapshots, visible);
        UpdateDetails();
    }
    private void UpdateDetails()
    {
        SnapshotInfo? info = _snapshots.Snapshots.FirstOrDefault(snapshot => snapshot.Id == Selected?.Id);
        if (info is null)
        {
            SelectedSequenceText = null; AcquiredAtText = null; VisibleNowText = null; BehindByText = null; OldestLiveText = null; ReleaseImpactText = null; return;
        }
        ulong visible = _monitor.Current?.VisibleSequence ?? info.Sequence;
        SelectedSequenceText = DisplayFormat.Count(info.Sequence);
        AcquiredAtText = info.AcquiredAt.ToString("yyyy-MM-dd HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        VisibleNowText = DisplayFormat.Count(visible);
        BehindByText = $"{DisplayFormat.Count(visible >= info.Sequence ? visible - info.Sequence : 0)} sequences";
        bool oldest = info.Id == _snapshots.Snapshots[0].Id;
        OldestLiveText = oldest ? "yes, it bounds compaction garbage collection" : "no";
        ulong next = _snapshots.Snapshots.Where(snapshot => snapshot.Id != info.Id).FirstOrDefault()?.Sequence ?? visible;
        ReleaseImpactText = info.ExplorerCount > 0 ? "The key explorer retains this snapshot until its browse session closes." : oldest ? $"Releasing it moves the oldest retained sequence to {DisplayFormat.Count(next)}. History may then be reclaimed." : "Older snapshots continue to retain history.";
    }
    [RelayCommand] private Task AcquireAsync(CancellationToken cancellationToken) => ExecuteAsync(async () => { SnapshotInfo snapshot = await _snapshots.AcquireAsync(NewLabel, cancellationToken); NewLabel = string.Empty; Selected = Snapshots.FirstOrDefault(row => row.Id == snapshot.Id); });
    [RelayCommand] private Task ExploreAsync(SnapshotRowViewModel? row, CancellationToken cancellationToken) => ExecuteAsync(async () => { if (row is not null) { await _navigation.NavigateAsync(PageKey.KeyExplorer, row.Id, cancellationToken); } });
    [RelayCommand] private Task ReleaseAsync(SnapshotRowViewModel? row, CancellationToken cancellationToken) => ExecuteAsync(async () => { if (row is not null) { await _snapshots.ReleaseAsync(row.Id, cancellationToken); } });
    private async Task ExecuteAsync(Func<Task> work)
    {
        IsBusy = true; ErrorMessage = null;
        try { await work(); }
        catch (Exception error) when (error is InvalidOperationException or IOException or OperationCanceledException) { ErrorMessage = error.Message; }
        finally { IsBusy = false; }
    }
    public void Dispose() { _disposed = true; _timer.Dispose(); _snapshots.Changed -= Changed; _monitor.StatusChanged -= Changed; }
}
