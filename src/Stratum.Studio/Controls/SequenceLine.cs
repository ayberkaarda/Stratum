using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;

namespace Stratum.Studio.Controls;

/// <summary>A labelled position on a <see cref="SequenceLine"/>.</summary>
/// <param name="Label">The name drawn next to the mark, for example a snapshot label.</param>
/// <param name="Sequence">The sequence number the mark stands at.</param>
/// <param name="IsCurrent">Whether the mark is the visible sequence; drawn in the accent colour.</param>
internal sealed record SequenceLineMark(string Label, ulong Sequence, bool IsCurrent);

/// <summary>Where a mark and its label are drawn, as computed by <see cref="SequenceLine.LayoutLabels"/>.</summary>
/// <param name="Position">Horizontal position of the mark line.</param>
/// <param name="Lane">Label row, 0 or 1; -1 when the label has no room and only the mark is drawn.</param>
/// <param name="Bounds">Label rectangle (name and sequence); empty when <paramref name="Lane"/> is -1.</param>
/// <param name="Name">The label text, joined for coincident marks.</param>
/// <param name="Sequence">The sequence shown after the name.</param>
/// <param name="IsCurrent">Whether the mark is the visible sequence.</param>
internal sealed record SequenceLineLabel(double Position, int Lane, Rect Bounds, string Name, ulong Sequence, bool IsCurrent);

/// <summary>
/// Draws a sequence axis from <see cref="Start"/> to <see cref="End"/>, a band for the history kept
/// for snapshots (from the oldest snapshot mark to the current mark), one vertical mark per entry of
/// <see cref="Marks"/> with its label and sequence, a caption under the band, and a tick scale.
/// Marks at the same position share one label; labels go right of their mark when they fit, else
/// left, use a second row when the first is taken, are shortened with an ellipsis when long, and
/// are left out only when no room remains. The full list is always available as the tool tip and
/// the accessible help text.
/// </summary>
internal sealed class SequenceLine : Control
{
    /// <summary>Defines the <see cref="Start"/> property.</summary>
    public static readonly StyledProperty<ulong> StartProperty = AvaloniaProperty.Register<SequenceLine, ulong>(nameof(Start));

    /// <summary>Defines the <see cref="End"/> property.</summary>
    public static readonly StyledProperty<ulong> EndProperty = AvaloniaProperty.Register<SequenceLine, ulong>(nameof(End));

    /// <summary>Defines the <see cref="Marks"/> property.</summary>
    public static readonly StyledProperty<IReadOnlyList<SequenceLineMark>?> MarksProperty =
        AvaloniaProperty.Register<SequenceLine, IReadOnlyList<SequenceLineMark>?>(nameof(Marks));

    /// <summary>Defines the <see cref="Caption"/> property.</summary>
    public static readonly StyledProperty<string?> CaptionProperty = AvaloniaProperty.Register<SequenceLine, string?>(nameof(Caption));

    /// <summary>Defines the <see cref="MarkBrush"/> property.</summary>
    public static readonly StyledProperty<IBrush?> MarkBrushProperty = AvaloniaProperty.Register<SequenceLine, IBrush?>(nameof(MarkBrush));

    /// <summary>Defines the <see cref="CurrentBrush"/> property.</summary>
    public static readonly StyledProperty<IBrush?> CurrentBrushProperty = AvaloniaProperty.Register<SequenceLine, IBrush?>(nameof(CurrentBrush));

    /// <summary>Defines the <see cref="BandBrush"/> property.</summary>
    public static readonly StyledProperty<IBrush?> BandBrushProperty = AvaloniaProperty.Register<SequenceLine, IBrush?>(nameof(BandBrush));

    /// <summary>Defines the <see cref="AxisBrush"/> property.</summary>
    public static readonly StyledProperty<IBrush?> AxisBrushProperty = AvaloniaProperty.Register<SequenceLine, IBrush?>(nameof(AxisBrush));

