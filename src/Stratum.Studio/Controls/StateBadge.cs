using Avalonia;
using Avalonia.Controls.Primitives;

namespace Stratum.Studio.Controls;

/// <summary>
/// A compact label with a square state mark. The colour comes from <see cref="Kind"/>, and the text is
/// mandatory because colour alone never carries meaning in the Studio.
/// </summary>
internal sealed class StateBadge : TemplatedControl
{
    /// <summary>Defines the <see cref="Kind"/> property.</summary>
    public static readonly StyledProperty<BadgeKind> KindProperty =
        AvaloniaProperty.Register<StateBadge, BadgeKind>(nameof(Kind));

    /// <summary>Defines the <see cref="Text"/> property.</summary>
    public static readonly StyledProperty<string?> TextProperty =
        AvaloniaProperty.Register<StateBadge, string?>(nameof(Text));

    /// <summary>Gets or sets the colour role.</summary>
    public BadgeKind Kind
    {
        get => GetValue(KindProperty);
        set => SetValue(KindProperty, value);
    }

    /// <summary>Gets or sets the label.</summary>
    public string? Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }
}
