using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;

namespace Stratum.Studio.Controls;

/// <summary>One bar of a <see cref="JobTimeline"/> row.</summary>
/// <param name="Start">Start as a fraction of the window, 0 to 1.</param>
/// <param name="End">End as a fraction of the window; a running job ends at 1.</param>
/// <param name="Label">Text drawn after the bar, for example <c>slowdown 11.6 s · L0 reached 8</c>.</param>
/// <param name="State">Colour role of the bar.</param>
internal sealed record TimelineBar(double Start, double End, string? Label, BadgeKind State);

/// <summary>
/// Three rows of background activity over a recent window: flushes, compactions and write stalls,
/// each bar in its state colour (at least 3 px wide so a short job stays visible), stall bars labelled,
/// and time labels spread under the rows.
/// </summary>
internal sealed class JobTimeline : Control
{
    /// <summary>Defines the <see cref="Flushes"/> property.</summary>
    public static readonly StyledProperty<IReadOnlyList<TimelineBar>?> FlushesProperty =
        AvaloniaProperty.Register<JobTimeline, IReadOnlyList<TimelineBar>?>(nameof(Flushes));

    /// <summary>Defines the <see cref="Compactions"/> property.</summary>
    public static readonly StyledProperty<IReadOnlyList<TimelineBar>?> CompactionsProperty =
        AvaloniaProperty.Register<JobTimeline, IReadOnlyList<TimelineBar>?>(nameof(Compactions));

    /// <summary>Defines the <see cref="Stalls"/> property.</summary>
    public static readonly StyledProperty<IReadOnlyList<TimelineBar>?> StallsProperty =
        AvaloniaProperty.Register<JobTimeline, IReadOnlyList<TimelineBar>?>(nameof(Stalls));

    /// <summary>Defines the <see cref="AxisLabels"/> property.</summary>
    public static readonly StyledProperty<IReadOnlyList<string>?> AxisLabelsProperty =
        AvaloniaProperty.Register<JobTimeline, IReadOnlyList<string>?>(nameof(AxisLabels));

    private const double LabelColumn = 96;
    private const double RowHeight = 14;
    private const double RowGap = 6;
    private const double AxisHeight = 16;
    private const double MinBarWidth = 3;
    private static readonly string[] RowNames = ["Flush", "Compaction", "Write stall"];

    private readonly List<Rect> _barRects = [];
    private readonly List<Rect> _labelRects = [];
    private readonly List<Rect> _placedStallLabels = [];
    private TokenCache? _tokens;

    static JobTimeline()
    {
        AffectsRender<JobTimeline>(FlushesProperty, CompactionsProperty, StallsProperty, AxisLabelsProperty);
    }

