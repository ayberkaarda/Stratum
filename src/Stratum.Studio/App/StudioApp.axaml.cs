using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Microsoft.Extensions.DependencyInjection;
using Stratum.Studio.Services.Sessions;
using Stratum.Studio.ViewModels.Shell;
using Stratum.Studio.Views;

namespace Stratum.Studio.App;

/// <summary>The Avalonia application: theme resources, composition root and the main window.</summary>
internal sealed partial class StudioApp : Application
{
    private ShutdownCoordinator? _shutdown;

    /// <inheritdoc />
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    /// <inheritdoc />
    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            ServiceProvider services = CompositionRoot.Build(this);
            DataTemplates.Add(services.GetRequiredService<PageRegistry>());
            ShellViewModel shell = services.GetRequiredService<ShellViewModel>();
            IDatabaseSession session = services.GetRequiredService<IDatabaseSession>();

            // Quitting asks before a pending batch is lost, then holds every shutdown request until
            // the container (and with it the session) has been disposed.
            _shutdown = new ShutdownCoordinator(
                PendingWorkInteraction.For(session).ConfirmAsync,
                services.DisposeAsync,
                desktop.Shutdown,
                session);
            MainWindow window = new() { DataContext = shell, Shutdown = _shutdown };
            window.Closing += OnMainWindowClosing;
            desktop.MainWindow = window;
            desktop.ShutdownRequested += OnShutdownRequested;
            _ = shell.InitializeAsync();
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void OnShutdownRequested(object? sender, ShutdownRequestedEventArgs e) => _shutdown?.OnShutdownRequested(e);

    // Closing the main window takes the same path as an application shutdown request.
    private void OnMainWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_shutdown is null || _shutdown.IsCompleted)
        {
            return;
        }

        ShutdownRequestedEventArgs request = new();
        _ = _shutdown.OnShutdownRequested(request);
        e.Cancel = request.Cancel;
    }
}
