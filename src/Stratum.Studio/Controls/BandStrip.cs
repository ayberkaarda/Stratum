using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Stratum.Studio.Services.Metrics;

namespace Stratum.Studio.Controls;

/// <summary>
/// A thin track showing time spans (write stalls) in their solid state colour over the same window as
/// the charts around it. With an <see cref="Alignment"/> the track uses the charts' shared plot margins,
/// so a stall sits under the samples it affected; <see cref="Caption"/> is drawn in the left margin and
/// <see cref="Detail"/> in the right one.
/// </summary>
internal sealed class BandStrip : Control
{
    /// <summary>Defines the <see cref="Bands"/> property.</summary>
    public static readonly StyledProperty<IReadOnlyList<ChartBand>?> BandsProperty =
        AvaloniaProperty.Register<BandStrip, IReadOnlyList<ChartBand>?>(nameof(Bands));

    /// <summary>Defines the <see cref="Window"/> property.</summary>
    public static readonly StyledProperty<TimeSpan> WindowProperty =
        AvaloniaProperty.Register<BandStrip, TimeSpan>(nameof(Window), TimeSpan.FromMinutes(15));

    /// <summary>Defines the <see cref="Now"/> property.</summary>
    public static readonly StyledProperty<DateTimeOffset?> NowProperty = AvaloniaProperty.Register<BandStrip, DateTimeOffset?>(nameof(Now));

    /// <summary>Defines the <see cref="Alignment"/> property.</summary>
    public static readonly StyledProperty<ChartAlignment?> AlignmentProperty =
        AvaloniaProperty.Register<BandStrip, ChartAlignment?>(nameof(Alignment));

    /// <summary>Defines the <see cref="Caption"/> property.</summary>
    public static readonly StyledProperty<string?> CaptionProperty = AvaloniaProperty.Register<BandStrip, string?>(nameof(Caption));

    /// <summary>Defines the <see cref="Detail"/> property.</summary>
    public static readonly StyledProperty<string?> DetailProperty = AvaloniaProperty.Register<BandStrip, string?>(nameof(Detail));

    private const double TrackHeight = 14;
    private const double TextGap = 8;

    private TokenCache? _tokens;

    static BandStrip()
    {
        AffectsRender<BandStrip>(BandsProperty, WindowProperty, NowProperty, CaptionProperty, DetailProperty);
        AffectsArrange<BandStrip>(CaptionProperty, DetailProperty, AlignmentProperty);
    }

    /// <summary>Creates the strip.</summary>
    public BandStrip()
    {
        ActualThemeVariantChanged += (_, _) =>
        {
            InvalidateArrange();
            InvalidateVisual();
        };
    }

    /// <summary>Gets or sets the spans.</summary>
    public IReadOnlyList<ChartBand>? Bands { get => GetValue(BandsProperty); set => SetValue(BandsProperty, value); }

    /// <summary>Gets or sets the visible span ending at <see cref="Now"/>.</summary>
    public TimeSpan Window { get => GetValue(WindowProperty); set => SetValue(WindowProperty, value); }

    /// <summary>Gets or sets the right edge; without it only the track is drawn.</summary>
    public DateTimeOffset? Now { get => GetValue(NowProperty); set => SetValue(NowProperty, value); }

    /// <summary>Gets or sets the margins shared with the charts above and below.</summary>
    public ChartAlignment? Alignment { get => GetValue(AlignmentProperty); set => SetValue(AlignmentProperty, value); }

    /// <summary>Gets or sets the name drawn right-aligned in the left margin, for example <c>stall</c>.</summary>
    public string? Caption { get => GetValue(CaptionProperty); set => SetValue(CaptionProperty, value); }

    /// <summary>Gets or sets the text drawn in the right margin, for example <c>53.6 s total</c>.</summary>
    public string? Detail { get => GetValue(DetailProperty); set => SetValue(DetailProperty, value); }

    /// <summary>Gets the track rectangle of the last layout.</summary>
    internal Rect TrackBounds { get; private set; }

    /// <inheritdoc />
    protected override Size MeasureOverride(Size availableSize) =>
        new(double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width, TrackHeight);

    /// <inheritdoc />
    protected override Size ArrangeOverride(Size finalSize)
    {
        Size arranged = base.ArrangeOverride(finalSize);
        TokenCache tokens = _tokens = TokenCache.For(this, _tokens);
        double left = Caption is { Length: > 0 } caption ? tokens.Text(caption, "Brush.Text.Tertiary", 12, mono: false).Width + TextGap : 0;
        double right = Detail is { Length: > 0 } detail ? tokens.Text(detail, "Brush.Text.Tertiary", 11.5, mono: true).Width + TextGap : 0;
        Alignment?.Publish(this, left, right);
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
    }

    /// <inheritdoc />
    public override void Render(DrawingContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        TokenCache tokens = _tokens = TokenCache.For(this, _tokens);
        double left = Alignment?.Left ?? 0;
        double right = Alignment?.Right ?? 0;
        Rect track = new(left, 0, Math.Max(0, Bounds.Width - left - right), Math.Min(TrackHeight, Bounds.Height));
        TrackBounds = track;
        if (Caption is { Length: > 0 } caption)
        {
            TextLayout text = tokens.Text(caption, "Brush.Text.Tertiary", 12, mono: false);
            text.Draw(context, new Point(left - TextGap - text.Width, (track.Height - text.Height) / 2));
        }

        if (Detail is { Length: > 0 } detail)
        {
            TextLayout text = tokens.Text(detail, "Brush.Text.Tertiary", 11.5, mono: true);
            text.Draw(context, new Point(track.Right + TextGap, (track.Height - text.Height) / 2));
        }

        context.FillRectangle(tokens.Brush("Brush.Surface.Raised"), track, 2);
        if (Bands is not { } bands || Now is not { } now || Window <= TimeSpan.Zero || track.Width <= 0)
        {
            return;
        }

        long end = now.UtcTicks;
        long start = end - Window.Ticks;
        for (int index = 0; index < bands.Count; index++)
        {
            ChartBand band = bands[index];
            long from = Math.Max(start, band.Start.UtcTicks);
            long to = Math.Min(end, band.End?.UtcTicks ?? end);
            if (to <= from)
            {
                continue;
            }

            double x0 = Math.Round(track.Left + ((from - start) / (double)Window.Ticks * track.Width));
            double x1 = Math.Round(track.Left + ((to - start) / (double)Window.Ticks * track.Width));
            context.FillRectangle(tokens.Brush(TokenCache.StrokeKey(band.State)), new Rect(x0, 0, Math.Max(2, x1 - x0), track.Height), 1);
        }
    }
}
