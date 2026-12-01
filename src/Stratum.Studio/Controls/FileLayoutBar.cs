using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;

namespace Stratum.Studio.Controls;

/// <summary>Region roles of an SSTable drawn by <see cref="FileLayoutBar"/>.</summary>
internal enum LayoutRole
{
    /// <summary>Data blocks: the file body, labelled inside the bar.</summary>
    Data,

    /// <summary>Whole-key or prefix filter blocks.</summary>
    Filter,

    /// <summary>The properties block.</summary>
    Properties,

    /// <summary>The metaindex block.</summary>
    Metaindex,

    /// <summary>The index block.</summary>
    Index,

    /// <summary>The fixed-size footer.</summary>
    Footer,
}

/// <summary>One region of an SSTable.</summary>
/// <param name="Offset">First byte.</param>
/// <param name="Length">Byte length.</param>
/// <param name="Role">Region role; selects the colour.</param>
/// <param name="Label">Text inside the data region, or the legend entry of the others.</param>
/// <param name="IsSelected">Whether the region holds the selected block; marked with an accent line.</param>
internal sealed record LayoutBlock(long Offset, long Length, LayoutRole Role, string Label, bool IsSelected);

/// <summary>
/// The byte layout of an SSTable as one 30 px bar in write order: regions get widths proportional to
/// their size (small regions keep a minimum width so the footer is visible), the data region carries its
/// label, a selected region gets an accent marker, and a legend of the other regions wraps underneath.
/// </summary>
internal sealed class FileLayoutBar : Control
{
    /// <summary>Defines the <see cref="Blocks"/> property.</summary>
    public static readonly StyledProperty<IReadOnlyList<LayoutBlock>?> BlocksProperty =
        AvaloniaProperty.Register<FileLayoutBar, IReadOnlyList<LayoutBlock>?>(nameof(Blocks));

    private const double BarHeight = 30;
    private const double Gap = 2;
    private const double MinRegionWidth = 4;
    private const double LegendTop = BarHeight + 8;
    private const double LegendLine = 18;
    private const double LegendItemGap = 18;

    private TokenCache? _tokens;
    private double[] _widths = [];
    private IReadOnlyList<LayoutBlock>? _widthsFor;
    private RegionGroup[] _groups = [];
    private double _widthsAt;

    static FileLayoutBar()
    {
        AffectsRender<FileLayoutBar>(BlocksProperty);
        AffectsMeasure<FileLayoutBar>(BlocksProperty);
    }

    /// <summary>Creates the bar.</summary>
    public FileLayoutBar()
    {
        ActualThemeVariantChanged += (_, _) =>
        {
            InvalidateMeasure();
            InvalidateVisual();
        };
    }

    /// <summary>Gets or sets the regions in file order.</summary>
    public IReadOnlyList<LayoutBlock>? Blocks { get => GetValue(BlocksProperty); set => SetValue(BlocksProperty, value); }

    /// <summary>Returns the widths of <paramref name="lengths"/> in <paramref name="total"/> pixels: proportional, with a minimum per region.</summary>
    internal static double[] Widths(IReadOnlyList<long> lengths, double total)
    {
        ArgumentNullException.ThrowIfNull(lengths);
        double[] widths = new double[lengths.Count];
        if (lengths.Count == 0)
        {
            return widths;
        }

        double available = Math.Max(0, total - (Gap * (lengths.Count - 1)));
        double sum = 0;
        foreach (long length in lengths)
        {
            sum += Math.Max(0, length);
        }

        // Regions that would fall under the minimum get it; the rest share what remains by size.
        double fixedWidth = 0;
        double flexibleBytes = 0;
        for (int index = 0; index < lengths.Count; index++)
        {
            double natural = sum <= 0 ? available / lengths.Count : Math.Max(0, lengths[index]) / sum * available;
            if (natural < MinRegionWidth)
            {
                widths[index] = MinRegionWidth;
                fixedWidth += MinRegionWidth;
            }
            else
            {
                widths[index] = -1;
                flexibleBytes += Math.Max(0, lengths[index]);
            }
        }

        double flexible = Math.Max(0, available - fixedWidth);
        for (int index = 0; index < lengths.Count; index++)
        {
            if (widths[index] < 0)
            {
                widths[index] = flexibleBytes <= 0 ? 0 : Math.Max(0, lengths[index]) / flexibleBytes * flexible;
            }
        }

        return widths;
    }

    /// <inheritdoc />
    protected override Size MeasureOverride(Size availableSize)
    {
        double width = double.IsInfinity(availableSize.Width) ? 800 : availableSize.Width;
        return new Size(width, LegendTop + (LegendLines(width) * LegendLine));
    }

    /// <inheritdoc />
    public override void Render(DrawingContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (Blocks is not { Count: > 0 } blocks || Bounds.Width <= 0)
        {
            return;
        }

        TokenCache tokens = _tokens = TokenCache.For(this, _tokens);
        if (!ReferenceEquals(blocks, _widthsFor) || Bounds.Width != _widthsAt)
        {
            _groups = Group(blocks);
            long[] lengths = new long[_groups.Length];
            for (int index = 0; index < _groups.Length; index++)
            {
                lengths[index] = _groups[index].Length;
            }

            _widths = Widths(lengths, Bounds.Width);
            _widthsFor = blocks;
            _widthsAt = Bounds.Width;
        }

        using (context.PushClip(new RoundedRect(new Rect(0, 0, Bounds.Width, BarHeight), 3)))
        {
            double x = 0;
            for (int index = 0; index < _groups.Length; index++)
            {
                RegionGroup group = _groups[index];
                Rect rect = new(Math.Round(x), 0, Math.Max(1, Math.Round(x + _widths[index]) - Math.Round(x)), BarHeight);
                DrawRegion(context, tokens, blocks, group, rect);
                x += _widths[index] + Gap;
            }
        }

        DrawLegend(context, tokens, blocks);
    }