    /// <summary>Defines the <see cref="ValueBrush"/> property.</summary>
    public static readonly StyledProperty<IBrush?> ValueBrushProperty = AvaloniaProperty.Register<SequenceLine, IBrush?>(nameof(ValueBrush));

    /// <summary>Defines the <see cref="TickBrush"/> property.</summary>
    public static readonly StyledProperty<IBrush?> TickBrushProperty = AvaloniaProperty.Register<SequenceLine, IBrush?>(nameof(TickBrush));

    /// <summary>Defines the <see cref="LabelFontFamily"/> property.</summary>
    public static readonly StyledProperty<FontFamily> LabelFontFamilyProperty =
        AvaloniaProperty.Register<SequenceLine, FontFamily>(nameof(LabelFontFamily), FontFamily.Default);

    /// <summary>Defines the <see cref="NumberFontFamily"/> property.</summary>
    public static readonly StyledProperty<FontFamily> NumberFontFamilyProperty =
        AvaloniaProperty.Register<SequenceLine, FontFamily>(nameof(NumberFontFamily), FontFamily.Default);

    /// <summary>Defines the <see cref="LabelFontSize"/> property.</summary>
    public static readonly StyledProperty<double> LabelFontSizeProperty =
        AvaloniaProperty.Register<SequenceLine, double>(nameof(LabelFontSize), 13);

    /// <summary>Defines the <see cref="NumberFontSize"/> property.</summary>
    public static readonly StyledProperty<double> NumberFontSizeProperty =
        AvaloniaProperty.Register<SequenceLine, double>(nameof(NumberFontSize), 12);

    /// <summary>Defines the <see cref="TickFontSize"/> property.</summary>
    public static readonly StyledProperty<double> TickFontSizeProperty =
        AvaloniaProperty.Register<SequenceLine, double>(nameof(TickFontSize), 11.5);

    private const double LaneHeight = 18;
    private const double BandTop = 40;
    private const double BandHeight = 44;
    private const double AxisTop = 108;
    private const double ControlHeight = 132;
    private const double LabelGap = 12;
    private const double MinimumLabelWidth = 48;
    private const int MaxTicks = 16;

    static SequenceLine()
    {
        AffectsRender<SequenceLine>(
            StartProperty, EndProperty, MarksProperty, CaptionProperty, MarkBrushProperty, CurrentBrushProperty, BandBrushProperty,
            AxisBrushProperty, ValueBrushProperty, TickBrushProperty, LabelFontFamilyProperty, NumberFontFamilyProperty,
            LabelFontSizeProperty, NumberFontSizeProperty, TickFontSizeProperty);
    }

    /// <summary>Gets or sets the first sequence of the axis.</summary>
    public ulong Start { get => GetValue(StartProperty); set => SetValue(StartProperty, value); }

    /// <summary>Gets or sets the last sequence of the axis.</summary>
    public ulong End { get => GetValue(EndProperty); set => SetValue(EndProperty, value); }

    /// <summary>Gets or sets the marks.</summary>
    public IReadOnlyList<SequenceLineMark>? Marks { get => GetValue(MarksProperty); set => SetValue(MarksProperty, value); }

    /// <summary>Gets or sets the text drawn under the retained-history band, from its left edge.</summary>
    public string? Caption { get => GetValue(CaptionProperty); set => SetValue(CaptionProperty, value); }

    /// <summary>Gets or sets the brush of snapshot marks and labels.</summary>
    public IBrush? MarkBrush { get => GetValue(MarkBrushProperty); set => SetValue(MarkBrushProperty, value); }

    /// <summary>Gets or sets the brush of the current mark.</summary>
    public IBrush? CurrentBrush { get => GetValue(CurrentBrushProperty); set => SetValue(CurrentBrushProperty, value); }

    /// <summary>Gets or sets the brush of the retained-history band.</summary>
    public IBrush? BandBrush { get => GetValue(BandBrushProperty); set => SetValue(BandBrushProperty, value); }

    /// <summary>Gets or sets the brush of the axis line and ticks.</summary>
    public IBrush? AxisBrush { get => GetValue(AxisBrushProperty); set => SetValue(AxisBrushProperty, value); }

