using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.VisualTree;
using Stratum.Studio.Services.Inspection;

namespace Stratum.Studio.Controls;

/// <summary>
/// The 32 KiB block map of a WAL or manifest: one bar per block, four per row, with every fragment
/// placed at its offset inside the block. Full fragments use the file fill colour, first/middle/last
/// fragments the tertiary text colour, fragments of the selected record the accent, block-tail padding
/// is hatched and torn bytes use the corruption colour. Fragments are indexed by block and only the
/// rows inside the enclosing scroll viewer's viewport are drawn, so a frame costs the same for a 1 MiB
/// segment as for a 1 GiB one. Fragments narrower than half a pixel merge with a neighbour of the same kind.
/// </summary>
internal sealed class LogBlockMap : Control
{
    /// <summary>Defines the <see cref="Segments"/> property.</summary>
    public static readonly StyledProperty<IReadOnlyList<LogBlockSegment>?> SegmentsProperty =
        AvaloniaProperty.Register<LogBlockMap, IReadOnlyList<LogBlockSegment>?>(nameof(Segments));

    /// <summary>Defines the <see cref="SelectedRecordOrdinal"/> property.</summary>
    public static readonly StyledProperty<int?> SelectedRecordOrdinalProperty =
        AvaloniaProperty.Register<LogBlockMap, int?>(nameof(SelectedRecordOrdinal));

    /// <summary>Defines the <see cref="Columns"/> property.</summary>
    public static readonly StyledProperty<int> ColumnsProperty = AvaloniaProperty.Register<LogBlockMap, int>(nameof(Columns), 4);

    /// <summary>Bytes per block of the log framing.</summary>
    public const int BlockBytes = 32 * 1024;

    private const double NumberWidth = 32;
    private const double BarHeight = 14;
    private const double RowGap = 6;
    private const double ColumnGap = 16;
    private const int MaxCachedNumbers = 1024;

    private readonly Dictionary<int, string> _numbers = [];
    private TokenCache? _tokens;
    private ScrollViewer? _viewer;
    private IReadOnlyList<LogBlockSegment>? _indexed;
    private IReadOnlyList<LogBlockSegment> _ordered = [];
    private int[] _blockStart = [0];

    static LogBlockMap()
    {
        AffectsRender<LogBlockMap>(SegmentsProperty, SelectedRecordOrdinalProperty, ColumnsProperty);
        AffectsMeasure<LogBlockMap>(SegmentsProperty, ColumnsProperty);
    }

    /// <summary>Creates the map.</summary>
    public LogBlockMap()
    {
        ClipToBounds = true;
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    /// <summary>Gets or sets the fragments, ordered by block and start.</summary>
    public IReadOnlyList<LogBlockSegment>? Segments { get => GetValue(SegmentsProperty); set => SetValue(SegmentsProperty, value); }

    /// <summary>Gets or sets the record whose fragments are drawn in the accent colour.</summary>
    public int? SelectedRecordOrdinal { get => GetValue(SelectedRecordOrdinalProperty); set => SetValue(SelectedRecordOrdinalProperty, value); }

    /// <summary>Gets or sets the number of blocks per row.</summary>
    public int Columns { get => GetValue(ColumnsProperty); set => SetValue(ColumnsProperty, value); }

    /// <summary>Gets the number of fragment rectangles the last frame drew.</summary>
    internal int LastFragmentCount { get; private set; }

    /// <summary>Gets the first row the last frame drew.</summary>
    internal int LastFirstRow { get; private set; }

    /// <summary>Gets the number of rows the last frame drew.</summary>
    internal int LastRowCount { get; private set; }

    /// <summary>Gets the number of blocks the segments span.</summary>
    internal int BlockCount
    {
        get
        {
            EnsureIndex();
            return _blockStart.Length - 1;
        }
    }

    /// <summary>Returns the bar of <paramref name="block"/> in the current layout.</summary>
    internal Rect BlockBounds(int block)
    {
        int columns = Math.Max(1, Columns);
        double cell = (Bounds.Width - ((columns - 1) * ColumnGap)) / columns;
        int row = block / columns;
        int column = block % columns;
        double left = (column * (cell + ColumnGap)) + NumberWidth;
        return new Rect(Math.Round(left), row * (BarHeight + RowGap), Math.Max(0, Math.Round(cell - NumberWidth)), BarHeight);
    }

    /// <inheritdoc />
    protected override Size MeasureOverride(Size availableSize)
    {
        int columns = Math.Max(1, Columns);
        int rows = (BlockCount + columns - 1) / columns;
        double width = double.IsInfinity(availableSize.Width) ? 800 : availableSize.Width;
        return new Size(width, rows == 0 ? 0 : (rows * BarHeight) + ((rows - 1) * RowGap));
    }

    /// <inheritdoc />
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _viewer = this.FindAncestorOfType<ScrollViewer>();
        if (_viewer is not null)
        {
            _viewer.ScrollChanged += OnScrollChanged;
        }
    }

