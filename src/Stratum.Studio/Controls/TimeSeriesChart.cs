using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Media.TextFormatting;
using Stratum.Studio.Services.Metrics;

namespace Stratum.Studio.Controls;

/// <summary>
/// Custom-drawn time-series chart following the Studio chart rules: the primary series in the accent
/// (or its state) colour at 2 px and the others in the tertiary text colour, thresholds dashed in their
/// state colour and named on the value axis, bands shaded behind the lines in their subtle colour,
/// every series labelled with its latest value at the end of the line (labels pushed apart when they
/// would overlap), and an optional base-10 logarithmic value axis. Points are read straight from the
/// series buffers and decimated per pixel column. Axis and label layouts are cached and disposed when
/// replaced, so a redraw without new data allocates only what Avalonia's text drawing allocates.
/// Charts sharing a <see cref="ChartAlignment"/> use common plot margins so their time axes line up.
/// </summary>
internal sealed class TimeSeriesChart : Control
{
    /// <summary>Defines the <see cref="Spec"/> property.</summary>
    public static readonly StyledProperty<ChartSpec?> SpecProperty = AvaloniaProperty.Register<TimeSeriesChart, ChartSpec?>(nameof(Spec));

    /// <summary>Defines the <see cref="Window"/> property.</summary>
    public static readonly StyledProperty<TimeSpan> WindowProperty =
        AvaloniaProperty.Register<TimeSeriesChart, TimeSpan>(nameof(Window), TimeSpan.FromMinutes(15));

    /// <summary>Defines the <see cref="Now"/> property.</summary>
    public static readonly StyledProperty<DateTimeOffset?> NowProperty = AvaloniaProperty.Register<TimeSeriesChart, DateTimeOffset?>(nameof(Now));

    /// <summary>Defines the <see cref="Bands"/> property.</summary>
    public static readonly StyledProperty<IReadOnlyList<ChartBand>?> BandsProperty =
        AvaloniaProperty.Register<TimeSeriesChart, IReadOnlyList<ChartBand>?>(nameof(Bands));

    /// <summary>Defines the <see cref="Revision"/> property.</summary>
    public static readonly StyledProperty<long> RevisionProperty = AvaloniaProperty.Register<TimeSeriesChart, long>(nameof(Revision));

    /// <summary>Defines the <see cref="ValueAxisWidth"/> property.</summary>
    public static readonly StyledProperty<double> ValueAxisWidthProperty =
        AvaloniaProperty.Register<TimeSeriesChart, double>(nameof(ValueAxisWidth), 52);

    /// <summary>Defines the <see cref="LabelAreaWidth"/> property.</summary>
    public static readonly StyledProperty<double> LabelAreaWidthProperty =
        AvaloniaProperty.Register<TimeSeriesChart, double>(nameof(LabelAreaWidth), 84);

    /// <summary>Defines the <see cref="ShowTimeAxis"/> property.</summary>
    public static readonly StyledProperty<bool> ShowTimeAxisProperty =
        AvaloniaProperty.Register<TimeSeriesChart, bool>(nameof(ShowTimeAxis), true);

    /// <summary>Defines the <see cref="Alignment"/> property.</summary>
    public static readonly StyledProperty<ChartAlignment?> AlignmentProperty =
        AvaloniaProperty.Register<TimeSeriesChart, ChartAlignment?>(nameof(Alignment));

    /// <summary>Most value ticks an axis ever gets, whatever the range.</summary>
    internal const int MaxTicks = 32;

    private const double ValueLimit = 1e300;
    private const double MinLogValue = 1e-300;
    private const double TopPad = 8;
    private const double TimeAxisHeight = 22;
    private const double LabelHeight = 14;
    private const double AxisFontSize = 11.5;
    private const int MaxTimeLayouts = 64;
    private static readonly int[] MinuteSteps = [1, 2, 3, 5, 10, 15, 20, 30, 60, 120];