    private static string FillKey(LayoutRole role) => role switch
    {
        LayoutRole.Data => "Brush.Lsm.File",
        LayoutRole.Filter => "Brush.Lsm.FileFill",
        LayoutRole.Properties => "Brush.Text.Secondary",
        LayoutRole.Metaindex => "Brush.Text.Tertiary",
        LayoutRole.Index => "Brush.Accent.Subtle",
        _ => "Brush.Text.Primary",
    };

    /// <summary>Merges consecutive regions of the same role (for example one region per data block) into one drawn region.</summary>
    private static RegionGroup[] Group(IReadOnlyList<LayoutBlock> blocks)
    {
        List<RegionGroup> groups = [];
        int start = 0;
        while (start < blocks.Count)
        {
            int end = start;
            long length = Math.Max(0, blocks[start].Length);
            while (end + 1 < blocks.Count && blocks[end + 1].Role == blocks[start].Role)
            {
                end++;
                length += Math.Max(0, blocks[end].Length);
            }

            groups.Add(new RegionGroup(start, end, blocks[start].Role, blocks[start].Offset, length));
            start = end + 1;
        }

        return [.. groups];
    }

    private static void DrawRegion(DrawingContext context, TokenCache tokens, IReadOnlyList<LayoutBlock> blocks, RegionGroup group, Rect rect)
    {
        context.FillRectangle(tokens.Brush(FillKey(group.Role)), rect);
        if (group.Role == LayoutRole.Data)
        {
            context.DrawRectangle(null, tokens.Pen("Brush.Lsm.FileEdge"), rect.Deflate(0.5));
            if (group.First == group.Last)
            {
                TextLayout label = tokens.Text(blocks[group.First].Label, "Brush.Text.Primary", 11.5, mono: true);
                using (context.PushClip(rect.Deflate(new Thickness(8, 0))))
                {
                    label.Draw(context, new Point(rect.Left + 8, Math.Round((BarHeight - label.Height) / 2)));
                }
            }
        }
        else if (group.Role == LayoutRole.Index)
        {
            context.DrawRectangle(null, tokens.Pen("Brush.Accent"), rect.Deflate(0.5));
        }

        // A selected member is marked at its own offset inside the merged region.
        for (int index = group.First; index <= group.Last; index++)
        {
            LayoutBlock member = blocks[index];
            if (!member.IsSelected)
            {
                continue;
            }

            double fraction = group.Length <= 0 ? 0 : (member.Offset - group.Offset) / (double)group.Length;
            double x = Math.Round(rect.Left + (Math.Clamp(fraction, 0, 1) * rect.Width));
            context.FillRectangle(tokens.Brush("Brush.Accent"), new Rect(Math.Min(x, rect.Right - 2), 0, 2, BarHeight));
        }
    }

    private void DrawLegend(DrawingContext context, TokenCache tokens, IReadOnlyList<LayoutBlock> blocks)
    {
        double x = 0;
        double y = LegendTop;
        foreach (LayoutBlock block in blocks)
        {
            if (block.Role == LayoutRole.Data)
            {
                continue;
            }

            TextLayout label = tokens.Text(block.Label, "Brush.Text.Tertiary", 11.5, mono: true);
            double width = 13 + label.Width;
            if (x > 0 && x + width > Bounds.Width)
            {
                x = 0;
                y += LegendLine;
            }

            Rect swatch = new(x, y + 4, 8, 8);
            context.FillRectangle(tokens.Brush(FillKey(block.Role)), swatch);
            if (block.Role == LayoutRole.Index)
            {
                context.DrawRectangle(null, tokens.Pen("Brush.Accent"), swatch.Deflate(0.5));
            }

            label.Draw(context, new Point(x + 13, y + ((LegendLine - label.Height) / 2)));
            x += width + LegendItemGap;
        }
    }

    private int LegendLines(double width)
    {
        if (Blocks is not { Count: > 0 } blocks)
        {
            return 0;
        }

        TokenCache tokens = _tokens = TokenCache.For(this, _tokens);
        int lines = 0;
        double x = 0;
        foreach (LayoutBlock block in blocks)
        {
            if (block.Role == LayoutRole.Data)
            {
                continue;
            }

            double itemWidth = 13 + tokens.Text(block.Label, "Brush.Text.Tertiary", 11.5, mono: true).Width;
            if (lines == 0)
            {
                lines = 1;
            }
            else if (x + itemWidth > width)
            {
                lines++;
                x = 0;
            }

            x += itemWidth + LegendItemGap;
        }

        return lines;
    }

    /// <summary>Consecutive regions of one role drawn as one.</summary>
    private readonly record struct RegionGroup(int First, int Last, LayoutRole Role, long Offset, long Length);
}