    /// <summary>Gets or sets the brush of sequence numbers and the caption.</summary>
    public IBrush? ValueBrush { get => GetValue(ValueBrushProperty); set => SetValue(ValueBrushProperty, value); }

    /// <summary>Gets or sets the brush of tick labels.</summary>
    public IBrush? TickBrush { get => GetValue(TickBrushProperty); set => SetValue(TickBrushProperty, value); }

    /// <summary>Gets or sets the family of mark labels and the caption.</summary>
    public FontFamily LabelFontFamily { get => GetValue(LabelFontFamilyProperty); set => SetValue(LabelFontFamilyProperty, value); }

    /// <summary>Gets or sets the family of numbers.</summary>
    public FontFamily NumberFontFamily { get => GetValue(NumberFontFamilyProperty); set => SetValue(NumberFontFamilyProperty, value); }

    /// <summary>Gets or sets the size of mark labels.</summary>
    public double LabelFontSize { get => GetValue(LabelFontSizeProperty); set => SetValue(LabelFontSizeProperty, value); }

    /// <summary>Gets or sets the size of sequence numbers and the caption.</summary>
    public double NumberFontSize { get => GetValue(NumberFontSizeProperty); set => SetValue(NumberFontSizeProperty, value); }

    /// <summary>Gets or sets the size of tick labels.</summary>
    public double TickFontSize { get => GetValue(TickFontSizeProperty); set => SetValue(TickFontSizeProperty, value); }

    /// <summary>
    /// Returns the tick values between <paramref name="start"/> and <paramref name="end"/> on a 1-2-5
    /// step, at most <see cref="MaxTicks"/>, computed in integers so huge sequences never stall.
    /// </summary>
    internal static IReadOnlyList<ulong> Ticks(ulong start, ulong end)
    {
        List<ulong> ticks = [];
        if (end <= start)
        {
            return ticks;
        }

        ulong span = end - start;
        ulong step = NiceStep(span / 6.0);
        ulong remainder = start % step;
        ulong offset = remainder == 0 ? 0 : step - remainder;
        while (offset <= span && ticks.Count < MaxTicks)
        {
            ticks.Add(start + offset);
            if (span - offset < step)
            {
                break;
            }

            offset += step;
        }

        return ticks;
    }

    /// <summary>Places mark labels for a control <paramref name="width"/> wide; used by rendering and tests.</summary>
    internal IReadOnlyList<SequenceLineLabel> LayoutLabels(double width)
    {
        List<SequenceLineLabel> placed = [];
        ulong start = Start;
        ulong end = End;
        if (width <= 0 || end <= start || Marks is not { Count: > 0 } marks)
        {
            return placed;
        }

        // Marks drawn at the same pixel share one label, ordered by sequence; the current mark last.
        List<(double Position, List<SequenceLineMark> Members)> groups = [];
        foreach (SequenceLineMark mark in marks.OrderBy(static m => m.IsCurrent).ThenBy(static m => m.Sequence))
        {
            double position = Math.Round(Position(mark.Sequence, start, end, width));
            (double Position, List<SequenceLineMark> Members)? existing = null;
            foreach ((double Position, List<SequenceLineMark> Members) group in groups)
            {
                if (Math.Abs(group.Position - position) < 2 && group.Members[0].IsCurrent == mark.IsCurrent)
                {
                    existing = group;
                    break;
                }
            }

            if (existing is { } found)
            {
                found.Members.Add(mark);
            }
            else
            {
                groups.Add((position, [mark]));
            }
        }

        List<(double Left, double Right)>[] lanes = [[], []];
        double maxLabel = Math.Max(MinimumLabelWidth, width * 0.45);
        foreach ((double position, List<SequenceLineMark> members) in groups)
        {
            string name = string.Join(", ", members.Select(static m => m.Label));
            ulong sequence = members[^1].Sequence;
            bool current = members[0].IsCurrent;
            double valueWidth = MeasureNumber(sequence);
            double nameWidth = Math.Min(MeasureLabel(name), Math.Max(0, maxLabel - valueWidth - 6));
            double total = nameWidth + 6 + valueWidth;

            int lane = -1;
            double left = 0;
            for (int candidate = 0; candidate < lanes.Length && lane < 0; candidate++)
            {
                foreach (double tryLeft in new[] { position + 6, position - 6 - total })
                {
                    double clamped = Math.Clamp(tryLeft, 0, Math.Max(0, width - total));
                    double right = clamped + total;
                    if (!lanes[candidate].Exists(r => clamped < r.Right + LabelGap && right + LabelGap > r.Left))
                    {
                        lane = candidate;
                        left = clamped;
                        break;
                    }
                }
            }

            if (lane < 0)
            {
                placed.Add(new SequenceLineLabel(position, -1, default, name, sequence, current));
                continue;
            }

            lanes[lane].Add((left, left + total));
            placed.Add(new SequenceLineLabel(position, lane, new Rect(left, lane * LaneHeight, total, LaneHeight), name, sequence, current));
        }

        return placed;
    }