    private readonly Dictionary<long, ChartText> _timeLabels = [];
    private ChartPalette? _palette;
    private ChartText? _nowLabel;
    private ChartSpec? _cachedSpec;
    private TickCache _ticks;
    private EndLabel[] _endLabels = [];
    private int[] _order = [];
    private ChartText[] _thresholdLabels = [];
    private long _startTicks;
    private long _endTicks;
    private double _minimum;
    private double _maximum;
    private double _axisWidth;
    private double _labelWidth;
    private double _plotHeight;

    static TimeSeriesChart()
    {
        AffectsRender<TimeSeriesChart>(SpecProperty, WindowProperty, NowProperty, BandsProperty, RevisionProperty, ValueAxisWidthProperty,
            LabelAreaWidthProperty, ShowTimeAxisProperty);
        AffectsArrange<TimeSeriesChart>(SpecProperty, WindowProperty, NowProperty, RevisionProperty, ValueAxisWidthProperty,
            LabelAreaWidthProperty, ShowTimeAxisProperty, AlignmentProperty);
    }

    /// <summary>Creates the chart.</summary>
    public TimeSeriesChart()
    {
        ClipToBounds = true;
        ActualThemeVariantChanged += (_, _) =>
        {
            Reset();
            InvalidateArrange();
            InvalidateVisual();
        };
    }

    /// <summary>Gets or sets the series, scale, format and thresholds.</summary>
    public ChartSpec? Spec { get => GetValue(SpecProperty); set => SetValue(SpecProperty, value); }

    /// <summary>Gets or sets the visible time span ending at <see cref="Now"/>.</summary>
    public TimeSpan Window { get => GetValue(WindowProperty); set => SetValue(WindowProperty, value); }

    /// <summary>Gets or sets the right edge of the time axis; null uses the newest sample of any series.</summary>
    public DateTimeOffset? Now { get => GetValue(NowProperty); set => SetValue(NowProperty, value); }

    /// <summary>Gets or sets the shaded spans (for example write stalls), drawn when the spec shows bands.</summary>
    public IReadOnlyList<ChartBand>? Bands { get => GetValue(BandsProperty); set => SetValue(BandsProperty, value); }

    /// <summary>Gets or sets a number that changes when the series received samples; a change redraws the chart.</summary>
    public long Revision { get => GetValue(RevisionProperty); set => SetValue(RevisionProperty, value); }

    /// <summary>Gets or sets the minimum width left of the plot for value labels.</summary>
    public double ValueAxisWidth { get => GetValue(ValueAxisWidthProperty); set => SetValue(ValueAxisWidthProperty, value); }

    /// <summary>Gets or sets the minimum width right of the plot for end-of-line labels.</summary>
    public double LabelAreaWidth { get => GetValue(LabelAreaWidthProperty); set => SetValue(LabelAreaWidthProperty, value); }

    /// <summary>Gets or sets whether time labels are drawn under the plot.</summary>
    public bool ShowTimeAxis { get => GetValue(ShowTimeAxisProperty); set => SetValue(ShowTimeAxisProperty, value); }

    /// <summary>Gets or sets the margins shared with charts stacked over the same window.</summary>
    public ChartAlignment? Alignment { get => GetValue(AlignmentProperty); set => SetValue(AlignmentProperty, value); }

    /// <summary>Gets the plot rectangle of the last frame.</summary>
    internal Rect PlotBounds { get; private set; }

    /// <summary>Gets the value axis of the last frame.</summary>
    internal ValueAxis Axis { get; private set; }

    /// <summary>Gets the number of line strokes the last frame drew (bounded by the plot width per series).</summary>
    internal int LastStrokeCount { get; private set; }

    /// <summary>Gets the number of text layouts the chart currently owns; replaced layouts are disposed.</summary>
    internal int LiveLayoutCount { get; private set; }

    /// <summary>Gets the tick values of the last frame.</summary>
    internal IReadOnlyList<double> TickValues => _ticks.Values ?? [];

    /// <summary>Returns the top of the end label of line <paramref name="index"/> in the last frame, or NaN when it had none.</summary>
    internal double EndLabelTop(int index) => index < _endLabels.Length && _endLabels[index].Visible ? _endLabels[index].Top : double.NaN;

