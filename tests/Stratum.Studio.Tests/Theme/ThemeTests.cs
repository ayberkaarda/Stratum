using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;
using Stratum.Studio.Controls;
using Stratum.Studio.Tests.Infrastructure;

namespace Stratum.Studio.Tests.Theme;

/// <summary>Checks the design tokens and renders the control specimen in both themes.</summary>
public sealed partial class ThemeTests
{
    private static readonly string[] BaseBrushes =
    [
        "Brush.Surface.App", "Brush.Surface.Panel", "Brush.Surface.Raised", "Brush.Surface.Sunken",
        "Brush.Border.Subtle", "Brush.Border.Strong",
        "Brush.Text.Primary", "Brush.Text.Secondary", "Brush.Text.Tertiary",
        "Brush.Accent", "Brush.Accent.Subtle", "Brush.Accent.Foreground",
        "Brush.Lsm.File", "Brush.Lsm.FileEdge", "Brush.Lsm.FileFill", "Brush.Chart.Grid",
    ];

    private static readonly string[] States = ["Flush", "Compaction", "Slowdown", "Stopped", "Tombstone", "Corruption", "Valid"];

    public static TheoryData<string, string, string> DesignColors => new()
    {
        { "Brush.Surface.App", "#ECEEF0", "#0E1114" },
        { "Brush.Text.Tertiary", "#5F6872", "#838D97" },
        { "Brush.Accent", "#2450C8", "#7C9DFF" },
        { "Brush.Accent.Foreground", "#FFFFFF", "#0A0F1F" },
        { "Brush.State.Flush", "#0B7A72", "#3EC3B5" },
        { "Brush.State.Compaction.Subtle", "#EDE5FA", "#271E40" },
        { "Brush.State.Corruption", "#B8182F", "#FF6D83" },
        { "Brush.State.Valid.Subtle", "#DDF0E4", "#13291D" },
    };

    [Fact]
    public Task Every_brush_token_exists_in_both_themes_and_differs_between_them() => Headless.RunAsync(() =>
    {
        Application application = Application.Current!;
        List<string> keys = [.. BaseBrushes];
        foreach (string state in States)
        {
            keys.Add("Brush.State." + state);
            keys.Add("Brush.State." + state + ".Subtle");
        }

        foreach (string key in keys)
        {
            Color light = ResolveColor(application, key, ThemeVariant.Light);
            Color dark = ResolveColor(application, key, ThemeVariant.Dark);
            Assert.NotEqual(light, dark);
        }
    });

    [Theory]
    [MemberData(nameof(DesignColors))]
    public Task Brush_tokens_carry_the_design_values(string key, string light, string dark) => Headless.RunAsync(() =>
    {
        Application application = Application.Current!;
        Assert.Equal(Color.Parse(light), ResolveColor(application, key, ThemeVariant.Light));
        Assert.Equal(Color.Parse(dark), ResolveColor(application, key, ThemeVariant.Dark));
    });

    [Fact]
    public Task Type_space_and_shape_tokens_match_the_design() => Headless.RunAsync(() =>
    {
        Application application = Application.Current!;
        (string Key, double Value)[] doubles =
        [
            ("Font.Size.Display", 28), ("Font.Size.Title", 18), ("Font.Size.Subtitle", 15), ("Font.Size.Body", 13),
            ("Font.Size.BodyStrong", 13), ("Font.Size.Caption", 12), ("Font.Mono.Body", 12), ("Font.Mono.Small", 11.5),
            ("Space.1", 4), ("Space.2", 8), ("Space.3", 12), ("Space.4", 16), ("Space.6", 24), ("Space.8", 32),
            ("Height.Control", 28), ("Height.Row", 26), ("Shell.TopBar", 44), ("Shell.StatusBar", 26), ("Shell.NavWidth", 208),
        ];
        foreach ((string key, double value) in doubles)
        {
            Assert.True(application.TryGetResource(key, ThemeVariant.Light, out object? resource), key);
            Assert.Equal(value, Assert.IsType<double>(resource));
        }

        Assert.True(application.TryGetResource("Radius.Badge", ThemeVariant.Light, out object? badge));
        Assert.Equal(new CornerRadius(3), badge);
        Assert.True(application.TryGetResource("Radius.Control", ThemeVariant.Light, out object? control));
        Assert.Equal(new CornerRadius(4), control);
        Assert.True(application.TryGetResource("Radius.Panel", ThemeVariant.Light, out object? panel));
        Assert.Equal(new CornerRadius(6), panel);
    });