    /// <inheritdoc />
    protected override Size MeasureOverride(Size availableSize) =>
        new(double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width, ControlHeight);

    /// <inheritdoc />
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == MarksProperty)
        {
            string? summary = Marks is { Count: > 0 } marks
                ? string.Join(Environment.NewLine, marks.OrderBy(static m => m.Sequence).Select(static m =>
                    m.Label + " · " + m.Sequence.ToString("N0", CultureInfo.InvariantCulture)))
                : null;
            ToolTip.SetTip(this, summary);
            AutomationProperties.SetHelpText(this, summary);
        }
    }

    /// <inheritdoc />
    public override void Render(DrawingContext context)
    {
        double width = Bounds.Width;
        ulong start = Start;
        ulong end = End;
        if (width <= 0 || end <= start)
        {
            return;
        }

        IReadOnlyList<SequenceLineMark> marks = Marks ?? [];
        ulong? oldest = null;
        ulong? current = null;
        foreach (SequenceLineMark mark in marks)
        {
            if (mark.IsCurrent)
            {
                current = mark.Sequence;
            }
            else if (oldest is null || mark.Sequence < oldest)
            {
                oldest = mark.Sequence;
            }
        }

        double captionLeft = 0;
        if (oldest is { } from && BandBrush is { } band)
        {
            double left = Position(from, start, end, width);
            double right = Position(current ?? end, start, end, width);
            context.FillRectangle(band, new Rect(left, BandTop, Math.Max(0, right - left), BandHeight));
            captionLeft = left + 8;
        }

        if (!string.IsNullOrEmpty(Caption) && ValueBrush is { } captionBrush)
        {
            TextLayout caption = Layout(Caption, new Typeface(LabelFontFamily), NumberFontSize, captionBrush, width);
            double x = Math.Max(0, Math.Min(captionLeft, width - caption.Width));
            caption.Draw(context, new Point(x, BandTop + BandHeight + 4));
        }

        if (AxisBrush is { } axisBrush)
        {
            Pen axis = new(axisBrush, 1);
            double middle = Math.Round(BandTop + (BandHeight / 2)) + 0.5;
            context.DrawLine(axis, new Point(0, middle), new Point(width, middle));
            DrawTicks(context, axis, start, end, width);
        }

        DrawMarks(context);
    }

    private static double Position(ulong sequence, ulong start, ulong end, double width)
    {
        if (sequence <= start)
        {
            return 0;
        }

        if (sequence >= end)
        {
            return width;
        }

        return (sequence - start) / (double)(end - start) * width;
    }

    private void DrawTicks(DrawingContext context, Pen axis, ulong start, ulong end, double width)
    {
        IReadOnlyList<ulong> ticks = Ticks(start, end);
        ulong step = ticks.Count > 1 ? ticks[1] - ticks[0] : NiceStep((end - start) / 6.0);
        Typeface typeface = new(NumberFontFamily);
        foreach (ulong value in ticks)
        {
            double position = Math.Round(Position(value, start, end, width)) + 0.5;
            context.DrawLine(axis, new Point(position, AxisTop), new Point(position, AxisTop + 20));
            if (TickBrush is { } brush)
            {
                TextLayout text = Layout(FormatTick(value, step), typeface, TickFontSize, brush, double.PositiveInfinity);
                if (position + 4 + text.Width <= width)
                {
                    text.Draw(context, new Point(position + 4, AxisTop + 4));
                }
            }
        }
    }

    private void DrawMarks(DrawingContext context)
    {
        Typeface label = new(LabelFontFamily, FontStyle.Normal, FontWeight.SemiBold);
        Typeface number = new(NumberFontFamily);
        foreach (SequenceLineLabel placed in LayoutLabels(Bounds.Width))
        {
            IBrush? brush = placed.IsCurrent ? CurrentBrush : MarkBrush;
            if (brush is null)
            {
                continue;
            }

            // A mark without a label starts at the band, so it never crosses a neighbour's label.
            double top = placed.Lane < 0 ? BandTop - 6 : placed.Bounds.Top;
            context.FillRectangle(brush, new Rect(placed.Position - 1, top + 2, 2, BandTop + BandHeight - top - 2));
            if (placed.Lane < 0)
            {
                continue;
            }

            TextLayout value = Layout(placed.Sequence.ToString("N0", CultureInfo.InvariantCulture), number, NumberFontSize, ValueBrush ?? brush, double.PositiveInfinity);
            double nameWidth = Math.Max(0, placed.Bounds.Width - 6 - value.Width);
            TextLayout name = Layout(placed.Name, label, LabelFontSize, brush, nameWidth);
            name.Draw(context, new Point(placed.Bounds.Left, placed.Bounds.Top));
            value.Draw(context, new Point(placed.Bounds.Left + nameWidth + 6, placed.Bounds.Top + ((name.Height - value.Height) / 2)));
        }
    }

    private double MeasureLabel(string text) =>
        Layout(text, new Typeface(LabelFontFamily, FontStyle.Normal, FontWeight.SemiBold), LabelFontSize, null, double.PositiveInfinity).Width;

    private double MeasureNumber(ulong value) =>
        Layout(value.ToString("N0", CultureInfo.InvariantCulture), new Typeface(NumberFontFamily), NumberFontSize, null, double.PositiveInfinity).Width;

    private static TextLayout Layout(string text, Typeface typeface, double size, IBrush? brush, double maxWidth) =>
        new(text, typeface, size, brush, TextAlignment.Left, TextWrapping.NoWrap, TextTrimming.CharacterEllipsis, null,
            FlowDirection.LeftToRight, maxWidth);

    private static ulong NiceStep(double raw)
    {
        if (raw <= 1)
        {
            return 1;
        }

        double magnitude = Math.Pow(10, Math.Floor(Math.Log10(raw)));
        double normalized = raw / magnitude;
        double nice = normalized < 1.5 ? 1 : normalized < 3.5 ? 2 : normalized < 7.5 ? 5 : 10;
        double step = nice * magnitude;
        return step >= ulong.MaxValue ? ulong.MaxValue : Math.Max(1UL, (ulong)step);
    }

    private static string FormatTick(ulong value, ulong step)
    {
        StringBuilder text = new();
        if (step >= 100_000)
        {
            int decimals = Math.Max(0, 6 - (int)Math.Floor(Math.Log10(step)));
            text.Append((value / 1_000_000d).ToString("F" + decimals.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture)).Append('M');
        }
        else if (step >= 100)
        {
            int decimals = Math.Max(0, 3 - (int)Math.Floor(Math.Log10(step)));
            text.Append((value / 1_000d).ToString("F" + decimals.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture)).Append('k');
        }
        else
        {
            text.Append(value.ToString("N0", CultureInfo.InvariantCulture));
        }

        return text.ToString();
    }
}
