using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Styling;
using Stratum.Studio.Services.Metrics;

namespace Stratum.Studio.Controls;

/// <summary>Vertical mapping of a chart: scale and value range onto a plot rectangle.</summary>
/// <param name="Scale">Linear or logarithmic.</param>
/// <param name="Minimum">Value at the bottom edge (positive on logarithmic axes).</param>
/// <param name="Maximum">Value at the top edge.</param>
/// <param name="Top">Top edge in pixels.</param>
/// <param name="Bottom">Bottom edge in pixels.</param>
internal readonly record struct ValueAxis(ChartScale Scale, double Minimum, double Maximum, double Top, double Bottom)
{
    /// <summary>Returns the pixel row of <paramref name="value"/>, or NaN when it cannot be drawn (NaN, or not positive on a log axis).</summary>
    public double Y(double value)
    {
        if (double.IsNaN(value))
        {
            return double.NaN;
        }

        double fraction;
        if (Scale == ChartScale.Logarithmic)
        {
            if (value <= 0)
            {
                return double.NaN;
            }

            fraction = (Math.Log10(value) - Math.Log10(Minimum)) / (Math.Log10(Maximum) - Math.Log10(Minimum));
        }
        else
        {
            fraction = (value - Minimum) / (Maximum - Minimum);
        }

        fraction = Math.Clamp(fraction, -0.02, 1.02);
        return Bottom - (fraction * (Bottom - Top));
    }
}

/// <summary>
/// Draws one series into a plot rectangle with min/max decimation per pixel column: each column draws at
/// most one vertical stroke plus one connecting segment, so the cost follows the plot width, not the
/// number of samples. NaN samples break the line. Nothing is allocated.
/// </summary>
internal static class ChartDrawing
{
    /// <summary>Returns the index of the first point at or after <paramref name="ticks"/> (Count when none).</summary>
    public static int FirstIndexAtOrAfter(IChartSeries series, long ticks)
    {
        ArgumentNullException.ThrowIfNull(series);
        int low = 0;
        int high = series.Count;
        while (low < high)
        {
            int middle = (low + high) >>> 1;
            if (series.TicksAt(middle) < ticks)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return low;
    }

    /// <summary>
    /// Draws <paramref name="series"/> between <paramref name="startTicks"/> and <paramref name="endTicks"/>
    /// across <paramref name="plot"/>; returns the number of strokes drawn. With <paramref name="fill"/>, the
    /// area down to the axis bottom is filled one pixel column at a time.
    /// </summary>
    public static int DrawSeries(
        DrawingContext context,
        IChartSeries series,
        long startTicks,
        long endTicks,
        Rect plot,
        in ValueAxis axis,
        IPen pen,
        IImmutableBrush? fill,
        bool stepped)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(series);
        if (series.Count == 0 || endTicks <= startTicks || plot.Width <= 0)
        {
            return 0;
        }

        double span = endTicks - startTicks;
        int first = Math.Max(0, FirstIndexAtOrAfter(series, startTicks) - 1);
        int strokes = 0;
        bool hasPrevious = false;
        double previousX = 0;
        double previousY = 0;
        int column = int.MinValue;
        double columnFirst = 0;
        double columnLast = 0;
        double columnMin = 0;
        double columnMax = 0;
        for (int index = first; index < series.Count; index++)
        {
            long ticks = series.TicksAt(index);
            if (ticks > endTicks)
            {
                break;
            }

            double y = axis.Y(series.ValueAt(index));
            if (double.IsNaN(y))
            {
                if (column != int.MinValue)
                {
                    strokes += Flush(context, pen, fill, stepped, plot, axis, ref hasPrevious, ref previousX, ref previousY, column,
                        columnFirst, columnLast, columnMin, columnMax);
                    column = int.MinValue;
                }

                hasPrevious = false;
                continue;
            }

            double x = plot.Left + ((ticks - startTicks) / span * plot.Width);
            int pixel = (int)Math.Floor(Math.Clamp(x, plot.Left - 1, plot.Right));
            if (pixel != column)
            {
                if (column != int.MinValue)
                {
                    strokes += Flush(context, pen, fill, stepped, plot, axis, ref hasPrevious, ref previousX, ref previousY, column,
                        columnFirst, columnLast, columnMin, columnMax);
                }

                column = pixel;
                columnFirst = columnLast = columnMin = columnMax = y;
            }
            else
            {
                columnLast = y;
                columnMin = Math.Min(columnMin, y);
                columnMax = Math.Max(columnMax, y);
            }
        }

        if (column != int.MinValue)
        {
            strokes += Flush(context, pen, fill, stepped, plot, axis, ref hasPrevious, ref previousX, ref previousY, column,
                columnFirst, columnLast, columnMin, columnMax);
        }

        return strokes;
    }

