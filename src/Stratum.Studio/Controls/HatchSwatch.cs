using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Stratum.Studio.Controls;

/// <summary>A legend swatch hatched in the tombstone colour, matching the hatching of the custom-drawn controls.</summary>
internal sealed class HatchSwatch : Control
{
    private TokenCache? _tokens;

    /// <summary>Creates the swatch.</summary>
    public HatchSwatch()
    {
        ClipToBounds = true;
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    /// <inheritdoc />
    public override void Render(DrawingContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        TokenCache tokens = _tokens = TokenCache.For(this, _tokens);
        double height = Bounds.Height;
        for (double x = -height; x < Bounds.Width; x += 3)
        {
            context.DrawLine(tokens.Pen("Brush.State.Tombstone"), new Point(x, height), new Point(x + height, 0));
        }
    }
}
