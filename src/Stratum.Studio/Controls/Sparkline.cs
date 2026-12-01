using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Stratum.Studio.Services.Metrics;

namespace Stratum.Studio.Controls;

/// <summary>
/// A small trend line without axes: one series over <see cref="Window"/>, scaled to its own visible
/// range, drawn in the secondary text colour. Used next to amplification values and live run tiles.
/// </summary>
internal sealed class Sparkline : Control
{
    /// <summary>Defines the <see cref="Series"/> property.</summary>
    public static readonly StyledProperty<IChartSeries?> SeriesProperty = AvaloniaProperty.Register<Sparkline, IChartSeries?>(nameof(Series));

    /// <summary>Defines the <see cref="Window"/> property.</summary>
    public static readonly StyledProperty<TimeSpan> WindowProperty =
        AvaloniaProperty.Register<Sparkline, TimeSpan>(nameof(Window), TimeSpan.FromMinutes(15));

    /// <summary>Defines the <see cref="Revision"/> property.</summary>
    public static readonly StyledProperty<long> RevisionProperty = AvaloniaProperty.Register<Sparkline, long>(nameof(Revision));

    /// <summary>Defines the <see cref="IsPrimary"/> property.</summary>
    public static readonly StyledProperty<bool> IsPrimaryProperty = AvaloniaProperty.Register<Sparkline, bool>(nameof(IsPrimary));

    private ChartPalette? _palette;

    static Sparkline()
    {
        AffectsRender<Sparkline>(SeriesProperty, WindowProperty, RevisionProperty, IsPrimaryProperty);
    }

    /// <summary>Creates the sparkline.</summary>
    public Sparkline()
    {
        ClipToBounds = true;
        ActualThemeVariantChanged += (_, _) =>
        {
            _palette = null;
            InvalidateVisual();
        };
    }

    /// <summary>Gets or sets the samples.</summary>
    public IChartSeries? Series { get => GetValue(SeriesProperty); set => SetValue(SeriesProperty, value); }

    /// <summary>Gets or sets the longest span shown, ending at the newest sample.</summary>
    public TimeSpan Window { get => GetValue(WindowProperty); set => SetValue(WindowProperty, value); }

    /// <summary>Gets or sets a number that changes when the series received samples.</summary>
    public long Revision { get => GetValue(RevisionProperty); set => SetValue(RevisionProperty, value); }

    /// <summary>Gets or sets whether the line is the subject of its panel: accent colour instead of the secondary text colour.</summary>
    public bool IsPrimary { get => GetValue(IsPrimaryProperty); set => SetValue(IsPrimaryProperty, value); }

    /// <summary>Gets the number of strokes of the last frame.</summary>
    internal int LastStrokeCount { get; private set; }

    /// <inheritdoc />
    public override void Render(DrawingContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        LastStrokeCount = 0;
        if (Series is not { Count: > 0 } series || Bounds.Width < 4 || Bounds.Height < 4)
        {
            return;
        }

        _palette ??= ChartPalette.Create(this, ActualThemeVariant);
        // Without a time axis the line spans its own samples when they cover less than the window.
        long end = series.TicksAt(series.Count - 1);
        long start = Math.Max(end - Window.Ticks, series.TicksAt(0));
        double low = double.PositiveInfinity;
        double high = double.NegativeInfinity;
        for (int index = Math.Max(0, ChartDrawing.FirstIndexAtOrAfter(series, start)); index < series.Count; index++)
        {
            double value = series.ValueAt(index);
            if (!double.IsNaN(value))
            {
                low = Math.Min(low, value);
                high = Math.Max(high, value);
            }
        }

        if (double.IsInfinity(low))
        {
            return;
        }

        double pad = high > low ? (high - low) * 0.1 : Math.Max(Math.Abs(high) * 0.1, 1);
        Rect plot = new(1, 2, Bounds.Width - 2, Bounds.Height - 4);
        ValueAxis axis = new(ChartScale.Linear, low - pad, high + pad, plot.Top, plot.Bottom);
        LastStrokeCount = ChartDrawing.DrawSeries(context, series, start, end, plot, axis, IsPrimary ? _palette.SparkAccent : _palette.SparkLine, null, stepped: false);
    }
}