    [Fact]
    public Task Bundled_fonts_resolve_to_inter_and_jetbrains_mono() => Headless.RunAsync(() =>
    {
        Application application = Application.Current!;
        Assert.True(application.TryGetResource("Font.Family.Ui", ThemeVariant.Light, out object? ui));
        Assert.True(application.TryGetResource("Font.Family.Mono", ThemeVariant.Light, out object? mono));
        Typeface inter = new(Assert.IsType<FontFamily>(ui), FontStyle.Normal, FontWeight.SemiBold);
        Typeface jetBrains = new(Assert.IsType<FontFamily>(mono), FontStyle.Normal, FontWeight.Medium);
        Assert.True(FontManager.Current.TryGetGlyphTypeface(inter, out GlyphTypeface? interFace));
        Assert.True(FontManager.Current.TryGetGlyphTypeface(jetBrains, out GlyphTypeface? monoFace));
        Assert.StartsWith("Inter", interFace!.FamilyName, StringComparison.Ordinal);
        Assert.StartsWith("JetBrains Mono", monoFace!.FamilyName, StringComparison.Ordinal);
    });

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public Task Control_specimen_renders_with_state_badges(string theme) => Headless.RunAsync(() =>
    {
        ThemeVariant variant = theme == "dark" ? ThemeVariant.Dark : ThemeVariant.Light;
        using CapturedFrame frame = HeadlessCapture.Render(new ThemeGallery(), variant, 1440, 400, "studio-controls-" + theme);
        Assert.Equal(ResolveColor(Application.Current!, "Brush.Surface.App", variant), frame.PixelAt(4, 4));
        Assert.Equal(ResolveColor(Application.Current!, "Brush.Surface.Panel", variant), frame.PixelAt(60, 300));
    });

    [Fact]
    public void Views_reference_colours_only_through_tokens()
    {
        string root = RepositoryRoot();
        string[] folders = [Path.Combine(root, "src", "Stratum.Studio", "Views"), Path.Combine(root, "src", "Stratum.Studio", "Controls")];
        List<string> offenders = [];
        foreach (string folder in folders)
        {
            foreach (string file in Directory.EnumerateFiles(folder, "*.*", SearchOption.AllDirectories))
            {
                string text = File.ReadAllText(file);
                if (HexColor().IsMatch(text) || NamedBrush().IsMatch(text))
                {
                    offenders.Add(Path.GetRelativePath(root, file));
                }
            }
        }

        Assert.Empty(offenders);
    }

    [Fact]
    public void Badge_kinds_cover_every_engine_state()
    {
        foreach (string state in States)
        {
            Assert.True(Enum.TryParse(state, out BadgeKind _), state);
        }
    }

    private static Color ResolveColor(Application application, string key, ThemeVariant variant)
    {
        Assert.True(application.TryGetResource(key, variant, out object? resource), $"{key} is missing in {variant}.");
        return Assert.IsType<SolidColorBrush>(resource, exactMatch: false).Color;
    }

    private static string RepositoryRoot()
    {
        DirectoryInfo? current = new(AppContext.BaseDirectory);
        while (current is not null && !File.Exists(Path.Combine(current.FullName, "Stratum.slnx")))
        {
            current = current.Parent;
        }

        return current?.FullName ?? throw new InvalidOperationException("The repository root was not found.");
    }

    [GeneratedRegex("#[0-9A-Fa-f]{6}\\b|#[0-9A-Fa-f]{8}\\b")]
    private static partial Regex HexColor();

    [GeneratedRegex("(Background|Foreground|Fill|Stroke|BorderBrush)=\"(?!\\{)(?!Transparent\")[A-Za-z]+\"")]
    private static partial Regex NamedBrush();
}