    private static int Flush(
        DrawingContext context,
        IPen pen,
        IImmutableBrush? fill,
        bool stepped,
        Rect plot,
        in ValueAxis axis,
        ref bool hasPrevious,
        ref double previousX,
        ref double previousY,
        int column,
        double first,
        double last,
        double min,
        double max)
    {
        double x = column + 0.5;
        int strokes = 0;
        if (fill is not null)
        {
            FillBelow(context, fill, plot, axis, hasPrevious, previousX, previousY, x, first, stepped);
        }

        if (hasPrevious)
        {
            if (stepped)
            {
                context.DrawLine(pen, new Point(previousX, previousY), new Point(x, previousY));
                context.DrawLine(pen, new Point(x, previousY), new Point(x, first));
                strokes += 2;
            }
            else
            {
                context.DrawLine(pen, new Point(previousX, previousY), new Point(x, first));
                strokes++;
            }
        }

        if (max - min > 0.5)
        {
            context.DrawLine(pen, new Point(x, min), new Point(x, max));
            strokes++;
        }
        else if (!hasPrevious)
        {
            context.DrawLine(pen, new Point(x - 0.5, first), new Point(x + 0.5, first));
            strokes++;
        }

        hasPrevious = true;
        previousX = x;
        previousY = last;
        return strokes;
    }

    private static void FillBelow(
        DrawingContext context, IImmutableBrush fill, Rect plot, in ValueAxis axis, bool hasPrevious, double previousX, double previousY,
        double x, double y, bool stepped)
    {
        double bottom = axis.Bottom;
        if (!hasPrevious || x - previousX <= 1)
        {
            context.FillRectangle(fill, new Rect(x - 0.5, y, 1, Math.Max(0, bottom - y)));
            return;
        }

        // One column per pixel between the two vertices, topped by the interpolated (or held) value.
        double from = Math.Max(plot.Left, Math.Floor(previousX - 0.5) + 1);
        for (double column = from; column <= x - 0.5; column++)
        {
            double t = (column + 0.5 - previousX) / (x - previousX);
            double top = stepped ? previousY : previousY + ((y - previousY) * t);
            context.FillRectangle(fill, new Rect(column, top, 1, Math.Max(0, bottom - top)));
        }
    }
}

/// <summary>Theme brushes, pens and typefaces of the chart controls, built once per theme variant.</summary>
internal sealed class ChartPalette
{
    private readonly Dictionary<BadgeKind, (IImmutableBrush Stroke, IImmutableBrush Subtle)> _states = [];
    private readonly Dictionary<BadgeKind, ImmutablePen> _thresholds = [];
    private readonly Dictionary<BadgeKind, ImmutablePen> _primaryLines = [];

