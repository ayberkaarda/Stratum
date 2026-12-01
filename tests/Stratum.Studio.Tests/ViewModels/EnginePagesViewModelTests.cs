using System.Text.Json;
using Stratum.Studio.Services.Engine;
using Stratum.Studio.Services.Inspection;
using Stratum.Studio.Services.Lsm;
using Stratum.Studio.Services.Metrics;
using Stratum.Studio.Services.Navigation;
using Stratum.Studio.Services.Sessions;
using Stratum.Studio.Services.Ui;
using Stratum.Studio.Services.Workloads;
using Stratum.Studio.Tests.Infrastructure;
using Stratum.Studio.ViewModels.Inspection;
using Stratum.Studio.ViewModels.Lsm;
using Stratum.Studio.ViewModels.Metrics;
using Stratum.Studio.ViewModels.Workloads;

namespace Stratum.Studio.Tests.ViewModels;

public sealed partial class EnginePagesViewModelTests
{
    [Fact]
    public async Task Lsm_navigation_selects_a_file_after_the_first_projection_arrives()
    {
        FakeDatabaseSession session = new(); session.OpenSession("database", "database");
        ProjectionDouble projection = new(); projection.HideUntilRefresh();
        using LsmViewModel model = new(projection, new MaintenanceDouble(), new InspectionDouble(), session, new NavigationDouble(), TimeProvider.System);
        await model.OnNavigatedToAsync((ulong)1, TestContext.Current.CancellationToken);
        Assert.Equal((ulong)1, model.SelectedFileNumber); Assert.NotNull(model.SelectedFile);
    }
    [Fact]
    public async Task Lsm_selection_navigation_pause_and_read_only_commands()
    {
        FakeDatabaseSession session = new(); session.OpenSession("database", "database");
        ProjectionDouble projection = new(); NavigationDouble navigation = new();
        using LsmViewModel model = new(projection, new MaintenanceDouble(), new InspectionDouble(), session, navigation, TimeProvider.System);
        LsmFile file = projection.Current!.Levels[0].Files[0]; model.SelectFileCommand.Execute(file);
        Assert.Equal(file.Number, model.SelectedFileNumber); Assert.NotNull(model.SelectedFile); await model.OpenSelectedCommand.ExecuteAsync(null);
        Assert.Equal(PageKey.SstInspector, navigation.Page); Assert.Equal(new SstTarget.Live(file.Number), navigation.Parameter);
        model.IsLive = false; Assert.False(projection.IsLive); Assert.True(model.FlushCommand.CanExecute(null));
        session.OpenSession("readonly", "readonly", true); Assert.False(model.FlushCommand.CanExecute(null));
        projection.Clear(); Assert.Null(model.SelectedFileNumber); Assert.Null(model.SelectedFile);
    }
    [Fact]
    public void Metrics_sample_updates_charts_headlines_pause_and_revision()
    {
        MetricsDouble metrics = new(); FakeEngineMonitor monitor = new(); using MetricsViewModel model = new(metrics, monitor, TimeProvider.System);
        Assert.Equal("No samples yet", model.ThroughputHeadline); metrics.Publish(); Assert.True(model.Revision > 0);
        Assert.Equal(10, model.Tiles.Count); Assert.NotEmpty(model.Throughput.Lines); Assert.NotEmpty(model.Latency.Lines);
        model.IsPaused = true; Assert.True(metrics.IsPaused); Assert.Equal("paused", model.StatusText);
        model.LatencyKind = LatencyKind.Read; Assert.Equal(MetricKey.ReadLatencyP99, ((MetricSeries)model.Latency.Lines[2].Series).Key);
        Assert.Equal(TimeSpan.FromMinutes(15), model.Window);
    }
    [Fact]
    public async Task Sst_open_failure_is_presented_without_engine_types()
    {
        FakeDatabaseSession session = new(); InspectionDouble inspector = new();
        await using SstInspectorViewModel model = new(inspector, new FileDouble(), new NavigationDouble(), session);
        Assert.Equal(InspectorState.Empty, model.State); await model.OnNavigatedToAsync(new SstTarget.Path("missing.sst"), CancellationToken.None);
        Assert.Equal(InspectorState.Failed, model.State); Assert.Equal("File not found.", model.ErrorMessage); Assert.False(model.IsLive); Assert.False(model.ShowInLsmCommand.CanExecute(null)); Assert.Empty(model.Entries);
    }
    [Fact]
    public async Task Wal_live_list_and_failed_open_are_presented()
    {
        FakeDatabaseSession session = new(); session.OpenSession("database", "database");
        await using WalInspectorViewModel model = new(new InspectionDouble(), new FileDouble(), new FileDouble(), session, new NavigationDouble());
        await model.RefreshCommand.ExecuteAsync(null); Assert.Single(model.LiveFiles); Assert.Equal("database, live", model.LiveCaption);
        await model.OnNavigatedToAsync(new LogTarget.Path("missing.log"), CancellationToken.None); Assert.Equal(InspectorState.Failed, model.State); Assert.Equal("File not found.", model.ErrorMessage);
        await session.CloseAsync(TestContext.Current.CancellationToken); Assert.Empty(model.LiveFiles);
    }
    [Fact]
    public async Task Workload_requires_explicit_target_confirmation_and_revalidates_fields()
    {
        FakeDatabaseSession session = new(); session.OpenSession("first", "first"); WorkloadDouble runner = new();
        using WorkloadLabViewModel model = new(runner, session, new NavigationDouble(), new FileDouble(), TimeProvider.System);
        Assert.False(model.RunCommand.CanExecute(null)); model.ConfirmTargetCommand.Execute(null); Assert.True(model.RunCommand.CanExecute(null));
        model.WorkersText = "bad"; Assert.True(model.HasErrors); Assert.False(model.RunCommand.CanExecute(null)); Assert.NotEmpty(model.GetErrors(nameof(model.WorkersText)).Cast<string>());
        model.WorkersText = "2"; Assert.False(model.HasErrors); await model.RunCommand.ExecuteAsync(null); Assert.Equal(1, runner.Runs); Assert.Single(model.Results); Assert.NotNull(model.SelectedJson);
        session.OpenSession("second", "second"); Assert.False(model.IsTargetConfirmed); Assert.False(model.RunCommand.CanExecute(null));
    }
    private sealed class NavigationDouble : INavigationService
    {
        public PageViewModel? CurrentPage => null;
        public PageKey Page { get; private set; }
        public object? Parameter { get; private set; }
        public event EventHandler? Navigated;
        public event EventHandler? AvailabilityChanged { add { } remove { } }
        public bool CanNavigate(PageKey key) => true;
        public Task<bool> NavigateAsync(PageKey key, object? parameter = null, CancellationToken cancellationToken = default) { Page = key; Parameter = parameter; Navigated?.Invoke(this, EventArgs.Empty); return Task.FromResult(true); }
    }
    private sealed class FileDouble : IFilePicker, IFileSaver
    {
        public Task<string?> PickFileAsync(string title, IReadOnlyList<FileFilter> filters, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task<Stream?> CreateAsync(string title, string suggestedName, FileFilter filter, CancellationToken cancellationToken = default) => Task.FromResult<Stream?>(new MemoryStream());
    }
    private sealed class MaintenanceDouble : IEngineMaintenance
    {
        public MaintenanceOutcome Outcome { get; set; } = new(true, null);
        public Task<MaintenanceOutcome> FlushAsync(CancellationToken cancellationToken = default) => Task.FromResult(Outcome);
        public Task<MaintenanceOutcome> CompactRangeAsync(ReadOnlyMemory<byte>? start, ReadOnlyMemory<byte>? end, CancellationToken cancellationToken = default) => FlushAsync(cancellationToken);
    }
    private sealed class InspectionDouble : ISstInspector, ILogInspector
    {
        public Task<InspectionOutcome<ISstInspectionSession>> OpenLiveAsync(ulong fileNumber, CancellationToken cancellationToken = default) => OpenFileAsync($"{fileNumber:D6}.sst", cancellationToken);
        public Task<InspectionOutcome<ISstInspectionSession>> OpenFileAsync(string path, CancellationToken cancellationToken = default) => Task.FromResult(new InspectionOutcome<ISstInspectionSession>(null, new(InspectionFailureKind.NotFound, "File not found.")));
        public Task<IReadOnlyList<LogFileItem>> ListLiveAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<LogFileItem>>([new("000001.log", "000001.log", LogKind.Wal, LogFileRole.ActiveWal, 1, 0, null)]);
        public Task<InspectionOutcome<ILogInspectionSession>> OpenLiveAsync(LogFileItem file, CancellationToken cancellationToken = default) => ((ILogInspector)this).OpenFileAsync(file.FilePath, cancellationToken);
        Task<InspectionOutcome<ILogInspectionSession>> ILogInspector.OpenFileAsync(string path, CancellationToken cancellationToken) => Task.FromResult(new InspectionOutcome<ILogInspectionSession>(null, new(InspectionFailureKind.NotFound, "File not found.")));
    }
    private sealed class ProjectionDouble : ILsmProjection
    {
        public string? LastError { get; set; }
        private LsmTreeModel? _pending;
        public LsmTreeModel? Current { get; set; } = LsmTreeModel.Create(new(1, 1, 1, DateTimeOffset.UnixEpoch, LsmShape.Default, [new(1, 0, 100, new byte[] { 1 }, new byte[] { 2 }, 1, 1)], new(2, 0, 1024, [], 0, 2, StallState.Normal, 8, 12), []));
        public bool IsLive { get; set; } = true;
        public IReadOnlyList<JobSpan> History { get; set; } = [];
        public IReadOnlyList<EngineEventItem> RecentEvents { get; set; } = [];
        public long EventsObserved => 0;
        public long EventsDropped => 0;
        public event EventHandler? Changed;
        public Task RefreshAsync(CancellationToken cancellationToken = default) { if (_pending is { } pending) { Current = pending; _pending = null; } Changed?.Invoke(this, EventArgs.Empty); return Task.CompletedTask; }
        public void HideUntilRefresh() { _pending = Current; Current = null; }
        public void Clear() { Current = null; Changed?.Invoke(this, EventArgs.Empty); }
    }
    private sealed class MetricsDouble : IMetricsService
    {
        private readonly MetricSeries[] _series = Enum.GetValues<MetricKey>().Select(k => new MetricSeries(k, "1", 10)).ToArray();
        public TimeSpan SampleInterval => TimeSpan.FromSeconds(1);
        public TimeSpan Retention => TimeSpan.FromHours(1);
        public TimeSpan LatencyWindow => TimeSpan.FromSeconds(60);
        public string MeterName => "Stratum.Engine";
        public string MeterVersion => "1.0.0";
        public int? L0CompactionTrigger => 7;
        public bool IsSampling => !IsPaused;
        public bool IsPaused { get; set; }
        public MetricSeries Series(MetricKey key) => _series[(int)key];
        public IReadOnlyList<StallInterval> Stalls => [];
        public MetricsSnapshot? Latest { get; set; }
        public event EventHandler? Sampled;
        public void Publish()
        {
            DateTimeOffset at = DateTimeOffset.UtcNow; Dictionary<MetricKey, double> values = [];
            foreach (MetricSeries series in _series) { series.Append(new(at.UtcTicks, 1)); values[series.Key] = 1; }
            Latest = new(1, at, values, 1, 1, 1, 1, true, at); Sampled?.Invoke(this, EventArgs.Empty);
        }
    }
    private sealed class WorkloadDouble : IWorkloadRunner
    {
        public WorkloadRunState Outcome { get; set; } = WorkloadRunState.Succeeded;
        public string? Error { get; set; }
        private readonly List<WorkloadResult> _results = [];
        public int Runs { get; private set; }
        public WorkloadRunState State { get; private set; }
        public WorkloadProgress? Progress { get; set; }
        public IReadOnlyList<WorkloadResult> Results => _results;
        public event EventHandler? Changed;
        public IReadOnlyList<WorkloadIssue> Validate(WorkloadSpec spec, bool sessionIsReadOnly) => spec.Workers is < 1 or > 64 ? [new("Workers", "Use 1..64 workers.")] : [];
        public Task<WorkloadResult> RunAsync(WorkloadSpec spec, CancellationToken cancellationToken = default)
        {
            State = WorkloadRunState.Idle; WorkloadResult result = new(++Runs, spec, "first", DateTimeOffset.UnixEpoch, TimeSpan.FromSeconds(1), Outcome, 1, 0, 1, 108, 1, null, new(0.001, 0.001, 0.001, 1), 1, 0, Error); _results.Insert(0, result); Changed?.Invoke(this, EventArgs.Empty); return Task.FromResult(result);
        }
        public void Drain() { State = WorkloadRunState.Draining; Changed?.Invoke(this, EventArgs.Empty); }
        public void WriteJson(IReadOnlyList<WorkloadResult> results, Utf8JsonWriter writer) { writer.WriteStartObject(); writer.WriteNumber("run", results[0].RunNumber); writer.WriteEndObject(); }
    }
}

