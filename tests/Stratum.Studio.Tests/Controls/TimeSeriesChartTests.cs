using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Stratum.Studio.Controls;
using Stratum.Studio.Services.Metrics;
using Stratum.Studio.Tests.Infrastructure;

namespace Stratum.Studio.Tests.Controls;

/// <summary>Axis rules, decimation, labels, frame cost and captures of the time-series chart.</summary>
public sealed class TimeSeriesChartTests
{
    private static readonly double[] DecadeTicks = [0.001, 0.01];

    [Theory]
    [InlineData(0.0, "0", "Count")]
    [InlineData(4.0, "4", "Count")]
    [InlineData(35_000.0, "35k", "Rate")]
    [InlineData(112_600.0, "112.6k", "Rate")]
    [InlineData(1_920_000.0, "1.92M", "Rate")]
    [InlineData(0.0001, "0.1 ms", "Seconds")]
    [InlineData(0.00284, "2.84 ms", "Seconds")]
    [InlineData(0.00041, "0.41 ms", "Seconds")]
    [InlineData(0.000009, "9 µs", "Seconds")]
    [InlineData(1.0, "1 s", "Seconds")]
    [InlineData(0.934, "93.4%", "Ratio")]
    [InlineData(7.4, "7.4×", "Factor")]
    [InlineData(432013312.0, "412 MiB", "Bytes")]
    [InlineData(double.NaN, "–", "Count")]
    public void Values_print_in_the_design_formats(double value, string expected, string format) =>
        Assert.Equal(expected, ChartValueText.Format(value, Enum.Parse<ValueFormat>(format)));

    [Fact]
    public void Linear_axes_start_at_zero_and_end_on_a_nice_step()
    {
        (TestSeries writes, TestSeries reads) = ChartSamples.Throughput();
        ChartSpec spec = ChartSamples.ThroughputSpec(writes, reads);

        (double minimum, double maximum) = TimeSeriesChart.Range(spec, ChartSamples.Start.UtcTicks, ChartSamples.Now.UtcTicks);

        Assert.Equal(0, minimum);
        Assert.Equal(150_000, maximum);
        Assert.Equal([0, 50_000, 100_000, 150_000], TimeSeriesChart.Ticks(spec, minimum, maximum, 3));
        Assert.Equal([0, 50_000, 100_000, 150_000, 200_000], TimeSeriesChart.Ticks(spec, 0, 200_000));
    }

    [Fact]
    public void Logarithmic_axes_tick_once_per_decade()
    {
        ChartSpec fixedRange = ChartSamples.LatencySpec(ChartSamples.Latency());
        double[] ticks = TimeSeriesChart.Ticks(fixedRange, 1e-4, 10);
        Assert.Equal(6, ticks.Length);
        Assert.Equal(1e-4, ticks[0], 12);
        Assert.Equal(10, ticks[^1], 9);

        ChartSpec derived = fixedRange with { Minimum = null, Maximum = null };
        (double minimum, double maximum) = TimeSeriesChart.Range(derived, ChartSamples.Start.UtcTicks, ChartSamples.Now.UtcTicks);
        Assert.Equal(1e-4, minimum, 12);
        Assert.Equal(10, maximum, 9);

        ValueAxis axis = new(ChartScale.Logarithmic, 1e-4, 10, 0, 100);
        Assert.Equal(100, axis.Y(1e-4), 9);
        Assert.Equal(0, axis.Y(10), 9);
        Assert.Equal(60, axis.Y(1e-2), 9);
        Assert.True(double.IsNaN(axis.Y(0)));
        Assert.True(double.IsNaN(axis.Y(double.NaN)));
    }

    [Fact]
    public void Thresholds_replace_the_regular_ticks()
    {
        (TestSeries l0, _) = ChartSamples.Pressure();
        ChartSpec spec = ChartSamples.L0Spec(l0);

        Assert.Equal([0, 4, 8, 12], TimeSeriesChart.Ticks(spec, 0, 12));
        Assert.Equal((0.0, 12.0), TimeSeriesChart.Range(spec, ChartSamples.Start.UtcTicks, ChartSamples.Now.UtcTicks));
    }