    /// <summary>Creates the timeline.</summary>
    public JobTimeline()
    {
        ClipToBounds = true;
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    /// <summary>Gets or sets the flush bars.</summary>
    public IReadOnlyList<TimelineBar>? Flushes { get => GetValue(FlushesProperty); set => SetValue(FlushesProperty, value); }

    /// <summary>Gets or sets the compaction bars.</summary>
    public IReadOnlyList<TimelineBar>? Compactions { get => GetValue(CompactionsProperty); set => SetValue(CompactionsProperty, value); }

    /// <summary>Gets or sets the write-stall bars.</summary>
    public IReadOnlyList<TimelineBar>? Stalls { get => GetValue(StallsProperty); set => SetValue(StallsProperty, value); }

    /// <summary>Gets or sets the time labels, oldest first; the first is left-aligned and the last right-aligned.</summary>
    public IReadOnlyList<string>? AxisLabels { get => GetValue(AxisLabelsProperty); set => SetValue(AxisLabelsProperty, value); }

    /// <summary>Gets the number of bars the last frame drew.</summary>
    internal int LastBarCount { get; private set; }

    /// <summary>Gets the rectangles of the stall labels the last frame drew.</summary>
    internal IReadOnlyList<Rect> PlacedStallLabels => _placedStallLabels;

    /// <inheritdoc />
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == StallsProperty)
        {
            // Every stall label stays readable even when the strip has no room for it.
            string? labels = Stalls is { Count: > 0 } stalls
                ? string.Join(Environment.NewLine, stalls.Where(static bar => bar.Label is not null).Select(static bar => bar.Label))
                : null;
            ToolTip.SetTip(this, string.IsNullOrEmpty(labels) ? null : labels);
            AutomationProperties.SetHelpText(this, string.IsNullOrEmpty(labels) ? null : labels);
        }
    }

    /// <inheritdoc />
    protected override Size MeasureOverride(Size availableSize) =>
        new(double.IsInfinity(availableSize.Width) ? 400 : availableSize.Width, (3 * RowHeight) + (3 * RowGap) + AxisHeight);

    /// <inheritdoc />
    public override void Render(DrawingContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        LastBarCount = 0;
        _placedStallLabels.Clear();
        TokenCache tokens = _tokens = TokenCache.For(this, _tokens);
        double left = LabelColumn;
        double width = Bounds.Width - LabelColumn;
        if (width <= 0)
        {
            return;
        }

        for (int row = 0; row < 3; row++)
        {
            double top = row * (RowHeight + RowGap);
            TextLayout name = tokens.Text(RowNames[row], "Brush.Text.Tertiary", 12, mono: false);
            name.Draw(context, new Point(0, top + ((RowHeight - name.Height) / 2)));
            Rect track = new(left, top, width, RowHeight);
            context.FillRectangle(tokens.Brush("Brush.Surface.Raised"), track, 2);
            IReadOnlyList<TimelineBar>? bars = row == 0 ? Flushes : row == 1 ? Compactions : Stalls;
            if (bars is null)
            {
                continue;
            }

            _barRects.Clear();
            using (context.PushClip(track))
            {
                for (int index = 0; index < bars.Count; index++)
                {
                    TimelineBar bar = bars[index];
                    double x0 = Math.Round(left + (Math.Clamp(bar.Start, 0, 1) * width));
                    double x1 = Math.Round(left + (Math.Clamp(bar.End, 0, 1) * width));
                    double barWidth = Math.Max(MinBarWidth, x1 - x0);
                    x0 = Math.Min(x0, left + width - barWidth);
                    Rect rect = new(x0, top, barWidth, RowHeight);
                    _barRects.Add(rect);
                    context.FillRectangle(tokens.Brush(TokenCache.StrokeKey(bar.State)), rect, 1);
                    LastBarCount++;
                }

                // Labels claim space after every bar is placed: right of their bar, else left, else they are
                // left out (the tool tip lists them all), so no label covers another label or a bar.
                _labelRects.Clear();
                for (int index = 0; index < bars.Count; index++)
                {
                    if (bars[index].Label is not { } text)
                    {
                        continue;
                    }

                    TextLayout label = tokens.Text(text, TokenCache.StrokeKey(bars[index].State), 11, mono: true);
                    Rect bar = _barRects[index];
                    Rect right = new(bar.Right + 6, top, label.Width, RowHeight);
                    Rect leftSide = new(bar.Left - 6 - label.Width, top, label.Width, RowHeight);
                    Rect? place = Fits(right, index, track) ? right : Fits(leftSide, index, track) ? leftSide : null;
                    if (place is not { } spot)
                    {
                        continue;
                    }

                    _labelRects.Add(spot);
                    if (row == 2)
                    {
                        _placedStallLabels.Add(spot);
                    }

                    label.Draw(context, new Point(spot.Left, top + ((RowHeight - label.Height) / 2)));
                }
            }
        }

        DrawAxis(context, tokens, left, width, 3 * (RowHeight + RowGap));
    }

    private bool Fits(Rect candidate, int owner, Rect track)
    {
        if (candidate.Left < track.Left || candidate.Right > track.Right)
        {
            return false;
        }

        for (int index = 0; index < _barRects.Count; index++)
        {
            if (index != owner && _barRects[index].Intersects(candidate))
            {
                return false;
            }
        }

        foreach (Rect placed in _labelRects)
        {
            if (placed.Inflate(new Thickness(4, 0)).Intersects(candidate))
            {
                return false;
            }
        }

        return true;
    }

    private void DrawAxis(DrawingContext context, TokenCache tokens, double left, double width, double top)
    {
        if (AxisLabels is not { Count: > 0 } labels)
        {
            return;
        }

        for (int index = 0; index < labels.Count; index++)
        {
            TextLayout label = tokens.Text(labels[index], "Brush.Text.Tertiary", 11.5, mono: true);
            double x = labels.Count == 1
                ? left + width - label.Width
                : left + ((width - label.Width) * index / (labels.Count - 1));
            label.Draw(context, new Point(Math.Round(x), top));
        }
    }
}
