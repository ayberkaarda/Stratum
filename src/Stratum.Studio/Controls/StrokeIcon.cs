using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace Stratum.Studio.Controls;

/// <summary>
/// Draws an outline icon by stroking a geometry authored on a square grid of <see cref="GridSize"/>
/// units. The stroke uses the inherited foreground, so icons follow the text colour of their container.
/// </summary>
internal sealed class StrokeIcon : Control
{
    /// <summary>Defines the <see cref="Data"/> property.</summary>
    public static readonly StyledProperty<Geometry?> DataProperty =
        AvaloniaProperty.Register<StrokeIcon, Geometry?>(nameof(Data));

    /// <summary>Defines the <see cref="Foreground"/> property.</summary>
    public static readonly StyledProperty<IBrush?> ForegroundProperty =
        TextElement.ForegroundProperty.AddOwner<StrokeIcon>();

    /// <summary>Defines the <see cref="StrokeThickness"/> property.</summary>
    public static readonly StyledProperty<double> StrokeThicknessProperty =
        AvaloniaProperty.Register<StrokeIcon, double>(nameof(StrokeThickness), 1.4);

    /// <summary>Defines the <see cref="GridSize"/> property.</summary>
    public static readonly StyledProperty<double> GridSizeProperty =
        AvaloniaProperty.Register<StrokeIcon, double>(nameof(GridSize), 16);

    static StrokeIcon()
    {
        AffectsRender<StrokeIcon>(DataProperty, ForegroundProperty, StrokeThicknessProperty, GridSizeProperty);
    }

    /// <summary>Gets or sets the geometry, in grid units.</summary>
    public Geometry? Data
    {
        get => GetValue(DataProperty);
        set => SetValue(DataProperty, value);
    }

    /// <summary>Gets or sets the stroke brush; inherited from the container by default.</summary>
    public IBrush? Foreground
    {
        get => GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    /// <summary>Gets or sets the stroke thickness, in grid units.</summary>
    public double StrokeThickness
    {
        get => GetValue(StrokeThicknessProperty);
        set => SetValue(StrokeThicknessProperty, value);
    }

    /// <summary>Gets or sets the size of the square grid the geometry is authored on.</summary>
    public double GridSize
    {
        get => GetValue(GridSizeProperty);
        set => SetValue(GridSizeProperty, value);
    }

    /// <inheritdoc />
    public override void Render(DrawingContext context)
    {
        Geometry? data = Data;
        IBrush? brush = Foreground;
        double grid = GridSize;
        if (data is null || brush is null || grid <= 0)
        {
            return;
        }

        double scale = Math.Min(Bounds.Width, Bounds.Height) / grid;
        if (scale <= 0)
        {
            return;
        }

        Pen pen = new(brush, StrokeThickness, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        using (context.PushTransform(Matrix.CreateScale(scale, scale)))
        {
            context.DrawGeometry(null, pen, data);
        }
    }
}
