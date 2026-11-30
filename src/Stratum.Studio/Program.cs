using Avalonia;
using Stratum.Studio.App;

namespace Stratum.Studio;

/// <summary>Entry point of the Stratum Studio desktop application.</summary>
internal static class Program
{
    /// <summary>Starts the desktop lifetime.</summary>
    [STAThread]
    public static int Main(string[] args) => BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);

    /// <summary>Configures the application; also used by design-time tooling.</summary>
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<StudioApp>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