    private ChartPalette(Control owner, ThemeVariant theme)
    {
        Theme = theme;
        Accent = Brush(owner, theme, "Brush.Accent");
        AccentSubtle = Brush(owner, theme, "Brush.Accent.Subtle");
        TextSecondary = Brush(owner, theme, "Brush.Text.Secondary");
        TextTertiary = Brush(owner, theme, "Brush.Text.Tertiary");
        Grid = Brush(owner, theme, "Brush.Chart.Grid");
        Sunken = Brush(owner, theme, "Brush.Surface.Sunken");
        GridLine = new ImmutablePen(Grid, 1);
        SecondaryLine = new ImmutablePen(TextTertiary, 1.5, null, PenLineCap.Round, PenLineJoin.Round);
        SparkLine = new ImmutablePen(TextSecondary, 1.4, null, PenLineCap.Round, PenLineJoin.Round);
        SparkAccent = new ImmutablePen(Accent, 1.6, null, PenLineCap.Round, PenLineJoin.Round);
        ImmutableDashStyle dash = new([3, 3], 0);
        _states[BadgeKind.Neutral] = (TextTertiary, Sunken);
        _states[BadgeKind.Accent] = (Accent, AccentSubtle);
        foreach ((BadgeKind kind, string name) in new[]
        {
            (BadgeKind.Flush, "Flush"), (BadgeKind.Compaction, "Compaction"), (BadgeKind.Slowdown, "Slowdown"),
            (BadgeKind.Stopped, "Stopped"), (BadgeKind.Tombstone, "Tombstone"), (BadgeKind.Corruption, "Corruption"), (BadgeKind.Valid, "Valid"),
        })
        {
            _states[kind] = (Brush(owner, theme, "Brush.State." + name), Brush(owner, theme, "Brush.State." + name + ".Subtle"));
        }

        foreach ((BadgeKind kind, (IImmutableBrush stroke, _)) in _states)
        {
            _thresholds[kind] = kind == BadgeKind.Neutral ? GridLine : new ImmutablePen(stroke, 1, dash);
            _primaryLines[kind] = new ImmutablePen(stroke, 2, null, PenLineCap.Round, PenLineJoin.Round);
        }

        _primaryLines[BadgeKind.Neutral] = new ImmutablePen(Accent, 2, null, PenLineCap.Round, PenLineJoin.Round);
        Mono = owner.TryFindResource("Font.Family.Mono", theme, out object? family) && family is FontFamily mono ? mono : FontFamily.Default;
    }

    public ThemeVariant Theme { get; }

    public IImmutableBrush Accent { get; }

    public IImmutableBrush AccentSubtle { get; }

    public IImmutableBrush TextSecondary { get; }

    public IImmutableBrush TextTertiary { get; }

    public IImmutableBrush Grid { get; }

    public IImmutableBrush Sunken { get; }

    public ImmutablePen GridLine { get; }

    public ImmutablePen SecondaryLine { get; }

    public ImmutablePen SparkLine { get; }

    public ImmutablePen SparkAccent { get; }

    public FontFamily Mono { get; }

    /// <summary>Builds the palette of <paramref name="theme"/>.</summary>
    public static ChartPalette Create(Control owner, ThemeVariant theme) => new(owner, theme);

    /// <summary>Returns the stroke brush of a state colour.</summary>
    public IImmutableBrush Stroke(BadgeKind state) => _states[state].Stroke;

    /// <summary>Returns the subtle brush of a state colour.</summary>
    public IImmutableBrush Subtle(BadgeKind state) => _states[state].Subtle;

    /// <summary>Returns the dashed threshold pen of a state (a plain grid line for neutral).</summary>
    public ImmutablePen Threshold(BadgeKind state) => _thresholds[state];

    /// <summary>Returns the 2 px pen of a primary line; neutral means the accent colour.</summary>
    public ImmutablePen Primary(BadgeKind? state) => _primaryLines[state ?? BadgeKind.Neutral];

    private static IImmutableBrush Brush(Control owner, ThemeVariant theme, string key) =>
        owner.TryFindResource(key, theme, out object? value) && value is IBrush brush
            ? brush.ToImmutable()
            : throw new InvalidOperationException($"The theme resource '{key}' is missing.");
}
