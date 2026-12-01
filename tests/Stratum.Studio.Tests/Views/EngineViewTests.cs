using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Stratum.Studio.Controls;
using Stratum.Studio.Services.Navigation;
using Stratum.Studio.Services.Workloads;
using Stratum.Studio.Tests.Infrastructure;
using Stratum.Studio.Tests.Lsm;
using Stratum.Studio.Tests.Services;
using Stratum.Studio.ViewModels.Inspection;
using Stratum.Studio.ViewModels.Lsm;
using Stratum.Studio.ViewModels.Metrics;
using Stratum.Studio.ViewModels.Workloads;
using Stratum.Studio.Views;

namespace Stratum.Studio.Tests.Views;

/// <summary>
/// The five engine pages rendered with their real view models over service doubles: both themes,
/// no binding errors, captures for review, and the main interactions driven by headless input.
/// </summary>
public sealed class EngineViewTests
{
    private const int Width = 1232;
    private const int Height = 830;

    private static readonly string[] ChartNames = ["ThroughputChart", "LatencyChart", "PressureChart", "PendingChart"];
    private static readonly string[] SizeBoxes = ["KeySizeBox", "ValueSizeBox"];

    public static TheoryData<string> Themes => new() { "light", "dark" };

    [Theory]
    [MemberData(nameof(Themes))]
    public Task Lsm_page_renders_the_tree_side_panel_and_jobs(string theme) => Headless.RunAsync(async () =>
    {
        (LsmViewModel model, _, FakeNavigation navigation, _) = CreateLsm();
        model.SelectedFileNumber = 263;
        await Settle();
        using BindingErrorSink.Scope errors = BindingErrorSink.Capture();

        using CapturedFrame frame = Render(new LsmView { DataContext = model }, theme, "engine-lsm-" + theme, page =>
        {
            LsmTreeView tree = Find<LsmTreeView>(page, "Tree");
            Assert.Same(model.Tree, tree.Model);
            Assert.Equal(263UL, tree.SelectedFileNumber);
            Assert.True(Find<JobTimeline>(page, "Timeline").LastBarCount > 10);
            Assert.True(Find<ListBox>(page, "EventList").ItemCount >= 5);
        });

        errors.AssertNone();
        Assert.Empty(navigation.Requests);
    });

    [Fact]
    public Task Lsm_page_selects_with_a_click_opens_with_a_double_click_and_pauses() => Headless.RunAsync(async () =>
    {
        (LsmViewModel model, _, FakeNavigation navigation, FakeLsmProjection projection) = CreateLsm();
        Window window = HeadlessCapture.Show(Host(new LsmView { DataContext = model }), ThemeVariant.Light, Width, Height);
        try
        {
            LsmTreeView tree = Find<LsmTreeView>(window, "Tree");
            ulong target = model.Tree!.Levels[1].Files[2].Number;
            Point point = tree.TranslatePoint(tree.GetFileBounds(target).Center, window)!.Value;

            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            await Settle();
            Assert.Equal(target, model.SelectedFileNumber);
            Assert.Equal(target, model.SelectedFile?.File.Number);

            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            await Settle();
            (PageKey key, object? parameter) = Assert.Single(navigation.Requests);
            Assert.Equal(PageKey.SstInspector, key);
            Assert.Equal(new SstTarget.Live(target), parameter);

            Click(window, Find<RadioButton>(window, "PausedButton"));
            Assert.False(model.IsLive);
            Assert.False(projection.IsLive);
        }
        finally
        {
            window.Close();
        }
    });