    /// <summary>Returns the text of the end label of line <paramref name="index"/>, or null.</summary>
    internal string? EndLabelText(int index) => index < _endLabels.Length && _endLabels[index].Visible ? _endLabels[index].Text : null;

    /// <summary>
    /// Computes the value range for <paramref name="spec"/> over the visible window; used by rendering and tests.
    /// The range is always finite and increasing, and positive on logarithmic axes: fixed bounds that break
    /// this are replaced by derived ones.
    /// </summary>
    internal static (double Minimum, double Maximum) Range(ChartSpec spec, long startTicks, long endTicks, int divisions = 4)
    {
        ArgumentNullException.ThrowIfNull(spec);
        bool logarithmic = spec.Scale == ChartScale.Logarithmic;
        double low = double.PositiveInfinity;
        double high = double.NegativeInfinity;
        IReadOnlyList<ChartLine> lines = spec.Lines;
        for (int line = 0; line < lines.Count; line++)
        {
            IChartSeries series = lines[line].Series;
            for (int index = Math.Max(0, ChartDrawing.FirstIndexAtOrAfter(series, startTicks) - 1); index < series.Count; index++)
            {
                if (series.TicksAt(index) > endTicks)
                {
                    break;
                }

                double value = series.ValueAt(index);
                if (!double.IsFinite(value) || (logarithmic && value <= 0))
                {
                    continue;
                }

                low = Math.Min(low, value);
                high = Math.Max(high, value);
            }
        }

        IReadOnlyList<ChartThreshold> thresholds = spec.Thresholds;
        for (int index = 0; index < thresholds.Count; index++)
        {
            double value = thresholds[index].Value;
            if (double.IsFinite(value) && (!logarithmic || value > 0))
            {
                high = Math.Max(high, value);
            }
        }

        if (logarithmic)
        {
            double minimum = spec.Minimum is { } fixedMinimum && double.IsFinite(fixedMinimum) && fixedMinimum > 0
                ? fixedMinimum
                : double.IsInfinity(low) ? 1e-4 : Math.Pow(10, Math.Floor(Math.Log10(low)));
            double maximum = spec.Maximum is { } fixedMaximum && double.IsFinite(fixedMaximum) && fixedMaximum > minimum
                ? fixedMaximum
                : double.IsInfinity(high) ? minimum * 1000 : Math.Pow(10, Math.Ceiling(Math.Log10(high)));
            return Normalize(minimum, maximum, logarithmic: true);
        }

        double floor = spec.Minimum is { } linearMinimum && double.IsFinite(linearMinimum)
            ? linearMinimum
            : Math.Min(0, double.IsInfinity(low) ? 0 : low);
        double ceiling = spec.Maximum is { } linearMaximum && double.IsFinite(linearMaximum) && linearMaximum > floor
            ? linearMaximum
            : double.IsInfinity(high) || high <= floor ? floor + 1 : NiceCeiling(high, floor, divisions, spec.Format);
        return Normalize(floor, ceiling, logarithmic: false);
    }

    /// <summary>
    /// Returns a range that is finite, strictly increasing and representable for any input (NaN,
    /// infinities, equal or reversed bounds, values near the double limits), and positive on logarithmic axes.
    /// </summary>
    internal static (double Minimum, double Maximum) Normalize(double minimum, double maximum, bool logarithmic)
    {
        if (logarithmic)
        {
            minimum = double.IsFinite(minimum) && minimum > 0 ? Math.Clamp(minimum, MinLogValue, ValueLimit / 10) : 1e-4;
            maximum = double.IsNaN(maximum) ? minimum : Math.Min(maximum, ValueLimit);
            return maximum > minimum ? (minimum, maximum) : (minimum, minimum * 10);
        }

        minimum = double.IsNaN(minimum) ? 0 : Math.Clamp(minimum, -ValueLimit, ValueLimit / 2);
        maximum = double.IsNaN(maximum) ? minimum : Math.Clamp(maximum, -ValueLimit, ValueLimit);

        // A gap relative to the magnitude stays representable where "+ 1" would round away (1e20 + 1 == 1e20).
        return maximum > minimum ? (minimum, maximum) : (minimum, minimum + Math.Max(1, Math.Abs(minimum) * 1e-6));
    }

