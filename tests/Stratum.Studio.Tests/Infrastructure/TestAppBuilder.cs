using Avalonia;
using Avalonia.Headless;
using Stratum.Studio.App;
using Stratum.Studio.Tests.Infrastructure;

[assembly: AvaloniaTestApplication(typeof(TestAppBuilder))]

namespace Stratum.Studio.Tests.Infrastructure;

/// <summary>
/// Starts the real Studio application on the headless platform with Skia rendering, so tests see the
/// same theme resources as the desktop app and can capture rendered frames. No window becomes visible.
/// </summary>
public static class TestAppBuilder
{
    /// <summary>Builds the headless application.</summary>
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<StudioApp>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .WithInterFont();
}