    [Theory]
    [MemberData(nameof(Themes))]
    public Task Metrics_page_renders_every_chart(string theme) => Headless.RunAsync(async () =>
    {
        MetricsViewModel model = CreateMetrics();
        await Settle();
        using BindingErrorSink.Scope errors = BindingErrorSink.Capture();

        using CapturedFrame frame = Render(new MetricsView { DataContext = model }, theme, "engine-metrics-" + theme, page =>
        {
            foreach (string name in ChartNames)
            {
                TimeSeriesChart chart = Find<TimeSeriesChart>(page, name);
                Assert.True(chart.LastStrokeCount > 0, name);
            }

            Assert.Equal(10, Find<ItemsControl>(page, "Tiles").ItemCount);
            TimeSeriesChart pressure = Find<TimeSeriesChart>(page, "PressureChart");
            TimeSeriesChart pending = Find<TimeSeriesChart>(page, "PendingChart");
            BandStrip strip = Find<BandStrip>(page, "StallStrip");
            Assert.Equal(pressure.PlotBounds.Left, pending.PlotBounds.Left);
            Assert.Equal(pressure.PlotBounds.Right, pending.PlotBounds.Right);
            Assert.Equal(pressure.PlotBounds.Left, strip.TrackBounds.Left, 3);
            Assert.Equal(pressure.PlotBounds.Right, strip.TrackBounds.Right, 3);
            Assert.All(page.GetVisualDescendants().OfType<Sparkline>(), static line => Assert.True(line.LastStrokeCount > 0));
        });

        errors.AssertNone();
    });

    [Fact]
    public Task Metrics_page_switches_window_latency_kind_and_pause() => Headless.RunAsync(async () =>
    {
        MetricsViewModel model = CreateMetrics();
        Window window = HeadlessCapture.Show(Host(new MetricsView { DataContext = model }), ThemeVariant.Light, Width, Height);
        try
        {
            await Settle();
            Click(window, Find<RadioButton>(window, "Window60"));
            Assert.Equal(TimeSpan.FromHours(1), model.Window);
            Assert.Equal(TimeSpan.FromHours(1), Find<TimeSeriesChart>(window, "ThroughputChart").Window);

            Click(window, Find<RadioButton>(window, "LatencyRead"));
            Assert.Equal(LatencyKind.Read, model.LatencyKind);

            Click(window, Find<ToggleButton>(window, "PauseButton"));
            Assert.True(model.IsPaused);
        }
        finally
        {
            window.Close();
        }
    });

    [Theory]
    [MemberData(nameof(Themes))]
    public Task Sst_page_renders_a_live_table(string theme) => Headless.RunAsync(async () =>
    {
        (SstInspectorViewModel model, _) = CreateSst();
        await model.OnNavigatedToAsync(new SstTarget.Live(82), CancellationToken.None);
        await Settle();
        model.SelectedBlock = model.Blocks.First(static block => block.Model.Ordinal == 18_208);
        await Settle();
        using BindingErrorSink.Scope errors = BindingErrorSink.Capture();

        using CapturedFrame frame = Render(new SstInspectorView { DataContext = model }, theme, "engine-sst-" + theme, page =>
        {
            Assert.Equal(InspectorState.Loaded, model.State);
            Assert.NotNull(Find<FileLayoutBar>(page, "LayoutBar").Blocks);
            Assert.True(Find<ListBox>(page, "EntryList").ItemCount > 0);
        });

        errors.AssertNone();
    });

    [Fact]
    public Task Sst_page_switches_tabs_and_loads_entries_of_a_clicked_block() => Headless.RunAsync(async () =>
    {
        (SstInspectorViewModel model, _) = CreateSst();
        await model.OnNavigatedToAsync(new SstTarget.Live(82), CancellationToken.None);
        Window window = HeadlessCapture.Show(Host(new SstInspectorView { DataContext = model }), ThemeVariant.Light, Width, Height);
        try
        {
            await Settle();
            ListBox blocks = Find<ListBox>(window, "BlockList");
            Control row = blocks.ContainerFromIndex(2)!;
            Click(window, row);
            await Settle();
            Assert.Same(model.Blocks[2], model.SelectedBlock);
            Assert.NotEmpty(model.Entries);

            Click(window, Find<RadioButton>(window, "IndexTab"));
            Assert.Equal(SstTab.Index, model.Tab);
            Assert.False(blocks.IsEffectivelyVisible);
        }
        finally
        {
            window.Close();
        }
    });

