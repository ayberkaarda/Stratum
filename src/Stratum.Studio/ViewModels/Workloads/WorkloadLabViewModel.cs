using System.Collections;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Stratum.Studio.Controls;
using Stratum.Studio.Services.Navigation;
using Stratum.Studio.Services.Sessions;
using Stratum.Studio.Services.Ui;
using Stratum.Studio.Services.Workloads;
using Stratum.Studio.ViewModels.Metrics;
using Stratum.Studio.ViewModels.Shell;

namespace Stratum.Studio.ViewModels.Workloads;

internal sealed partial class WorkloadLabViewModel : PageViewModel, IDisposable, INotifyDataErrorInfo
{
    private readonly IWorkloadRunner _runner;
    private readonly IDatabaseSession _session;
    private readonly INavigationService _navigation;
    private readonly IFileSaver _saver;
    private readonly TimeProvider _time;
    private long _sessionId;
    private WorkloadSpec? _spec;
    private bool _disposed;
    public string TargetName => _session.Status.Session?.Name ?? "No database open";
    public string TargetPath => _session.Status.Session?.DirectoryPath ?? string.Empty;
    [ObservableProperty] public partial bool IsTargetConfirmed { get; private set; }
    [ObservableProperty] public partial WorkloadKind Kind { get; set; }
    [ObservableProperty] public partial int ReadPercent { get; set; } = 70;
    [ObservableProperty] public partial SizeDistributionKind KeySizeKind { get; set; }
    [ObservableProperty] public partial string KeySizeText { get; set; } = "24 B";
    [ObservableProperty] public partial SizeDistributionKind ValueSizeKind { get; set; }
    [ObservableProperty] public partial string ValueSizeText { get; set; } = "100 B";
    [ObservableProperty] public partial string KeySpaceText { get; set; } = "10,000,000 keys";
    [ObservableProperty] public partial string WorkersText { get; set; } = "1";
    [ObservableProperty] public partial string DurationText { get; set; } = "60 s";
    [ObservableProperty] public partial SyncMode Sync { get; set; }
    [ObservableProperty] public partial IReadOnlyList<WorkloadIssue> Issues { get; private set; } = [];
    [ObservableProperty] public partial string? ErrorMessage { get; private set; }
    public WorkloadRunState RunState => _runner.State;
    public bool IsBusy => RunState is WorkloadRunState.Running or WorkloadRunState.Draining;
    public WorkloadResult? LastOutcome => _runner.Results.Count == 0 ? null : _runner.Results[0];
    public BadgeViewModel? RunBadge => RunState == WorkloadRunState.Idle
        ? LastOutcome is { } outcome ? OutcomeBadge(outcome) : null
        : Status(RunState);
    public string? RunTitle => _runner.Progress is { } p ? FormatRunTitle(p.RunNumber, p.Spec) : LastOutcome is { } outcome ? FormatRunTitle(outcome.RunNumber, outcome.Spec) : null;
    public double Progress => _runner.Progress is { } p ? Math.Clamp(p.Elapsed.TotalSeconds / p.Spec.Duration.TotalSeconds, 0, 1) : 0;
    public string ElapsedText => Duration(_runner.Progress?.Elapsed ?? TimeSpan.Zero);
    public string DurationOfText => $"of {Duration(_spec?.Duration ?? TimeSpan.Zero)}";
    public IReadOnlyList<MetricTileViewModel> LiveTiles => _runner.Progress is { } p ? [new("Operations", MetricsViewModel.Format(p.OpsPerSecond, "/s"), "/s", $"{LiveRate(p.Reads, p.Elapsed)} reads \u00b7 {LiveRate(p.Writes, p.Elapsed)} writes"), new("Read p99", MetricsViewModel.Format(p.Read?.P99Seconds ?? double.NaN, "ms"), "ms", ""), new("Write p99", MetricsViewModel.Format(p.Write?.P99Seconds ?? double.NaN, "ms"), "ms", ""), new("Stall time", p.StallSeconds.ToString("0.0", CultureInfo.InvariantCulture), "s", "")] : [];
    public IReadOnlyList<double> LiveThroughput => _runner.Progress?.ThroughputPerSecond ?? [];
    public string FooterText => IsBusy && _runner.Progress is { } p ? $"run #{p.RunNumber} in progress" : "ready";
    public ObservableCollection<WorkloadResultRowViewModel> Results { get; } = [];
    [ObservableProperty] public partial WorkloadResultRowViewModel? SelectedResult { get; set; }
    public string? SelectedJson => SelectedResult is { } selected ? Json([selected.Model]) : null;
    public string? ComparisonTitle => Results.Count >= 2 ? $"Run #{Results[0].Model.RunNumber} versus #{Results[1].Model.RunNumber}" : null;
    public string? ComparisonText => Results.Count >= 2 ? string.Create(CultureInfo.InvariantCulture, $"{Results[0].Model.OpsPerSecond:0.##} versus {Results[1].Model.OpsPerSecond:0.##} ops/s \u00b7 difference {Results[0].Model.OpsPerSecond - Results[1].Model.OpsPerSecond:0.##} ops/s") : null;
    public bool HasErrors => Issues.Count != 0;
    public event EventHandler<DataErrorsChangedEventArgs>? ErrorsChanged;
    public IEnumerable GetErrors(string? propertyName) => Issues.Where(issue => string.IsNullOrEmpty(propertyName) || PropertyFor(issue.Field) == propertyName).Select(issue => issue.Message).ToArray();
    public WorkloadLabViewModel(IWorkloadRunner runner, IDatabaseSession session, INavigationService navigation, IFileSaver saver, TimeProvider time) : base(PageKey.WorkloadLab)
    {
        _runner = runner; _session = session; _navigation = navigation; _saver = saver; _time = time; _sessionId = session.Status.Session?.SessionId ?? 0;
        runner.Changed += RunnerChanged; session.StatusChanged += SessionChanged; ValidateInput(); RefreshResults();
    }
    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (_runner is not null && e.PropertyName is nameof(Kind) or nameof(ReadPercent) or nameof(KeySizeKind) or nameof(KeySizeText) or nameof(ValueSizeKind) or nameof(ValueSizeText) or nameof(KeySpaceText) or nameof(WorkersText) or nameof(DurationText) or nameof(Sync)) { ValidateInput(); }
    }
    partial void OnSelectedResultChanged(WorkloadResultRowViewModel? value) { OnPropertyChanged(nameof(SelectedJson)); ExportSelectedCommand.NotifyCanExecuteChanged(); }
    private static string PropertyFor(string field) => field switch { "KeySize" => nameof(KeySizeText), "ValueSize" => nameof(ValueSizeText), "KeySpace" => nameof(KeySpaceText), "Workers" => nameof(WorkersText), "Duration" => nameof(DurationText), _ => field };
    private void ValidateInput()
    {
        List<WorkloadIssue> issues = [];
        SizeDistribution ParseSize(string text, SizeDistributionKind kind, string field)
        {
            string[] parts = text.Replace(",", "", StringComparison.Ordinal).Replace(" B", "", StringComparison.OrdinalIgnoreCase).Split('-', StringSplitOptions.TrimEntries);
            if (parts.Length is < 1 or > 2 || !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int min) || !int.TryParse(parts[^1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int max)) { issues.Add(new(field, "Enter a byte size or min-max range.")); return SizeDistribution.Fixed(0); }
            return new(kind, min, max);
        }
        SizeDistribution key = ParseSize(KeySizeText, KeySizeKind, "KeySize"); SizeDistribution value = ParseSize(ValueSizeText, ValueSizeKind, "ValueSize");
        if (!long.TryParse(KeySpaceText.Replace(",", "", StringComparison.Ordinal).Replace(" keys", "", StringComparison.OrdinalIgnoreCase), NumberStyles.Integer, CultureInfo.InvariantCulture, out long space)) { issues.Add(new("KeySpace", "Enter a key count.")); }
        if (!int.TryParse(WorkersText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int workers)) { issues.Add(new("Workers", "Enter a worker count.")); }
        string durationText = DurationText.Trim(); double multiplier = durationText.EndsWith("m", StringComparison.OrdinalIgnoreCase) ? 60 : durationText.EndsWith("h", StringComparison.OrdinalIgnoreCase) ? 3600 : 1;
        if (!double.TryParse((durationText.EndsWith("s", StringComparison.OrdinalIgnoreCase) || durationText.EndsWith("m", StringComparison.OrdinalIgnoreCase) || durationText.EndsWith("h", StringComparison.OrdinalIgnoreCase) ? durationText[..^1].Trim() : durationText), NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds) || !double.IsFinite(seconds) || seconds < 0 || seconds > 3600) { issues.Add(new("Duration", "Enter seconds, minutes, or hours.")); seconds = 0; }
        _spec = new(Kind, ReadPercent, key, value, space, workers, TimeSpan.FromSeconds(Math.Min(3600 * 3600, seconds * multiplier)), Sync, 42);
        var invalidFields = issues.Select(i => i.Field).ToHashSet(); issues.AddRange(_runner.Validate(_spec, _session.Status.Session?.IsReadOnly ?? false).Where(i => !invalidFields.Contains(i.Field))); Issues = issues.Distinct().ToArray();
        OnPropertyChanged(nameof(HasErrors)); OnPropertyChanged(nameof(DurationOfText));
        foreach (string field in new[] { nameof(Kind), nameof(ReadPercent), nameof(KeySizeText), nameof(ValueSizeText), nameof(KeySpaceText), nameof(WorkersText), nameof(DurationText), nameof(Sync), "Target" }) { ErrorsChanged?.Invoke(this, new(field)); }
        RunCommand.NotifyCanExecuteChanged();
    }
    private void SessionChanged(object? sender, EventArgs args)
    {
        long id = _session.Status.IsOpen ? _session.Status.Session!.SessionId : 0;
        if (_sessionId != id) { _sessionId = id; IsTargetConfirmed = false; if (IsBusy) { RunCommand.Cancel(); } }
        OnPropertyChanged(nameof(TargetName)); OnPropertyChanged(nameof(TargetPath)); ValidateInput(); ConfirmTargetCommand.NotifyCanExecuteChanged();
    }
    private bool CanConfirm() => _session.Status.IsOpen && !IsBusy;
    [RelayCommand(CanExecute = nameof(CanConfirm))] private void ConfirmTarget() { IsTargetConfirmed = true; RunCommand.NotifyCanExecuteChanged(); }
    [RelayCommand] private async Task ChangeTargetAsync(CancellationToken cancellationToken) => await _navigation.NavigateAsync(PageKey.Connection, cancellationToken: cancellationToken);
    private bool CanRun() => !_disposed && IsTargetConfirmed && _session.Status.IsOpen && !HasErrors && !IsBusy && _spec is not null;
    [RelayCommand(CanExecute = nameof(CanRun), IncludeCancelCommand = true)]
    private async Task RunAsync(CancellationToken cancellationToken)
    {
        if (!CanRun() || _spec is not { } spec) { return; }
        ErrorMessage = null;
        try { await _runner.RunAsync(spec, cancellationToken); }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException or StratumException or OperationCanceledException) { ErrorMessage = error.Message; }
        finally { RefreshResults(); NotifyRun(); }
    }
    private bool CanStop() => RunState == WorkloadRunState.Running;
    [RelayCommand(CanExecute = nameof(CanStop))] private void Drain() => _runner.Drain();
    [RelayCommand] private void Cancel() => RunCommand.Cancel();
    private void RunnerChanged(object? sender, EventArgs args) { if (_disposed) { return; } RefreshResults(); NotifyRun(); }
    private void NotifyRun()
    {
        foreach (string property in new[] { nameof(RunState), nameof(IsBusy), nameof(LastOutcome), nameof(RunBadge), nameof(RunTitle), nameof(Progress), nameof(ElapsedText), nameof(LiveTiles), nameof(LiveThroughput), nameof(FooterText) }) { OnPropertyChanged(property); }
        RunCommand.NotifyCanExecuteChanged(); DrainCommand.NotifyCanExecuteChanged(); ConfirmTargetCommand.NotifyCanExecuteChanged();
    }
    private static BadgeViewModel Status(WorkloadRunState state) => new(state.ToString(), state == WorkloadRunState.Succeeded ? BadgeKind.Valid : state == WorkloadRunState.Failed ? BadgeKind.Corruption : state is WorkloadRunState.Running or WorkloadRunState.Draining ? BadgeKind.Accent : BadgeKind.Neutral);
    private static BadgeViewModel OutcomeBadge(WorkloadResult outcome) => Status(outcome.State) with
    {
        Text = outcome.State switch
        {
            WorkloadRunState.Succeeded => "Completed",
            WorkloadRunState.Failed when !string.IsNullOrEmpty(outcome.Error) => $"Failed: {outcome.Error}",
            _ => outcome.State.ToString(),
        },
    };
    private static string FormatRunTitle(int run, WorkloadSpec spec) => $"Run #{run} \u00b7 {WorkloadRunner.Name(spec.Kind)}{(spec.Kind == WorkloadKind.Mixed ? $" {spec.ReadPercent}/{100 - spec.ReadPercent}" : string.Empty)} \u00b7 {spec.Workers} workers";
    private static string LiveRate(long count, TimeSpan elapsed) => elapsed.TotalSeconds <= 0 ? "0" : count / elapsed.TotalSeconds >= 1000 ? (count / elapsed.TotalSeconds / 1000).ToString("0.0", CultureInfo.InvariantCulture) + "k" : MetricsViewModel.Format(count / elapsed.TotalSeconds, "/s");
    private static string DisplayName(WorkloadKind kind) => kind switch
    {
        WorkloadKind.FillSequential => "Fill sequential",
        WorkloadKind.FillRandom => "Fill random",
        WorkloadKind.ReadRandom => "Read random",
        WorkloadKind.ReadSequential => "Read sequential",
        WorkloadKind.Overwrite => "Overwrite",
        _ => "Mixed",
    };
    private static string Duration(TimeSpan duration) => string.Create(CultureInfo.InvariantCulture, $"{(int)duration.TotalMinutes}:{duration.Seconds:00}");
    private void RefreshResults()
    {
        if (Results.Count == _runner.Results.Count && (Results.Count == 0 || Results[0].Model == _runner.Results[0])) { return; }
        int? selected = SelectedResult?.Model.RunNumber; Results.Clear();
        foreach (WorkloadResult result in _runner.Results)
        { LatencySummary? latency = result.Write ?? result.Read; Results.Add(new(result, $"#{result.RunNumber}", DisplayName(result.Spec.Kind), result.Spec.Workers.ToString(CultureInfo.InvariantCulture), Duration(result.Elapsed), result.OpsPerSecond.ToString("N0", CultureInfo.InvariantCulture), MetricsViewModel.Format(latency?.P99Seconds ?? double.NaN, "ms"), MetricsViewModel.Format(latency?.P999Seconds ?? double.NaN, "ms"), MetricsViewModel.Format(result.WriteAmplification ?? double.NaN, "x"), result.StallSeconds.ToString("0.0", CultureInfo.InvariantCulture), Status(result.State))); }
        SelectedResult = Results.FirstOrDefault(r => r.Model.RunNumber == selected) ?? Results.FirstOrDefault(); OnPropertyChanged(nameof(ComparisonTitle)); OnPropertyChanged(nameof(ComparisonText)); ExportAllCommand.NotifyCanExecuteChanged();
    }
    private string Json(IReadOnlyList<WorkloadResult> results) { using MemoryStream stream = new(); using (Utf8JsonWriter writer = new(stream, new() { Indented = true })) { _runner.WriteJson(results, writer); } return Encoding.UTF8.GetString(stream.ToArray()); }
    private bool HasSelected() => SelectedResult is not null;
    private bool HasResults() => Results.Count != 0;
    [RelayCommand(CanExecute = nameof(HasSelected))] private Task ExportSelectedAsync(CancellationToken cancellationToken) => SelectedResult is { } selected ? ExportAsync([selected.Model], $"lab-run-{selected.Model.RunNumber}.json", cancellationToken) : Task.CompletedTask;
    [RelayCommand(CanExecute = nameof(HasResults))] private Task ExportAllAsync(CancellationToken cancellationToken) => ExportAsync(_runner.Results.ToArray(), string.Create(CultureInfo.InvariantCulture, $"lab-runs-{_time.GetUtcNow():yyyyMMdd}.json"), cancellationToken);
    private async Task ExportAsync(IReadOnlyList<WorkloadResult> results, string name, CancellationToken ct)
    {
        try
        {
            await using Stream? stream = await _saver.CreateAsync("Export workload results", name, new("JSON", ["*.json"]), ct); if (stream is null) { return; }
            using Utf8JsonWriter writer = new(stream, new() { Indented = true }); _runner.WriteJson(results, writer); await writer.FlushAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error) { ErrorMessage = error.Message; }
    }
    public void Dispose() { _disposed = true; RunCommand.Cancel(); _runner.Changed -= RunnerChanged; _session.StatusChanged -= SessionChanged; }
}

