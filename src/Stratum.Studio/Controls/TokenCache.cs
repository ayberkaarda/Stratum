using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Media.TextFormatting;
using Avalonia.Styling;

namespace Stratum.Studio.Controls;

/// <summary>
/// Per-theme cache of token brushes, pens and text layouts for the small custom-drawn controls. Every
/// lookup after the first is a dictionary hit, so steady frames allocate nothing; the owner drops the
/// cache when its theme variant changes.
/// </summary>
internal sealed class TokenCache
{
    private const int MaxLayouts = 2048;

    private readonly Control _owner;
    private readonly Dictionary<string, IImmutableBrush> _brushes = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Key, double Thickness, bool Dashed), ImmutablePen> _pens = [];
    private readonly Dictionary<(string Text, string Brush, double Size, FontWeight Weight, bool Mono), TextLayout> _layouts = [];

    private TokenCache(Control owner, ThemeVariant theme)
    {
        _owner = owner;
        Theme = theme;
        Ui = Family("Font.Family.Ui");
        Mono = Family("Font.Family.Mono");
    }

    /// <summary>Gets the theme the cache was built for.</summary>
    public ThemeVariant Theme { get; }

    /// <summary>Gets the UI font family.</summary>
    public FontFamily Ui { get; }

    /// <summary>Gets the monospace font family.</summary>
    public FontFamily Mono { get; }

    /// <summary>Returns the cache for <paramref name="owner"/>'s current theme, reusing <paramref name="current"/> when it still matches.</summary>
    public static TokenCache For(Control owner, TokenCache? current)
    {
        ArgumentNullException.ThrowIfNull(owner);
        if (current is not null && current.Theme == owner.ActualThemeVariant)
        {
            return current;
        }

        current?.Clear();
        return new TokenCache(owner, owner.ActualThemeVariant);
    }

    /// <summary>Returns the token key of the stroke colour of a state.</summary>
    public static string StrokeKey(BadgeKind state) => state switch
    {
        BadgeKind.Accent => "Brush.Accent",
        BadgeKind.Flush => "Brush.State.Flush",
        BadgeKind.Compaction => "Brush.State.Compaction",
        BadgeKind.Slowdown => "Brush.State.Slowdown",
        BadgeKind.Stopped => "Brush.State.Stopped",
        BadgeKind.Tombstone => "Brush.State.Tombstone",
        BadgeKind.Corruption => "Brush.State.Corruption",
        BadgeKind.Valid => "Brush.State.Valid",
        _ => "Brush.Text.Secondary",
    };

    /// <summary>Returns the token key of the subtle colour of a state.</summary>
    public static string SubtleKey(BadgeKind state) => state switch
    {
        BadgeKind.Accent => "Brush.Accent.Subtle",
        BadgeKind.Flush => "Brush.State.Flush.Subtle",
        BadgeKind.Compaction => "Brush.State.Compaction.Subtle",
        BadgeKind.Slowdown => "Brush.State.Slowdown.Subtle",
        BadgeKind.Stopped => "Brush.State.Stopped.Subtle",
        BadgeKind.Tombstone => "Brush.State.Tombstone.Subtle",
        BadgeKind.Corruption => "Brush.State.Corruption.Subtle",
        BadgeKind.Valid => "Brush.State.Valid.Subtle",
        _ => "Brush.Surface.Sunken",
    };

    /// <summary>Returns the immutable brush of a <c>Brush.*</c> token.</summary>
    public IImmutableBrush Brush(string key)
    {
        if (_brushes.TryGetValue(key, out IImmutableBrush? brush))
        {
            return brush;
        }

        brush = _owner.TryFindResource(key, Theme, out object? value) && value is IBrush found
            ? found.ToImmutable()
            : throw new InvalidOperationException($"The theme resource '{key}' is missing.");
        _brushes[key] = brush;
        return brush;
    }

    /// <summary>Returns a pen in the colour of a <c>Brush.*</c> token.</summary>
    public ImmutablePen Pen(string key, double thickness = 1, bool dashed = false)
    {
        if (_pens.TryGetValue((key, thickness, dashed), out ImmutablePen? pen))
        {
            return pen;
        }

        pen = new ImmutablePen(Brush(key), thickness, dashed ? new ImmutableDashStyle([3, 3], 0) : null);
        _pens[(key, thickness, dashed)] = pen;
        return pen;
    }

    /// <summary>Returns a cached single-line layout of <paramref name="text"/>.</summary>
    public TextLayout Text(string text, string brushKey, double size, bool mono, FontWeight weight = FontWeight.Normal)
    {
        if (_layouts.TryGetValue((text, brushKey, size, weight, mono), out TextLayout? layout))
        {
            return layout;
        }

        if (_layouts.Count >= MaxLayouts)
        {
            ClearLayouts();
        }

        layout = new TextLayout(text, new Typeface(mono ? Mono : Ui, FontStyle.Normal, weight), size, Brush(brushKey), TextAlignment.Left,
            TextWrapping.NoWrap, null, null, FlowDirection.LeftToRight, double.PositiveInfinity);
        _layouts[(text, brushKey, size, weight, mono)] = layout;
        return layout;
    }

    /// <summary>Drops every cached layout.</summary>
    public void ClearLayouts()
    {
        foreach (TextLayout layout in _layouts.Values)
        {
            layout.Dispose();
        }

        _layouts.Clear();
    }

    private void Clear() => ClearLayouts();

    private FontFamily Family(string key) =>
        _owner.TryFindResource(key, Theme, out object? value) && value is FontFamily family ? family : FontFamily.Default;
}