    [Theory]
    [MemberData(nameof(Themes))]
    public Task Wal_page_renders_a_torn_segment(string theme) => Headless.RunAsync(async () =>
    {
        WalInspectorViewModel model = CreateWal();
        await model.OnNavigatedToAsync(new LogTarget.Path(Path.Combine("backups", "2026-11-28", "000098.log")), CancellationToken.None);
        await Settle();
        model.SelectedRecord = model.Records.First(static record => record.Model.Ordinal == 420);
        await Settle();
        using BindingErrorSink.Scope errors = BindingErrorSink.Capture();

        using CapturedFrame frame = Render(new WalInspectorView { DataContext = model }, theme, "engine-wal-" + theme, page =>
        {
            LogBlockMap map = Find<LogBlockMap>(page, "BlockMap");
            Assert.Equal(32, map.BlockCount);
            Assert.Equal(420, map.SelectedRecordOrdinal);
            Assert.True(map.LastFragmentCount > 32);
            Assert.True(Find<ListBox>(page, "BatchList").ItemCount > 0);
        });

        errors.AssertNone();
    });

    [Fact]
    public Task Wal_page_selects_a_record_with_a_click() => Headless.RunAsync(async () =>
    {
        WalInspectorViewModel model = CreateWal();
        await model.OnNavigatedToAsync(new LogTarget.Path(Path.Combine("backups", "000098.log")), CancellationToken.None);
        Window window = HeadlessCapture.Show(Host(new WalInspectorView { DataContext = model }), ThemeVariant.Light, Width, Height);
        try
        {
            await Settle();
            ListBox records = Find<ListBox>(window, "RecordList");
            Click(window, records.ContainerFromIndex(1)!);
            await Settle();
            Assert.Same(model.Records[1], model.SelectedRecord);
            Assert.Equal(model.Records[1].Model.Ordinal, Find<LogBlockMap>(window, "BlockMap").SelectedRecordOrdinal);
        }
        finally
        {
            window.Close();
        }
    });

    [Theory]
    [MemberData(nameof(Themes))]
    public Task Workload_lab_renders_a_running_workload_and_results(string theme) => Headless.RunAsync(async () =>
    {
        (WorkloadLabViewModel model, _) = CreateLab();
        await Settle();
        model.SelectedResult = model.Results.FirstOrDefault();
        await Settle();
        using BindingErrorSink.Scope errors = BindingErrorSink.Capture();

        using CapturedFrame frame = Render(new WorkloadLabView { DataContext = model }, theme, "engine-lab-" + theme, page =>
        {
            Assert.True(Find<ListBox>(page, "ResultList").ItemCount >= 4);
            Assert.True(Find<Sparkline>(page, "RunSparkline").LastStrokeCount > 0);
        });

        errors.AssertNone();
    });

    [Fact]
    public Task Workload_lab_confirms_the_target_picks_a_workload_and_drains() => Headless.RunAsync(async () =>
    {
        (WorkloadLabViewModel model, FakeWorkloadRunner runner) = CreateLab(running: false);
        Window window = HeadlessCapture.Show(Host(new WorkloadLabView { DataContext = model }), ThemeVariant.Light, Width, Height);
        try
        {
            await Settle();
            Assert.False(model.IsTargetConfirmed);
            Click(window, Find<Button>(window, "ConfirmButton"));
            Assert.True(model.IsTargetConfirmed);

            Click(window, Find<RadioButton>(window, "MixedCard"));
            Assert.Equal(WorkloadKind.Mixed, model.Kind);

            runner.Design();
            await Settle();
            Button drain = Find<Button>(window, "DrainButton");
            Assert.True(drain.IsEffectivelyEnabled);
            Click(window, drain);
            Assert.Equal(1, runner.Drains);
        }
        finally
        {
            window.Close();
        }
    });