    /// <summary>
    /// Returns the value ticks for an axis: thresholds and the minimum when there are thresholds, else
    /// 1-2-2.5-5 steps or decades; never more than <see cref="MaxTicks"/>, and none for an invalid range.
    /// </summary>
    internal static double[] Ticks(ChartSpec spec, double minimum, double maximum, int divisions = 4)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (!double.IsFinite(minimum) || !double.IsFinite(maximum) || maximum <= minimum
            || (spec.Scale == ChartScale.Logarithmic && minimum <= 0))
        {
            return [];
        }

        IReadOnlyList<ChartThreshold> thresholds = spec.Thresholds;
        if (thresholds.Count > 0)
        {
            List<double> marks = [minimum];
            for (int index = 0; index < thresholds.Count && marks.Count < MaxTicks; index++)
            {
                double value = thresholds[index].Value;
                if (value > minimum && value <= maximum)
                {
                    marks.Add(value);
                }
            }

            return [.. marks];
        }

        List<double> ticks = [];
        if (spec.Scale == ChartScale.Logarithmic)
        {
            for (double value = minimum; value <= maximum * 1.0001 && ticks.Count < MaxTicks; value *= 10)
            {
                ticks.Add(value);
            }

            return [.. ticks];
        }

        double step = NiceStep((maximum - minimum) / Math.Max(1, divisions), spec.Format);
        for (double value = Math.Ceiling(minimum / step) * step; value <= maximum + (step * 1e-6) && ticks.Count < MaxTicks; value += step)
        {
            ticks.Add(Math.Round(value / step) * step);
        }

