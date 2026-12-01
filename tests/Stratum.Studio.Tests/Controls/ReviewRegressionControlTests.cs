using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Stratum.Studio.Controls;
using Stratum.Studio.Services.Inspection;
using Stratum.Studio.Services.Lsm;
using Stratum.Studio.Services.Metrics;
using Stratum.Studio.Services.Ui;
using Stratum.Studio.Tests.Infrastructure;
using Stratum.Studio.Tests.Lsm;
using Stratum.Studio.Tests.Services;

namespace Stratum.Studio.Tests.Controls;

/// <summary>Regression tests for the findings of the phase 6B review of the custom controls.</summary>
public sealed class ReviewRegressionControlTests
{
    private const long MiB = LsmSamples.MiB;

    private static readonly double[][] RangeData =
    [
        [],
        [double.NaN, double.PositiveInfinity, double.NegativeInfinity],
        [1e308, 1.7e308],
        [-1e308, 0.001, 3],
    ];

    [Fact]
    public async Task Axis_ranges_and_ticks_stay_finite_and_bounded_for_any_fixed_bounds()
    {
        TestSeries series = new();
        series.Add(ChartSamples.Now - TimeSpan.FromSeconds(1), 0.001);
        series.Add(ChartSamples.Now, 0.1);
        ChartSpec logarithmic = new([new ChartLine(series, "p99", ChartEmphasis.Primary)], ChartScale.Logarithmic, ValueFormat.Seconds, 0, 1, [], false);
        ChartSpec linear = logarithmic with { Scale = ChartScale.Linear, Minimum = 5, Maximum = 5 };

        Task<(double, double, double[], double[], double[], double[], (double, double))> work = Task.Run(() =>
        {
            (double minimum, double maximum) = TimeSeriesChart.Range(logarithmic, ChartSamples.Start.UtcTicks, ChartSamples.Now.UtcTicks);
            return (minimum, maximum, TimeSeriesChart.Ticks(logarithmic, 0, 1), TimeSeriesChart.Ticks(logarithmic, -5, 1),
                TimeSeriesChart.Ticks(logarithmic, 1e-12, 1e300), TimeSeriesChart.Ticks(linear, 3, 3),
                TimeSeriesChart.Range(linear, ChartSamples.Start.UtcTicks, ChartSamples.Now.UtcTicks));
        }, TestContext.Current.CancellationToken);

        Task finished = await Task.WhenAny(work, Task.Delay(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        Assert.True(ReferenceEquals(finished, work), "tick generation did not terminate");
        (double low, double high, double[] zero, double[] negative, double[] huge, double[] flat, (double Minimum, double Maximum) linearRange) = await work;
        Assert.True(low > 0 && high > low && double.IsFinite(high), $"{low} .. {high}");
        Assert.Empty(zero);
        Assert.Empty(negative);
        Assert.InRange(huge.Length, 1, TimeSeriesChart.MaxTicks);
        Assert.Empty(flat);
        Assert.True(linearRange.Maximum > linearRange.Minimum);
    }

    [Theory]
    [InlineData("Linear", 1e20, 1e20)]
    [InlineData("Linear", 5.0, 5.0)]
    [InlineData("Linear", 7.0, 3.0)]
    [InlineData("Linear", double.NaN, double.NaN)]
    [InlineData("Linear", double.NegativeInfinity, double.PositiveInfinity)]
    [InlineData("Linear", double.PositiveInfinity, double.NegativeInfinity)]
    [InlineData("Linear", -1e308, 1e308)]
    [InlineData("Linear", 1e308, 1e308)]
    [InlineData("Logarithmic", 0.0, 1.0)]
    [InlineData("Logarithmic", -5.0, 1.0)]
    [InlineData("Logarithmic", 1.0, double.PositiveInfinity)]
    [InlineData("Logarithmic", double.NaN, double.NaN)]
    [InlineData("Logarithmic", 1e308, 1e308)]
    [InlineData("Logarithmic", 1e-320, 1e-319)]
    [InlineData("Logarithmic", 10.0, 1.0)]
    public void Every_range_is_finite_and_increasing(string scale, double minimum, double maximum)
    {
        bool logarithmic = scale == "Logarithmic";
        foreach (double[] values in RangeData)
        {
            TestSeries series = new();
            for (int index = 0; index < values.Length; index++)
            {
                series.Add(ChartSamples.Now - TimeSpan.FromSeconds(values.Length - index), values[index]);
            }

            ChartSpec spec = new([new ChartLine(series, "x", ChartEmphasis.Primary)], Enum.Parse<ChartScale>(scale),
                logarithmic ? ValueFormat.Seconds : ValueFormat.Count, minimum, maximum, [], false);
            (double low, double high) = TimeSeriesChart.Range(spec, ChartSamples.Start.UtcTicks, ChartSamples.Now.UtcTicks);

            Assert.True(double.IsFinite(low) && double.IsFinite(high) && high > low && double.IsFinite(high - low), $"{low} .. {high}");
            Assert.True(!logarithmic || low > 0, $"log minimum {low}");
            ValueAxis axis = new(spec.Scale, low, high, 0, 100);
            Assert.True(double.IsFinite(axis.Y(logarithmic ? high : (low + high) / 2)));
            Assert.InRange(TimeSeriesChart.Ticks(spec, low, high).Length, 0, TimeSeriesChart.MaxTicks);
        }
    }

    [Fact]
    public void Range_allocates_nothing_for_an_array_backed_spec()
    {
        (TestSeries writes, TestSeries reads) = ChartSamples.Throughput();
        ChartSpec spec = ChartSamples.ThroughputSpec(writes, reads) with
        {
            Thresholds = [new ChartThreshold(60_000, "limit", BadgeKind.Slowdown)],
        };
        long start = ChartSamples.Start.UtcTicks;
        long end = ChartSamples.Now.UtcTicks;
        _ = TimeSeriesChart.Range(spec, start, end);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int round = 0; round < 100; round++)
        {
            _ = TimeSeriesChart.Range(spec, start, end);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public Task End_labels_follow_the_sample_shown_when_now_moves_back() => Headless.RunAsync(() =>
    {
        TestSeries series = new();
        DateTimeOffset first = ChartSamples.Now - TimeSpan.FromSeconds(30);
        series.Add(first, 10);
        series.Add(ChartSamples.Now, 20);
        TimeSeriesChart chart = new()
        {
            Spec = new ChartSpec([new ChartLine(series, "x", ChartEmphasis.Primary)], ChartScale.Linear, ValueFormat.Count, 0, 40, [], false),
            Window = TimeSpan.FromMinutes(5),
            Now = ChartSamples.Now,
            Height = 160,
        };
        Window window = HeadlessCapture.Show(chart, ThemeVariant.Light, 600, 160);
        try
        {
            using (HeadlessCapture.Capture(window, "review-chart-label-now"))
            {
                Assert.Equal("x 20", chart.EndLabelText(0));
            }

            chart.Now = first;
            using (HeadlessCapture.Capture(window, "review-chart-label-earlier"))
            {
                Assert.Equal("x 10", chart.EndLabelText(0));
            }
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task Replaced_text_layouts_are_disposed_and_all_are_released_on_detach() => Headless.RunAsync(() =>
    {
        TestSeries series = new();
        DateTimeOffset at = ChartSamples.Now - TimeSpan.FromMinutes(4);
        series.Add(at, 1);
        ChartSpec Spec(int thresholds) => new([new ChartLine(series, "x", ChartEmphasis.Primary)], ChartScale.Linear, ValueFormat.Count, null, null,
            [.. Enumerable.Range(1, thresholds).Select(value => new ChartThreshold(value * 5, $"{value * 5} trig", BadgeKind.Neutral))], false);
        TimeSeriesChart chart = new() { Spec = Spec(2), Window = TimeSpan.FromMinutes(5), Height = 200 };
        Window window = HeadlessCapture.Show(chart, ThemeVariant.Light, 600, 200);
        try
        {
            for (int round = 0; round < 40; round++)
            {
                // New samples move the auto range (tick labels replaced), and every round swaps the spec
                // (threshold and end labels replaced).
                at += TimeSpan.FromSeconds(5);
                series.Add(at, Math.Pow(1.6, round));
                chart.Spec = Spec(2 + (round % 3));
                chart.Revision = round;
                using CapturedFrame frame = HeadlessCapture.Capture(window, "review-chart-layouts");
            }

            // At most: ticks, four thresholds, one end label, "now" and the cached time labels.
            Assert.True(chart.LiveLayoutCount < 24, $"{chart.LiveLayoutCount} layouts alive");
        }
        finally
        {
            window.Close();
        }

        Dispatcher.UIThread.RunJobs();
        Assert.Equal(0, chart.LiveLayoutCount);
    });

    [Fact]
    public Task Charts_and_the_stall_strip_sharing_an_alignment_use_the_same_plot_margins() => Headless.RunAsync(() =>
    {
        (TestSeries l0, TestSeries pending) = ChartSamples.Pressure();
        ChartAlignment alignment = new();
        TimeSeriesChart top = new() { Spec = ChartSamples.L0Spec(l0), ShowTimeAxis = false, Height = 110, Alignment = alignment };
        BandStrip strip = new() { Caption = "stall", Detail = "53.6 s total", Height = 14, Alignment = alignment, Bands = ChartSamples.Stalls };
        TimeSeriesChart bottom = new()
        {
            Spec = ChartSamples.PendingSpec(pending) with
            {
                Lines = [new ChartLine(pending, "pending compaction bytes", ChartEmphasis.Primary, FillBelow: true, State: BadgeKind.Compaction)],
            },
            Height = 110,
            Alignment = alignment,
        };
        top.Now = bottom.Now = strip.Now = ChartSamples.Now;
        top.Window = bottom.Window = strip.Window = ChartSamples.Window;
        StackPanel stack = new() { Spacing = 4, Children = { top, strip, bottom } };

        (Rect Top, Rect Bottom, Rect Strip, double Right) seen = default;
        using CapturedFrame frame = HeadlessCapture.Render(new Border { Padding = new Thickness(12), Child = stack }, ThemeVariant.Light, 700, 300,
            "review-chart-alignment", inspect: _ => seen = (top.PlotBounds, bottom.PlotBounds, strip.TrackBounds, alignment.Right));

        Assert.Equal(seen.Top.Left, seen.Bottom.Left);
        Assert.Equal(seen.Top.Right, seen.Bottom.Right);
        Assert.Equal(seen.Top.Left, seen.Strip.Left, 3);
        Assert.Equal(seen.Top.Right, seen.Strip.Right, 3);
        Assert.True(seen.Right > 104, "the long end label widened the shared margin");
        Assert.Equal(0, alignment.Right);
    });

    [Fact]
    public Task The_block_map_draws_only_the_rows_in_view() => Headless.RunAsync(() =>
    {
        const int Blocks = 32_768;
        List<LogBlockSegment> segments = new(Blocks * 2);
        for (int block = 0; block < Blocks; block++)
        {
            segments.Add(new LogBlockSegment(block, 0, 20_000, FragmentKind.Full, block * 2));
            segments.Add(new LogBlockSegment(block, 20_000, LogBlockMap.BlockBytes - 20_000, FragmentKind.First, (block * 2) + 1));
        }

        LogBlockMap map = new() { Segments = segments };
        ScrollViewer viewer = new() { Height = 200, Content = map };
        Window window = HeadlessCapture.Show(viewer, ThemeVariant.Light, 800, 200);
        try
        {
            using (HeadlessCapture.Capture(window, "review-block-map-top"))
            {
                Assert.Equal(Blocks, map.BlockCount);
                Assert.Equal(0, map.LastFirstRow);
                Assert.InRange(map.LastRowCount, 1, 12);
                Assert.InRange(map.LastFragmentCount, 1, 12 * 4 * 2);
            }

            viewer.Offset = new Vector(0, 100_000);
            using (HeadlessCapture.Capture(window, "review-block-map-scrolled"))
            {
                Assert.InRange(map.LastFirstRow, 4_900, 5_100);
                Assert.InRange(map.LastRowCount, 1, 12);
            }
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task Level_zero_lanes_scroll_and_always_show_the_selected_file() => Headless.RunAsync(() =>
    {
        LsmSnapshotSource source = LsmSamples.Design();
        List<LsmFileSource> files = [.. source.Files];
        for (int index = 0; index < 96; index++)
        {
            files.Add(new LsmFileSource((ulong)(5000 + index), 0, 30 * MiB, "b"u8.ToArray(), "x"u8.ToArray(), 1, 2));
        }

        var model = LsmTreeModel.Create(source with { Files = files });
        LsmTreeView view = new() { Model = model, Clock = TimeProvider.System, IsAnimated = false };
        Window window = HeadlessCapture.Show(new Border { Padding = new Thickness(12), Child = view }, ThemeVariant.Light, 900, 720);
        try
        {
            LsmLevel zero = model.Levels[0];
            Assert.Equal(100, zero.Files.Length);
            Rect first = view.GetFileBounds(zero.Files[0].Number);
            Assert.True(first.Height >= 6, "lanes keep a clickable height");
            Assert.Equal(default, view.GetFileBounds(zero.Files[^1].Number));

            view.SelectedFileNumber = zero.Files[^1].Number;
            Rect last = view.GetFileBounds(zero.Files[^1].Number);
            Assert.True(last.Width > 0, "the selected lane is scrolled into view");
            Assert.Equal(zero.Files[^1].Number, view.HitTest(last.Center)?.Number);
            Assert.Equal(default, view.GetFileBounds(zero.Files[0].Number));
            using (HeadlessCapture.Capture(window, "review-l0-lanes-scrolled"))
            {
            }

            Point wheel = view.TranslatePoint(new Point(last.Center.X, last.Center.Y), window)!.Value;
            for (int step = 0; step < 60; step++)
            {
                window.MouseWheel(wheel, new Vector(0, 1));
            }

            Assert.True(view.GetFileBounds(zero.Files[0].Number).Width > 0, "the wheel scrolls back to the newest lanes");
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public void Single_key_files_get_their_own_ordered_space_on_the_axis()
    {
        List<LsmFileSource> files =
        [
            new(1, 1, MiB, "a"u8.ToArray(), "a"u8.ToArray(), 1, 1),
            new(2, 1, MiB, "b"u8.ToArray(), "b"u8.ToArray(), 2, 2),
            new(3, 1, 4 * MiB, "c"u8.ToArray(), "d"u8.ToArray(), 3, 4),
            new(4, 2, 8 * MiB, "a"u8.ToArray(), "d"u8.ToArray(), 1, 4),
        ];
        var model = LsmTreeModel.Create(new LsmSnapshotSource(1, 1, 1, LsmSamples.Now, LsmShape.Default, files,
            new LsmMemorySource(1, 0, 32 * MiB, [], 0, 2, StallState.Normal, 8, 12), []));

        Assert.True(model.TryGetFile(1, out LsmFile? a));
        Assert.True(model.TryGetFile(2, out LsmFile? b));
        Assert.True(model.TryGetFile(3, out LsmFile? cd));
        Assert.True(model.TryGetFile(4, out LsmFile? whole));
        Assert.True(a.KeyEnd > a.KeyStart, "a point file takes space");
        Assert.True(b.KeyStart >= a.KeyEnd && b.KeyEnd > b.KeyStart, "a second point file follows the first");
        Assert.True(cd.KeyStart >= b.KeyEnd && cd.KeyEnd > cd.KeyStart);
        Assert.Equal((0.0, 1.0), (whole.KeyStart, whole.KeyEnd));
    }

    [Fact]
    public Task Close_stall_labels_never_overlap_and_stay_in_the_tool_tip() => Headless.RunAsync(() =>
    {
        TimelineBar[] stalls =
        [
            new(0.30, 0.31, "slowdown 11.6 s · L0 reached 8", BadgeKind.Slowdown),
            new(0.32, 0.33, "stopped 2.0 s · L0 reached 12", BadgeKind.Stopped),
            new(0.34, 0.35, "slowdown 3.0 s · L0 reached 8", BadgeKind.Slowdown),
            new(0.90, 0.91, "slowdown 1.0 s · L0 reached 8", BadgeKind.Slowdown),
        ];
        JobTimeline timeline = new() { Stalls = stalls, Width = 800 };

        using CapturedFrame frame = HeadlessCapture.Render(new Border { Padding = new Thickness(12), Child = timeline }, ThemeVariant.Light, 840, 120,
            "review-timeline-labels");

        IReadOnlyList<Rect> placed = timeline.PlacedStallLabels;
        Assert.NotEmpty(placed);
        for (int i = 0; i < placed.Count; i++)
        {
            for (int j = i + 1; j < placed.Count; j++)
            {
                Assert.False(placed[i].Intersects(placed[j]), $"labels {i} and {j} overlap");
            }
        }

        string tip = Assert.IsType<string>(ToolTip.GetTip(timeline));
        Assert.All(stalls, bar => Assert.Contains(bar.Label!, tip, StringComparison.Ordinal));
    });

    [Fact]
    public async Task A_save_canceled_while_the_dialog_is_open_never_opens_the_file()
    {
        using CancellationTokenSource cancel = new();
        FakeDialogs dialogs = new(cancel, cancelOnOpen: false);
        TopLevelServices services = new(dialogs);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            services.CreateAsync("Export", "run.json", new FileFilter("JSON", ["*.json"]), cancel.Token));
        Assert.Equal(0, dialogs.Opened);

        using CancellationTokenSource late = new();
        FakeDialogs lateDialogs = new(late, cancelOnOpen: true);
        TopLevelServices lateServices = new(lateDialogs);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            lateServices.CreateAsync("Export", "run.json", new FileFilter("JSON", ["*.json"]), late.Token));
        Assert.Equal(1, lateDialogs.Opened);
        Assert.True(lateDialogs.Stream.Disposed, "a stream opened as cancellation arrived is disposed");

        using CancellationTokenSource pick = new();
        TopLevelServices pickServices = new(new FakeDialogs(pick, cancelOnOpen: false));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pickServices.PickFileAsync("Open", [], pick.Token));

        // A fresh token, canceled only while the folder dialog is open.
        using CancellationTokenSource folder = new();
        TopLevelServices folderServices = new(new FakeDialogs(folder, cancelOnOpen: false));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => folderServices.PickFolderAsync("Open", folder.Token));

        using CancellationTokenSource none = new();
        TopLevelServices quiet = new(new FakeDialogs(none, cancelOnOpen: false, cancels: false));
        await using Stream? stream = await quiet.CreateAsync("Export", "run.json", new FileFilter("JSON", ["*.json"]), none.Token);
        Assert.NotNull(stream);
    }

    [Fact]
    public Task The_selected_file_is_announced_and_keyboard_focus_is_visible() => Headless.RunAsync(() =>
    {
        var model = LsmTreeModel.Create(LsmSamples.Design());
        LsmTreeView view = new() { Model = model, IsAnimated = false };
        Border host = new() { Padding = new Thickness(12), Child = view };
        Window window = HeadlessCapture.Show(host, ThemeVariant.Light, 900, 660);
        try
        {
            AutomationPeer peer = ControlAutomationPeer.CreatePeerForElement(view);
            IValueProvider value = Assert.IsAssignableFrom<IValueProvider>(peer.GetProvider<IValueProvider>());
            Assert.Equal("No file selected", value.Value);
            Assert.True(value.IsReadOnly);
            List<string?> announced = [];
            peer.PropertyChanged += (_, e) =>
            {
                if (e.Property == ValuePatternIdentifiers.ValueProperty)
                {
                    announced.Add(e.NewValue as string);
                }
            };

            view.Focus(NavigationMethod.Tab);
            window.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null);
            LsmFile selected = model.Levels[0].Files[0];
            Assert.Equal(selected.Number, view.SelectedFileNumber);
            Assert.StartsWith(selected.FileName + ", level 0", value.Value, StringComparison.Ordinal);
            window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            Assert.Equal([value.Value], announced.Skip(1));
            Assert.StartsWith(selected.FileName, announced[0], StringComparison.Ordinal);

            using CapturedFrame frame = HeadlessCapture.Capture(window, "review-lsm-focus-light");
            Color accent = Application.Current!.TryGetResource("Brush.Accent", ThemeVariant.Light, out object? brush) && brush is ISolidColorBrush solid
                ? solid.Color
                : throw new InvalidOperationException();
            Point edge = view.TranslatePoint(new Point(2, 300), window)!.Value;
            Assert.True(view.IsFocused);
            bool ring = false;
            for (int dx = -1; dx <= 1; dx++)
            {
                ring |= frame.PixelAt((int)edge.X + dx, (int)edge.Y) == accent;
            }

            Assert.True(ring, "the keyboard focus ring is drawn in the accent colour");
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task Model_updates_that_change_or_remove_the_selected_file_are_announced() => Headless.RunAsync(() =>
    {
        LsmSnapshotSource source = LsmSamples.Design();
        var model = LsmTreeModel.Create(source);
        LsmFile chosen = model.Levels[1].Files[2];
        LsmTreeView view = new() { Model = model, IsAnimated = false, SelectedFileNumber = chosen.Number };
        Window window = HeadlessCapture.Show(new Border { Padding = new Thickness(12), Child = view }, ThemeVariant.Light, 900, 660);
        try
        {
            AutomationPeer peer = ControlAutomationPeer.CreatePeerForElement(view);
            List<string?> announced = [];
            peer.PropertyChanged += (_, e) =>
            {
                if (e.Property == ValuePatternIdentifiers.ValueProperty)
                {
                    announced.Add(e.NewValue as string);
                }
            };

            // The same file grows: its description (size) changes.
            List<LsmFileSource> grown = [.. source.Files.Select(file => file.Number == chosen.Number ? file with { SizeBytes = 2 * MiB } : file)];
            view.Model = LsmTreeModel.Create(source with { Files = grown });
            Assert.Single(announced);
            Assert.Contains("2 MiB", announced[0], StringComparison.Ordinal);

            // The file is compacted away: the selection description becomes "No file selected".
            view.Model = LsmTreeModel.Create(source with { Files = [.. source.Files.Where(file => file.Number != chosen.Number)] });
            Assert.Equal(["No file selected"], announced.Skip(1));
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task The_selected_level_zero_lane_stays_in_view_after_resize_and_newer_files() => Headless.RunAsync(() =>
    {
        LsmSnapshotSource source = LsmSamples.Design();
        List<LsmFileSource> files = [.. source.Files];
        for (int index = 0; index < 40; index++)
        {
            files.Add(new LsmFileSource((ulong)(5000 + index), 0, 30 * MiB, "b"u8.ToArray(), "x"u8.ToArray(), 1, 2));
        }

        var model = LsmTreeModel.Create(source with { Files = files });
        LsmFile oldest = model.Levels[0].Files[^1];
        LsmTreeView view = new() { Model = model, IsAnimated = false, SelectedFileNumber = oldest.Number };
        Window window = HeadlessCapture.Show(new Border { Padding = new Thickness(12), Child = view }, ThemeVariant.Light, 900, 900);
        try
        {
            Assert.True(view.GetFileBounds(oldest.Number).Width > 0);

            // Shrinking the control leaves fewer lanes; the selection stays visible.
            window.Height = 600;
            Dispatcher.UIThread.RunJobs();
            using (HeadlessCapture.Capture(window, "review-l0-resized"))
            {
                Assert.True(view.GetFileBounds(oldest.Number).Width > 0, "the selection is still shown after a resize");
            }

            // Twenty newer flushes push the oldest file twenty lanes down.
            for (int index = 0; index < 20; index++)
            {
                files.Add(new LsmFileSource((ulong)(6000 + index), 0, 30 * MiB, "c"u8.ToArray(), "w"u8.ToArray(), 3, 4));
            }

            view.Model = LsmTreeModel.Create(source with { Files = files });
            using (HeadlessCapture.Capture(window, "review-l0-newer-files"))
            {
                Rect bounds = view.GetFileBounds(oldest.Number);
                Assert.True(bounds.Width > 0, "the selection is still shown after newer files arrive");
                Assert.Equal(oldest.Number, view.HitTest(bounds.Center)?.Number);
            }
        }
        finally
        {
            window.Close();
        }
    });

    private sealed class FakeDialogs(CancellationTokenSource cancel, bool cancelOnOpen, bool cancels = true) : IDialogHost
    {
        public int Opened { get; private set; }

        public TrackingStream Stream { get; } = new();

        public Task<string?> PickFolderAsync(string title)
        {
            Cancel();
            return Task.FromResult<string?>("folder");
        }

        public Task<string?> PickFileAsync(string title, IReadOnlyList<FileFilter> filters)
        {
            Cancel();
            return Task.FromResult<string?>("file.sst");
        }

        public Task<Func<Task<Stream>>?> PickSaveTargetAsync(string title, string suggestedName, FileFilter filter)
        {
            if (!cancelOnOpen)
            {
                Cancel();
            }

            return Task.FromResult<Func<Task<Stream>>?>(Open);
        }

        public Task SetClipboardTextAsync(string text) => Task.CompletedTask;

        private Task<Stream> Open()
        {
            Opened++;
            if (cancelOnOpen)
            {
                Cancel();
            }

            return Task.FromResult<Stream>(Stream);
        }

        private void Cancel()
        {
            if (cancels)
            {
                cancel.Cancel();
            }
        }
    }

    private sealed class TrackingStream : MemoryStream
    {
        public bool Disposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }
}
