using Avalonia.Media;
using Avalonia.Styling;
using Stratum.Studio.Services.Navigation;
using Stratum.Studio.Services.Sessions;
using Stratum.Studio.Services.Theming;
using Stratum.Studio.Tests.Infrastructure;
using Stratum.Studio.Views;

namespace Stratum.Studio.Tests.Shell;

/// <summary>
/// Renders the shell headless in both themes, saves the frames under artifacts/studio-screens and
/// checks the frame against the design tokens at fixed points of the layout.
/// </summary>
public sealed class ShellRenderingTests
{
    private const int Width = 1440;
    private const int Height = 900;

    public static TheoryData<string> Themes => new() { "light", "dark" };

    [Theory]
    [MemberData(nameof(Themes))]
    public Task Open_session_shell_renders_with_design_surfaces(string theme) => Headless.RunAsync(async () =>
    {
        await using var harness = ShellHarness.Create();
        await harness.Recent.RecordAsync(new RecentDatabase("D:\\stratum\\lab-scratch", "lab-scratch", DateTimeOffset.UnixEpoch, 3_650_722_201, RecentDatabaseState.ClosedCleanly), TestContext.Current.CancellationToken);
        SessionInfo session = harness.Session.OpenSession("telemetry-db", "D:\\stratum\\telemetry-db", label: "telemetry");
        harness.Monitor.Publish(ShellHarness.SampleStatus(session));
        await harness.Shell.InitializeAsync(TestContext.Current.CancellationToken);
        await harness.Navigation.NavigateAsync(PageKey.KeyExplorer, null, TestContext.Current.CancellationToken);

        using CapturedFrame frame = Render(harness, theme, "studio-shell-" + theme);

        Assert.Equal(Width, frame.Size.Width);
        Assert.Equal(Height, frame.Size.Height);
        var palette = Palette.For(theme);
        Assert.Equal(palette.Panel, frame.PixelAt(700, 4));
        Assert.Equal(palette.Raised, frame.PixelAt(100, 700));
        Assert.Equal(palette.Panel, frame.PixelAt(700, Height - 6));
        Assert.Equal(palette.App, frame.PixelAt(214, 400));
        Assert.Equal(palette.AccentSubtle, frame.PixelAt(190, 133));
    });

    [Theory]
    [MemberData(nameof(Themes))]
    public Task Closed_session_shell_renders_with_design_surfaces(string theme) => Headless.RunAsync(async () =>
    {
        await using var harness = ShellHarness.Create();
        await harness.Shell.InitializeAsync(TestContext.Current.CancellationToken);

        using CapturedFrame frame = Render(harness, theme, "studio-shell-closed-" + theme);

        var palette = Palette.For(theme);
        Assert.Equal(palette.Panel, frame.PixelAt(700, 4));
        Assert.Equal(palette.Raised, frame.PixelAt(100, 700));
        Assert.Equal(palette.AccentSubtle, frame.PixelAt(190, 101));
    });

    private static CapturedFrame Render(ShellHarness harness, string theme, string name)
    {
        harness.Theme.Apply(theme == "dark" ? ThemeChoice.Dark : ThemeChoice.Light);
        return HeadlessCapture.Render(
            new ShellView { DataContext = harness.Shell },
            theme == "dark" ? ThemeVariant.Dark : ThemeVariant.Light,
            Width,
            Height,
            name,
            window => window.DataTemplates.Add(harness.Pages));
    }

    private sealed record Palette(Color App, Color Panel, Color Raised, Color AccentSubtle)
    {
        public static Palette For(string theme) => theme == "dark"
            ? new Palette(Color.Parse("#0E1114"), Color.Parse("#15191D"), Color.Parse("#1B2025"), Color.Parse("#1D2747"))
            : new Palette(Color.Parse("#ECEEF0"), Color.Parse("#FFFFFF"), Color.Parse("#F6F7F8"), Color.Parse("#E3E9FA"));
    }
}