        return [.. ticks];
    }

    /// <summary>Returns how many value-axis divisions fit a plot of <paramref name="height"/> pixels: one per 36 px, 1 to 4.</summary>
    internal static int Divisions(double height) => Math.Clamp((int)(height / 36), 1, 4);

    /// <inheritdoc />
    protected override Size ArrangeOverride(Size finalSize)
    {
        Size arranged = base.ArrangeOverride(finalSize);
        if (Prepare(finalSize))
        {
            Alignment?.Publish(this, _axisWidth, _labelWidth);
        }

        return arranged;
    }

    /// <inheritdoc />
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == AlignmentProperty)
        {
            change.GetOldValue<ChartAlignment?>()?.Remove(this);
        }
    }

    /// <inheritdoc />
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Alignment?.Remove(this);
        Reset();
    }

    /// <inheritdoc />
    public override void Render(DrawingContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        LastStrokeCount = 0;
        if (Spec is not { } spec || !Prepare(Bounds.Size))
        {
            return;
        }

        ChartPalette palette = _palette!;
        double axisWidth = Math.Max(_axisWidth, Alignment?.Left ?? 0);
        double labelWidth = Math.Max(_labelWidth, Alignment?.Right ?? 0);
        Rect plot = new(axisWidth, TopPad, Math.Max(8, Bounds.Width - axisWidth - labelWidth), _plotHeight);
        PlotBounds = plot;
        ValueAxis axis = new(spec.Scale, _minimum, _maximum, plot.Top, plot.Bottom);
        Axis = axis;

        if (spec.ShowBands && Bands is { } bands)
        {
            DrawBands(context, palette, bands, plot, _startTicks, _endTicks);
        }

        DrawValueAxis(context, palette, spec, plot, axis);
        DrawLines(context, palette, spec, plot, axis, _startTicks, _endTicks, primary: false);
        DrawLines(context, palette, spec, plot, axis, _startTicks, _endTicks, primary: true);
        DrawEndLabels(context, spec, plot, axis);
        if (ShowTimeAxis)
        {
            DrawTimeAxis(context, palette, plot, _endTicks, Now ?? Newest(spec));
        }
    }

    private static double NiceCeiling(double high, double floor, int divisions, ValueFormat format)
    {
        double step = NiceStep((high - floor) / Math.Max(1, divisions), format);
        return floor + (Math.Ceiling((high - floor) / step) * step);
    }

    private static double NiceStep(double raw, ValueFormat format)
    {
        if (raw <= 0 || !double.IsFinite(raw))
        {
            return 1;
        }

        if (format == ValueFormat.Bytes && raw >= 1)
        {
            // Byte axes step in powers of two so ticks read "256 MiB", "1 GiB".
            return Math.Pow(2, Math.Ceiling(Math.Log2(raw)));
        }

        double magnitude = Math.Pow(10, Math.Floor(Math.Log10(raw)));
        double normalized = raw / magnitude;
        double nice = normalized <= 1 ? 1 : normalized <= 2 ? 2 : normalized <= 2.5 ? 2.5 : normalized <= 5 ? 5 : 10;
        return nice * magnitude;
    }

    private static DateTimeOffset? Newest(ChartSpec spec)
    {
        long newest = long.MinValue;
        IReadOnlyList<ChartLine> lines = spec.Lines;
        for (int index = 0; index < lines.Count; index++)
        {
            IChartSeries series = lines[index].Series;
            if (series.Count > 0)
            {
                newest = Math.Max(newest, series.TicksAt(series.Count - 1));
            }
        }

        return newest == long.MinValue ? null : new DateTimeOffset(newest, TimeSpan.Zero);
    }

    private static double Latest(IChartSeries series, long startTicks, long endTicks)
    {
        for (int index = series.Count - 1; index >= 0; index--)
        {
            long ticks = series.TicksAt(index);
            if (ticks > endTicks)
            {
                continue;
            }

            if (ticks < startTicks)
            {
                break;
            }

            double value = series.ValueAt(index);
            if (!double.IsNaN(value))
            {
                return value;
            }
        }

        return double.NaN;
    }

    private static void DrawBands(DrawingContext context, ChartPalette palette, IReadOnlyList<ChartBand> bands, Rect plot, long startTicks, long endTicks)
    {
        double span = endTicks - startTicks;
        for (int index = 0; index < bands.Count; index++)
        {
            ChartBand band = bands[index];
            long from = Math.Max(startTicks, band.Start.UtcTicks);
            long to = Math.Min(endTicks, band.End?.UtcTicks ?? endTicks);
            if (to <= from)
            {
                continue;
            }

            double left = Math.Round(plot.Left + ((from - startTicks) / span * plot.Width));
            double right = Math.Round(plot.Left + ((to - startTicks) / span * plot.Width));
            context.FillRectangle(palette.Subtle(band.State), new Rect(left, plot.Top, Math.Max(1, right - left), plot.Height));
        }
    }

    /// <summary>
    /// Brings the range, ticks, end labels and required margins up to date for <paramref name="size"/>;
    /// false when there is nothing to draw. Layouts are only rebuilt when their inputs changed.
    /// </summary>
    private bool Prepare(Size size)
    {
        if (Spec is not { } spec || size.Width <= ValueAxisWidth + LabelAreaWidth + 8 || size.Height <= TopPad + 8)
        {
            return false;
        }

        if (_palette is null || _palette.Theme != ActualThemeVariant)
        {
            Reset();
            _palette = ChartPalette.Create(this, ActualThemeVariant);
        }

        ChartPalette palette = _palette;
        EnsureSpec(spec);
        _endTicks = (Now ?? Newest(spec) ?? DateTimeOffset.UnixEpoch).UtcTicks;
        _startTicks = _endTicks - Window.Ticks;
        _plotHeight = size.Height - TopPad - (ShowTimeAxis ? TimeAxisHeight : 8);
        int divisions = Divisions(_plotHeight);
        (_minimum, _maximum) = Range(spec, _startTicks, _endTicks, divisions);
        EnsureTicks(spec, palette, _minimum, _maximum, divisions);
        PrepareEndLabels(palette, spec, _startTicks, _endTicks);

        // The side areas are minimums: they grow so no axis or end label is cut.
        _axisWidth = Math.Max(ValueAxisWidth, AxisLabelWidth() + 8);
        _labelWidth = Math.Max(LabelAreaWidth, EndLabelWidth() + 10);
        return true;
    }

    private ChartText Text(string text, IImmutableBrush brush, FontWeight weight = FontWeight.Normal)
    {
        LiveLayoutCount++;
        return new ChartText(new TextLayout(text, new Typeface(_palette!.Mono, FontStyle.Normal, weight), AxisFontSize, brush, TextAlignment.Left,
            TextWrapping.NoWrap, null, null, FlowDirection.LeftToRight, double.PositiveInfinity), this);
    }

    private static void Drop(ChartText? text) => text?.Dispose();

    private void DropTicks()
    {
        if (_ticks.Labels is { } labels)
        {
            foreach (ChartText? label in labels)
            {
                Drop(label);
            }
        }

        _ticks = default;
    }

    private void DropSpecLayouts()
    {
        foreach (ChartText label in _thresholdLabels)
        {
            Drop(label);
        }

        for (int index = 0; index < _endLabels.Length; index++)
        {
            Drop(_endLabels[index].Layout);
            _endLabels[index] = default;
        }

        _thresholdLabels = [];
    }

    private void Reset()
    {
        foreach (ChartText layout in _timeLabels.Values)
        {
            Drop(layout);
        }

        _timeLabels.Clear();
        Drop(_nowLabel);
        _nowLabel = null;
        DropTicks();
        DropSpecLayouts();
        _endLabels = [];
        _cachedSpec = null;
        _palette = null;
    }

    private void EnsureSpec(ChartSpec spec)
    {
        if (ReferenceEquals(spec, _cachedSpec))
        {
            return;
        }

        DropTicks();
        DropSpecLayouts();
        _cachedSpec = spec;
        _endLabels = new EndLabel[spec.Lines.Count];
        _order = new int[spec.Lines.Count];
        _thresholdLabels = new ChartText[spec.Thresholds.Count];
        for (int index = 0; index < spec.Thresholds.Count; index++)
        {
            ChartThreshold threshold = spec.Thresholds[index];
            _thresholdLabels[index] = Text(threshold.Label, threshold.State == BadgeKind.Neutral ? _palette!.TextTertiary : _palette!.Stroke(threshold.State));
        }
    }

    private void EnsureTicks(ChartSpec spec, ChartPalette palette, double minimum, double maximum, int divisions)
    {
        if (_ticks.Values is not null && _ticks.Minimum == minimum && _ticks.Maximum == maximum && _ticks.Divisions == divisions)
        {
            return;
        }

        DropTicks();
        double[] values = Ticks(spec, minimum, maximum, divisions);
        var labels = new ChartText?[values.Length];
        IReadOnlyList<ChartThreshold> thresholds = spec.Thresholds;
        for (int index = 0; index < values.Length; index++)
        {
            bool isThreshold = false;
            for (int threshold = 0; threshold < thresholds.Count; threshold++)
            {
                isThreshold |= thresholds[threshold].Value == values[index];
            }

            string text = values[index] == 0 ? "0" : ChartValueText.Format(values[index], spec.Format);
            labels[index] = isThreshold ? null : Text(text, palette.TextTertiary);
        }

        _ticks = new TickCache(minimum, maximum, divisions, values, labels);
    }

    private void DrawValueAxis(DrawingContext context, ChartPalette palette, ChartSpec spec, Rect plot, in ValueAxis axis)
    {
        double[] values = _ticks.Values!;
        for (int index = 0; index < values.Length; index++)
        {
            double y = Math.Round(axis.Y(values[index])) + 0.5;
            if (double.IsNaN(y))
            {
                continue;
            }

            if (_ticks.Labels![index] is { } label)
            {
                context.DrawLine(palette.GridLine, new Point(plot.Left, y), new Point(plot.Right, y));
                label.Draw(context, new Point(plot.Left - 8 - label.Width, y - 8));
            }
        }

        for (int index = 0; index < spec.Thresholds.Count; index++)
        {
            ChartThreshold threshold = spec.Thresholds[index];
            double y = Math.Round(axis.Y(threshold.Value)) + 0.5;
            if (double.IsNaN(y))
            {
                continue;
            }

            context.DrawLine(palette.Threshold(threshold.State), new Point(plot.Left, y), new Point(plot.Right, y));
            ChartText label = _thresholdLabels[index];
            label.Draw(context, new Point(plot.Left - 8 - label.Width, y - 8));
        }
    }

    private void DrawLines(
        DrawingContext context, ChartPalette palette, ChartSpec spec, Rect plot, in ValueAxis axis, long startTicks, long endTicks, bool primary)
    {
        using (context.PushClip(plot.Inflate(new Thickness(0, 2))))
        {
            IReadOnlyList<ChartLine> lines = spec.Lines;
            for (int index = 0; index < lines.Count; index++)
            {
                ChartLine line = lines[index];
                if ((line.Emphasis == ChartEmphasis.Primary) != primary)
                {
                    continue;
                }

                IPen pen = primary ? palette.Primary(line.State) : palette.SecondaryLine;
                IImmutableBrush? fill = line.FillBelow ? (line.State is { } state ? palette.Subtle(state) : palette.AccentSubtle) : null;
                LastStrokeCount += ChartDrawing.DrawSeries(context, line.Series, startTicks, endTicks, plot, axis, pen, fill, line.Stepped);
            }
        }
    }

    private void PrepareEndLabels(ChartPalette palette, ChartSpec spec, long startTicks, long endTicks)
    {
        for (int index = 0; index < spec.Lines.Count; index++)
        {
            ChartLine line = spec.Lines[index];
            ref EndLabel label = ref _endLabels[index];
            double value = Latest(line.Series, startTicks, endTicks);
            label.Value = value;
            label.Visible = !double.IsNaN(value) && (spec.Scale == ChartScale.Linear || value > 0);
            if (!label.Visible)
            {
                continue;
            }

            // The text depends on the sample shown, which moves with Now as well as with new samples.
            if (label.Layout is null || label.Shown != value || !ReferenceEquals(label.Series, line.Series))
            {
                Drop(label.Layout);
                label.Text = line.Label + " " + ChartValueText.Format(value, spec.Format);
                bool primary = line.Emphasis == ChartEmphasis.Primary;
                IImmutableBrush brush = primary ? (line.State is { } state ? palette.Stroke(state) : palette.Accent) : palette.TextSecondary;
                label.Layout = Text(label.Text, brush, primary ? FontWeight.Medium : FontWeight.Normal);
                label.Shown = value;
                label.Series = line.Series;
            }
        }
    }

    private double AxisLabelWidth()
    {
        double width = 0;
        foreach (ChartText? label in _ticks.Labels!)
        {
            width = Math.Max(width, label?.Width ?? 0);
        }

        foreach (ChartText label in _thresholdLabels)
        {
            width = Math.Max(width, label.Width);
        }

        return width;
    }

    private double EndLabelWidth()
    {
        double width = 0;
        foreach (EndLabel label in _endLabels)
        {
            width = Math.Max(width, label.Visible ? label.Layout!.Width : 0);
        }

        return width;
    }

    private void DrawEndLabels(DrawingContext context, ChartSpec spec, Rect plot, in ValueAxis axis)
    {
        int count = 0;
        for (int index = 0; index < spec.Lines.Count; index++)
        {
            ref EndLabel label = ref _endLabels[index];
            if (!label.Visible)
            {
                continue;
            }

            label.Anchor = axis.Y(label.Value);
            _order[count++] = index;
        }

        // Insertion sort by anchor, then push labels apart top-down and back up from the bottom edge.
        for (int i = 1; i < count; i++)
        {
            int current = _order[i];
            int j = i - 1;
            while (j >= 0 && _endLabels[_order[j]].Anchor > _endLabels[current].Anchor)
            {
                _order[j + 1] = _order[j];
                j--;
            }

            _order[j + 1] = current;
        }

        double previous = double.NegativeInfinity;
        for (int i = 0; i < count; i++)
        {
            ref EndLabel label = ref _endLabels[_order[i]];
            label.Top = Math.Max(label.Anchor - (LabelHeight / 2), previous + LabelHeight);
            previous = label.Top;
        }

        double limit = Bounds.Height - LabelHeight;
        for (int i = count - 1; i >= 0; i--)
        {
            ref EndLabel label = ref _endLabels[_order[i]];
            label.Top = Math.Min(label.Top, limit);
            limit = label.Top - LabelHeight;
        }

        for (int i = 0; i < count; i++)
        {
            EndLabel label = _endLabels[_order[i]];
            label.Layout!.Draw(context, new Point(plot.Right + 8, Math.Round(label.Top + ((LabelHeight - label.Layout.Height) / 2))));
        }
    }

    private void DrawTimeAxis(DrawingContext context, ChartPalette palette, Rect plot, long endTicks, DateTimeOffset? now)
    {
        double y = plot.Bottom + 6;
        _nowLabel ??= Text("now", palette.TextTertiary);
        _nowLabel.Draw(context, new Point(plot.Right - _nowLabel.Width, y));
        if (now is not { } end || Window <= TimeSpan.Zero)
        {
            return;
        }

        int stepMinutes = MinuteSteps[^1];
        foreach (int candidate in MinuteSteps)
        {
            if (Window.TotalMinutes / candidate <= 5)
            {
                stepMinutes = candidate;
                break;
            }
        }

        // Ticks fall on whole multiples of the step in the clock of Now (its offset), oldest first.
        TimeSpan offset = end.Offset;
        long step = TimeSpan.FromMinutes(stepMinutes).Ticks;
        long localEnd = endTicks + offset.Ticks;
        long localStart = localEnd - Window.Ticks;
        long first = ((localStart + step - 1) / step) * step;
        double right = plot.Right - _nowLabel.Width - 12;
        if (_timeLabels.Count > MaxTimeLayouts)
        {
            foreach (ChartText layout in _timeLabels.Values)
            {
                Drop(layout);
            }

            _timeLabels.Clear();
        }

        for (long tick = first; tick <= localEnd; tick += step)
        {
            double x = Math.Round(plot.Left + ((tick - localStart) / (double)Window.Ticks * plot.Width));
            if (!_timeLabels.TryGetValue(tick, out ChartText? label))
            {
                label = Text(new DateTime(tick, DateTimeKind.Unspecified).ToString("HH:mm", CultureInfo.InvariantCulture), palette.TextTertiary);
                _timeLabels[tick] = label;
            }

            if (x + label.Width > right)
            {
                break;
            }

            label.Draw(context, new Point(x, y));
        }
    }

    /// <summary>Cached value ticks and their labels (null where a threshold names the value).</summary>
    private readonly record struct TickCache(double Minimum, double Maximum, int Divisions, double[]? Values, ChartText?[]? Labels);

    /// <summary>Placement state of one end-of-line label.</summary>
    private struct EndLabel
    {
        public ChartText? Layout;
        public IChartSeries? Series;
        public string? Text;
        public double Shown;
        public double Value;
        public double Anchor;
        public double Top;
        public bool Visible;
    }

    /// <summary>
    /// A text layout owned by the chart. Disposing it disposes the layout and is the only way the chart's
    /// live count goes down, so a missing disposal shows up as a growing <see cref="LiveLayoutCount"/>.
    /// </summary>
    private sealed class ChartText(TextLayout layout, TimeSeriesChart owner) : IDisposable
    {
        private bool _disposed;

        public double Width => layout.Width;

        public double Height => layout.Height;

        public void Draw(DrawingContext context, Point origin) => layout.Draw(context, origin);

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            layout.Dispose();
            owner.LiveLayoutCount--;
        }
    }
}