    /// <inheritdoc />
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (_viewer is not null)
        {
            _viewer.ScrollChanged -= OnScrollChanged;
            _viewer = null;
        }
    }

    /// <inheritdoc />
    public override void Render(DrawingContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        LastFragmentCount = 0;
        LastRowCount = 0;
        int blocks = BlockCount;
        if (blocks == 0 || Bounds.Width <= 0)
        {
            return;
        }

        TokenCache tokens = _tokens = TokenCache.For(this, _tokens);
        int columns = Math.Max(1, Columns);
        int rows = (blocks + columns - 1) / columns;
        Rect visible = VisibleRect();
        int firstRow = Math.Clamp((int)Math.Floor(visible.Top / (BarHeight + RowGap)), 0, rows - 1);
        int lastRow = Math.Clamp((int)Math.Ceiling(visible.Bottom / (BarHeight + RowGap)), firstRow, rows - 1);
        LastFirstRow = firstRow;
        LastRowCount = lastRow - firstRow + 1;
        int? selected = SelectedRecordOrdinal;
        for (int block = firstRow * columns; block < Math.Min(blocks, (lastRow + 1) * columns); block++)
        {
            Rect bar = BlockBounds(block);
            TextLayout number = tokens.Text(Number(block), "Brush.Text.Tertiary", 11.5, mono: true);
            number.Draw(context, new Point(bar.Left - NumberWidth, bar.Top + ((BarHeight - number.Height) / 2)));
            context.FillRectangle(tokens.Brush("Brush.Surface.Sunken"), bar, 1);
            DrawBlock(context, tokens, block, bar, selected);
        }
    }

    private void OnScrollChanged(object? sender, ScrollChangedEventArgs e) => InvalidateVisual();

    /// <summary>Returns the part of the control inside the enclosing scroll viewer, in control coordinates.</summary>
    private Rect VisibleRect()
    {
        Rect own = new(Bounds.Size);
        if (_viewer is null || _viewer.TranslatePoint(default, this) is not { } origin)
        {
            return own;
        }

        return own.Intersect(new Rect(origin, _viewer.Bounds.Size));
    }

    private void DrawBlock(DrawingContext context, TokenCache tokens, int block, Rect bar, int? selected)
    {
        IReadOnlyList<LogBlockSegment> segments = _ordered;
        int index = _blockStart[block];
        int end = _blockStart[block + 1];
        double scale = bar.Width / BlockBytes;
        while (index < end)
        {
            LogBlockSegment first = segments[index];
            bool isSelected = selected is not null && first.RecordOrdinal == selected;
            double left = bar.Left + (first.Start * scale);
            double right = left + (first.Length * scale);
            int next = index + 1;

            // Merge sub-pixel neighbours of the same kind in the same block.
            while (next < end && segments[next].Kind == first.Kind && (segments[next].RecordOrdinal == selected) == isSelected && right - left < 0.5)
            {
                right = bar.Left + ((segments[next].Start + segments[next].Length) * scale);
                next++;
            }

            DrawFragment(context, tokens, first.Kind, isSelected, new Rect(left, bar.Top, Math.Max(1, right - left), BarHeight));
            index = next;
        }
    }

    /// <summary>Indexes the segments by block once per segment list: block b owns [start[b], start[b + 1]).</summary>
    private void EnsureIndex()
    {
        IReadOnlyList<LogBlockSegment>? segments = Segments;
        if (ReferenceEquals(segments, _indexed))
        {
            return;
        }

        _indexed = segments;
        if (segments is not { Count: > 0 })
        {
            _ordered = [];
            _blockStart = [0];
            return;
        }

        bool ordered = true;
        int blocks = 0;
        for (int index = 0; index < segments.Count; index++)
        {
            LogBlockSegment segment = segments[index];
            blocks = Math.Max(blocks, segment.Block + 1);
            if (index > 0 && (segment.Block < segments[index - 1].Block
                || (segment.Block == segments[index - 1].Block && segment.Start < segments[index - 1].Start)))
            {
                ordered = false;
            }
        }

        _ordered = ordered ? segments : [.. segments.OrderBy(static s => s.Block).ThenBy(static s => s.Start)];
        int[] starts = new int[blocks + 1];
        int position = 0;
        for (int block = 0; block <= blocks; block++)
        {
            while (position < _ordered.Count && _ordered[position].Block < block)
            {
                position++;
            }

            starts[block] = position;
        }

        starts[blocks] = _ordered.Count;
        _blockStart = starts;
    }

    private void DrawFragment(DrawingContext context, TokenCache tokens, FragmentKind kind, bool selected, Rect rect)
    {
        LastFragmentCount++;
        if (kind == FragmentKind.Padding)
        {
            using (context.PushClip(rect))
            {
                for (double x = rect.Left - BarHeight; x < rect.Right; x += 3)
                {
                    context.DrawLine(tokens.Pen("Brush.State.Tombstone"), new Point(x, rect.Bottom), new Point(x + BarHeight, rect.Top));
                }
            }

            return;
        }

        string key = kind == FragmentKind.TornTail ? "Brush.State.Corruption"
            : selected ? "Brush.Accent"
            : kind == FragmentKind.Full ? "Brush.Lsm.FileFill"
            : "Brush.Text.Tertiary";
        context.FillRectangle(tokens.Brush(key), rect);
        if (rect.Width > 2)
        {
            context.FillRectangle(tokens.Brush("Brush.Surface.Panel"), new Rect(rect.Right - 1, rect.Top, 1, rect.Height));
        }
    }

    private string Number(int block)
    {
        if (!_numbers.TryGetValue(block, out string? text))
        {
            if (_numbers.Count >= MaxCachedNumbers)
            {
                _numbers.Clear();
            }

            text = block.ToString(block < 100 ? "D2" : "D", CultureInfo.InvariantCulture);
            _numbers[block] = text;
        }

        return text;
    }
}