    [Fact]
    public void Byte_axes_step_in_powers_of_two_and_short_plots_get_fewer_ticks()
    {
        (_, TestSeries pending) = ChartSamples.Pressure();
        ChartSpec spec = ChartSamples.PendingSpec(pending);
        const double GiB = 1024.0 * 1024 * 1024;

        Assert.Equal([0, GiB / 4, GiB / 2, GiB * 3 / 4, GiB], TimeSeriesChart.Ticks(spec, 0, GiB));
        Assert.Equal([0, GiB], TimeSeriesChart.Ticks(spec, 0, GiB, TimeSeriesChart.Divisions(48)));
        Assert.Equal(4, TimeSeriesChart.Divisions(206));
        Assert.Equal(1, TimeSeriesChart.Divisions(20));
    }

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public Task Captures_the_metrics_charts_in_both_themes(string themeName) => Headless.RunAsync(() =>
    {
        ThemeVariant theme = themeName == "dark" ? ThemeVariant.Dark : ThemeVariant.Light;
        (TestSeries writes, TestSeries reads) = ChartSamples.Throughput();
        TestSeries[] latency = ChartSamples.Latency();
        (TestSeries l0, TestSeries pending) = ChartSamples.Pressure();
        TimeSeriesChart throughput = Chart(ChartSamples.ThroughputSpec(writes, reads), 236);
        TimeSeriesChart latencyChart = Chart(ChartSamples.LatencySpec(latency), 236);
        TimeSeriesChart l0Chart = Chart(ChartSamples.L0Spec(l0), 110);
        l0Chart.ShowTimeAxis = false;
        TimeSeriesChart pendingChart = Chart(ChartSamples.PendingSpec(pending), 90);

        Grid grid = new() { ColumnDefinitions = new ColumnDefinitions("1.25*,12,*"), RowDefinitions = new RowDefinitions("Auto,12,Auto") };
        grid.Children.Add(Panel("Throughput fell to zero writes for 2.1 s at 11:38:21", throughput));
        grid.Children.Add(Column(Panel("Write latency p99 2.84 ms, 2.1 s at the stop", latencyChart), 2));
        grid.Children.Add(Row(Panel("Engine pressure", l0Chart, pendingChart), 2));
        Border host = new() { Padding = new Thickness(12), Child = grid };

        string?[] labels = [];
        using CapturedFrame frame = HeadlessCapture.Render(host, theme, 1232, 640, "metrics-charts-" + themeName, inspect: _ => labels =
        [
            throughput.EndLabelText(1), throughput.EndLabelText(0), latencyChart.EndLabelText(3), l0Chart.EndLabelText(0), pendingChart.EndLabelText(0),
        ]);

        Color accent = Token("Brush.Accent", theme);
        double x = throughput.PlotBounds.Right - 3;
        double y = throughput.Axis.Y(writes.ValueAt(writes.Count - 1));
        Point point = throughput.TranslatePoint(new Point(x, y), host)!.Value;
        Assert.True(NearColor(frame, (int)point.X, (int)point.Y, accent, 2), "the primary series is drawn in the accent colour");
        Assert.Equal(["writes 48.2k", "reads 112.6k", "p99 2.84 ms", "L0 4", "pending 412 MiB"], labels);

        Color stopped = Token("Brush.State.Stopped.Subtle", theme);
        double stopX = throughput.PlotBounds.Left + (330.0 / 900 * throughput.PlotBounds.Width);
        Point band = throughput.TranslatePoint(new Point(stopX, throughput.PlotBounds.Top + 4), host)!.Value;
        Assert.Equal(stopped, frame.PixelAt((int)band.X, (int)band.Y));
    });

    [Fact]
    public Task End_labels_never_overlap_and_stay_inside_the_chart() => Headless.RunAsync(() =>
    {
        TestSeries[] series = [new(), new(), new()];
        for (int second = 0; second <= 60; second++)
        {
            for (int index = 0; index < series.Length; index++)
            {
                series[index].Add(ChartSamples.Now - TimeSpan.FromSeconds(60 - second), 100 + (index * 0.01));
            }
        }

        ChartSpec spec = new([new ChartLine(series[0], "a", ChartEmphasis.Secondary), new ChartLine(series[1], "b", ChartEmphasis.Secondary),
            new ChartLine(series[2], "c", ChartEmphasis.Primary)], ChartScale.Linear, ValueFormat.Count, 0, 100, [], false);
        TimeSeriesChart chart = Chart(spec, 120);
        chart.Window = TimeSpan.FromMinutes(1);

        double[] tops = [];
        using CapturedFrame frame = HeadlessCapture.Render(new Border { Padding = new Thickness(12), Child = chart }, ThemeVariant.Light, 600, 160, "chart-labels",
            inspect: _ => tops = [chart.EndLabelTop(0), chart.EndLabelTop(1), chart.EndLabelTop(2)]);

        Array.Sort(tops);
        Assert.True(tops[0] >= 0);
        Assert.True(tops[1] - tops[0] >= 14 - 1e-9 && tops[2] - tops[1] >= 14 - 1e-9);
        Assert.True(tops[2] <= chart.Bounds.Height - 14 + 1e-9);
    });

