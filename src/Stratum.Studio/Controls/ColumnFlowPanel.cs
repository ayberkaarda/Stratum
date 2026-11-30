using Avalonia;
using Avalonia.Controls;

namespace Stratum.Studio.Controls;

/// <summary>
/// Lays children out top to bottom in as many equal columns as fit (at least
/// <see cref="MinColumnWidth"/> wide, at most <see cref="MaxColumns"/>), starting a new column once
/// the current one reaches its share of the total height. Used for grouped option forms whose groups
/// differ in length.
/// </summary>
internal sealed class ColumnFlowPanel : Panel
{
    /// <summary>Defines the <see cref="MinColumnWidth"/> property.</summary>
    public static readonly StyledProperty<double> MinColumnWidthProperty =
        AvaloniaProperty.Register<ColumnFlowPanel, double>(nameof(MinColumnWidth), 320);

    /// <summary>Defines the <see cref="MaxColumns"/> property.</summary>
    public static readonly StyledProperty<int> MaxColumnsProperty =
        AvaloniaProperty.Register<ColumnFlowPanel, int>(nameof(MaxColumns), 3);

    /// <summary>Defines the <see cref="ColumnSpacing"/> property.</summary>
    public static readonly StyledProperty<double> ColumnSpacingProperty =
        AvaloniaProperty.Register<ColumnFlowPanel, double>(nameof(ColumnSpacing), 28);

    /// <summary>Defines the <see cref="RowSpacing"/> property.</summary>
    public static readonly StyledProperty<double> RowSpacingProperty =
        AvaloniaProperty.Register<ColumnFlowPanel, double>(nameof(RowSpacing), 16);

    private int[] _columnOf = [];
    private int _columns = 1;
    private double _columnWidth;

    static ColumnFlowPanel()
    {
        AffectsMeasure<ColumnFlowPanel>(MinColumnWidthProperty, MaxColumnsProperty, ColumnSpacingProperty, RowSpacingProperty);
    }

    /// <summary>Gets or sets the narrowest allowed column.</summary>
    public double MinColumnWidth
    {
        get => GetValue(MinColumnWidthProperty);
        set => SetValue(MinColumnWidthProperty, value);
    }

    /// <summary>Gets or sets the largest number of columns.</summary>
    public int MaxColumns
    {
        get => GetValue(MaxColumnsProperty);
        set => SetValue(MaxColumnsProperty, value);
    }

    /// <summary>Gets or sets the gap between columns.</summary>
    public double ColumnSpacing
    {
        get => GetValue(ColumnSpacingProperty);
        set => SetValue(ColumnSpacingProperty, value);
    }

    /// <summary>Gets or sets the gap between children of one column.</summary>
    public double RowSpacing
    {
        get => GetValue(RowSpacingProperty);
        set => SetValue(RowSpacingProperty, value);
    }

    /// <inheritdoc />
    protected override Size MeasureOverride(Size availableSize)
    {
        double width = double.IsInfinity(availableSize.Width) ? MinColumnWidth : availableSize.Width;
        double spacing = ColumnSpacing;
        int fit = (int)Math.Floor((width + spacing) / (MinColumnWidth + spacing));
        _columns = Math.Clamp(fit, 1, Math.Max(1, MaxColumns));
        _columnWidth = Math.Max(0, (width - (spacing * (_columns - 1))) / _columns);

        Avalonia.Controls.Controls children = Children;
        double total = 0;
        int visible = 0;
        foreach (Control child in children)
        {
            child.Measure(new Size(_columnWidth, double.PositiveInfinity));
            if (child.IsVisible)
            {
                total += child.DesiredSize.Height;
                visible++;
            }
        }

        total += RowSpacing * Math.Max(0, visible - 1);
        double target = total / _columns;
        _columnOf = new int[children.Count];
        double[] heights = new double[_columns];
        int column = 0;
        for (int i = 0; i < children.Count; i++)
        {
            Control child = children[i];
            if (!child.IsVisible)
            {
                _columnOf[i] = column;
                continue;
            }

            double height = child.DesiredSize.Height;
            double next = heights[column] + (heights[column] > 0 ? RowSpacing : 0) + height;
            if (heights[column] > 0 && column < _columns - 1 && next - (height / 2) > target)
            {
                column++;
                next = height;
            }

            heights[column] = next;
            _columnOf[i] = column;
        }

        return new Size(width, heights.Length == 0 ? 0 : heights.Max());
    }

    /// <inheritdoc />
    protected override Size ArrangeOverride(Size finalSize)
    {
        double[] offsets = new double[_columns];
        Avalonia.Controls.Controls children = Children;
        for (int i = 0; i < children.Count && i < _columnOf.Length; i++)
        {
            Control child = children[i];
            if (!child.IsVisible)
            {
                continue;
            }

            int column = _columnOf[i];
            double x = column * (_columnWidth + ColumnSpacing);
            double y = offsets[column] > 0 ? offsets[column] + RowSpacing : 0;
            child.Arrange(new Rect(x, y, _columnWidth, child.DesiredSize.Height));
            offsets[column] = y + child.DesiredSize.Height;
        }

        return finalSize;
    }
}