    [Theory]
    [MemberData(nameof(Themes))]
    public Task Workload_lab_size_inputs_fit_inside_the_configuration_panel(string theme) => Headless.RunAsync(async () =>
    {
        (WorkloadLabViewModel model, _) = CreateLab(running: false);
        Window window = HeadlessCapture.Show(Host(new WorkloadLabView { DataContext = model }), theme == "dark" ? ThemeVariant.Dark : ThemeVariant.Light,
            Width, Height);
        try
        {
            await Settle();
            foreach (string name in SizeBoxes)
            {
                TextBox box = Find<TextBox>(window, name);
                Border panel = box.GetVisualAncestors().OfType<Border>().Last(static border => border.Classes.Contains("panel"));
                Point right = box.TranslatePoint(new Point(box.Bounds.Width, 0), panel)!.Value;
                Assert.True(right.X <= panel.Bounds.Width - 14 + 0.5, $"{name} ends at {right.X:F1} of {panel.Bounds.Width:F1}");
                Assert.True(box.Bounds.Width >= 56);
            }
        }
        finally
        {
            window.Close();
        }
    });

    private static (LsmViewModel Model, FakeMaintenance Maintenance, FakeNavigation Navigation, FakeLsmProjection Projection) CreateLsm()
    {
        FakeDatabaseSession session = new();
        session.OpenSession("telemetry-db", Path.Combine("stratum", "telemetry-db"));
        var projection = FakeLsmProjection.Design();
        FakeMaintenance maintenance = new();
        FakeNavigation navigation = new();
        LsmViewModel model = new(projection, maintenance, new FakeSstInspector(), session, navigation, Clock());
        projection.Publish();
        return (model, maintenance, navigation, projection);
    }

    private static MetricsViewModel CreateMetrics()
    {
        FakeMetricsService metrics = new();
        MetricsViewModel model = new(metrics, new FakeEngineMonitor(), Clock());
        metrics.FillDesign();
        return model;
    }

    private static (SstInspectorViewModel Model, FakeSstInspector Inspector) CreateSst()
    {
        FakeDatabaseSession session = new();
        session.OpenSession("telemetry-db", Path.Combine("stratum", "telemetry-db"));
        FakeSstInspector inspector = new();
        return (new SstInspectorViewModel(inspector, new FakeFileDialogs(), new FakeNavigation(), session), inspector);
    }

    private static WalInspectorViewModel CreateWal()
    {
        FakeDatabaseSession session = new();
        session.OpenSession("telemetry-db", Path.Combine("stratum", "telemetry-db"));
        FakeFileDialogs dialogs = new();
        return new WalInspectorViewModel(new FakeLogInspector(), dialogs, dialogs, session, new FakeNavigation());
    }

    private static (WorkloadLabViewModel Model, FakeWorkloadRunner Runner) CreateLab(bool running = true)
    {
        FakeDatabaseSession session = new();
        session.OpenSession("lab-scratch", Path.Combine("stratum", "lab-scratch"));
        FakeWorkloadRunner runner = new();
        WorkloadLabViewModel model = new(runner, session, new FakeNavigation(), new FakeFileDialogs(), Clock());
        if (running)
        {
            runner.Design();
        }

        return (model, runner);
    }

    private static FakeTimeProvider Clock()
    {
        FakeTimeProvider clock = new();
        clock.Advance(LsmSamples.Now - DateTimeOffset.UnixEpoch);
        return clock;
    }

    private static Border Host(Control page) => new() { Padding = new Thickness(12), Child = page };

    private static CapturedFrame Render(Control page, string theme, string name, Action<Control> inspect) =>
        HeadlessCapture.Render(Host(page), theme == "dark" ? ThemeVariant.Dark : ThemeVariant.Light, Width, Height, name,
            inspect: window => inspect(page));

    private static T Find<T>(Visual root, string name)
        where T : Control =>
        root.GetVisualDescendants().OfType<T>().FirstOrDefault(control => control.Name == name)
        ?? root.GetLogicalDescendants().OfType<T>().First(control => control.Name == name);

    private static void Click(Window window, Control control)
    {
        Point point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task Settle()
    {
        for (int round = 0; round < 5; round++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Yield();
        }
    }
}