    [Fact]
    public Task Gaps_break_the_line_and_empty_charts_render_nothing() => Headless.RunAsync(() =>
    {
        TestSeries series = new();
        for (int second = 0; second <= 120; second++)
        {
            series.Add(ChartSamples.Now - TimeSpan.FromSeconds(120 - second), second is > 40 and < 80 ? double.NaN : 0.002);
        }

        ChartSpec spec = new([new ChartLine(series, "p99", ChartEmphasis.Primary)], ChartScale.Logarithmic, ValueFormat.Seconds, null, null, [], false);
        TimeSeriesChart chart = Chart(spec, 160);
        chart.Window = TimeSpan.FromMinutes(2);
        double[] ticks = [];
        using (CapturedFrame frame = HeadlessCapture.Render(chart, ThemeVariant.Light, 600, 160, "chart-gap",
            inspect: _ => ticks = [.. chart.TickValues.Select(v => Math.Round(v, 6))]))
        {
            Assert.InRange(chart.LastStrokeCount, 2, 400);
            Assert.Equal(DecadeTicks, ticks);
        }

        TimeSeriesChart empty = Chart(new ChartSpec([new ChartLine(new TestSeries(), "x", ChartEmphasis.Primary)], ChartScale.Linear,
            ValueFormat.Count, null, null, [], false), 160);
        using CapturedFrame none = HeadlessCapture.Render(empty, ThemeVariant.Dark, 600, 160, "chart-empty");
        Assert.Equal(0, empty.LastStrokeCount);
        Assert.Null(empty.EndLabelText(0));
    });

    [Fact]
    public Task Redraws_are_bounded_by_the_plot_width_and_allocate_only_for_text() => Headless.RunAsync(() =>
    {
        TestSeries[] latency = ChartSamples.Latency();
        TestSeries dense = new();
        for (int index = 0; index < 3600; index++)
        {
            dense.Add(ChartSamples.Now - TimeSpan.FromSeconds(3600 - index), Math.Sin(index / 7.0) * 1000 + 2000);
        }

        ChartSpec spec = new([.. ChartSamples.LatencySpec(latency).Lines, new ChartLine(dense, "dense", ChartEmphasis.Secondary)],
            ChartScale.Linear, ValueFormat.Count, null, null, [], false);
        TimeSeriesChart chart = Chart(spec, 240);
        chart.Window = TimeSpan.FromHours(1);
        Window window = HeadlessCapture.Show(chart, ThemeVariant.Light, 800, 240);
        try
        {
            using RenderTargetBitmap target = new(new PixelSize(800, 240));
            using (DrawingContext warm = target.CreateDrawingContext())
            {
                chart.Render(warm);
            }

            long allocated = 0;
            const int Frames = 20;
            for (int frame = 0; frame < Frames; frame++)
            {
                using DrawingContext context = target.CreateDrawingContext();
                long before = GC.GetAllocatedBytesForCurrentThread();
                chart.Render(context);
                allocated += GC.GetAllocatedBytesForCurrentThread() - before;
            }

            double width = chart.PlotBounds.Width;
            Assert.InRange(chart.LastStrokeCount, 1, (int)(spec.Lines.Count * width * 3));
            Assert.True(allocated / Frames < 4096, $"{allocated / Frames} bytes per redraw");
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task Sparklines_draw_their_own_range() => Headless.RunAsync(() =>
    {
        TestSeries series = new();
        for (int index = 0; index < 600; index++)
        {
            series.Add(ChartSamples.Now - TimeSpan.FromSeconds(600 - index), 7.1 + (index / 2000.0));
        }

        Sparkline line = new() { Series = series, Width = 92, Height = 26 };
        using CapturedFrame frame = HeadlessCapture.Render(new Border { Padding = new Thickness(8), Child = line }, ThemeVariant.Dark, 120, 50, "sparkline-dark");

        Assert.InRange(line.LastStrokeCount, 10, 300);
        Sparkline flat = new() { Series = new TestSeries(), Width = 92, Height = 26 };
        using CapturedFrame empty = HeadlessCapture.Render(flat, ThemeVariant.Light, 120, 50, "sparkline-empty");
        Assert.Equal(0, flat.LastStrokeCount);
    });

    private static TimeSeriesChart Chart(ChartSpec spec, double height) => new()
    {
        Spec = spec,
        Window = ChartSamples.Window,
        Now = ChartSamples.Now,
        Bands = ChartSamples.Stalls,
        Height = height,
    };

    private static Border Panel(string title, params Control[] charts)
    {
        StackPanel stack = new() { Spacing = 6 };
        stack.Children.Add(new TextBlock { Text = title, Classes = { "strong" } });
        foreach (Control chart in charts)
        {
            stack.Children.Add(chart);
        }

        return new Border { Classes = { "panel" }, Padding = new Thickness(14, 12), Child = stack, VerticalAlignment = VerticalAlignment.Top };
    }

    private static Control Column(Control control, int column)
    {
        Grid.SetColumn(control, column);
        return control;
    }

    private static Control Row(Control control, int row)
    {
        Grid.SetRow(control, row);
        return control;
    }

    private static Color Token(string key, ThemeVariant theme) =>
        Application.Current!.TryGetResource(key, theme, out object? value) && value is ISolidColorBrush brush ? brush.Color : throw new InvalidOperationException(key);

    private static bool NearColor(CapturedFrame frame, int x, int y, Color expected, int radius)
    {
        for (int dy = -radius; dy <= radius; dy++)
        {
            for (int dx = -radius; dx <= radius; dx++)
            {
                if (frame.PixelAt(x + dx, y + dy) == expected)
                {
                    return true;
                }
            }
        }

        return false;
    }
}
