using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Microsoft.Extensions.DependencyInjection;
using Stratum.Studio.Services;
using Stratum.Studio.Services.Navigation;
using Stratum.Studio.Services.Runtime;
using Stratum.Studio.Services.Theming;
using Stratum.Studio.Services.Threading;
using Stratum.Studio.Services.Ui;
using Stratum.Studio.ViewModels.Connection;
using Stratum.Studio.ViewModels.Inspection;
using Stratum.Studio.ViewModels.Keys;
using Stratum.Studio.ViewModels.Lsm;
using Stratum.Studio.ViewModels.Metrics;
using Stratum.Studio.ViewModels.Shell;
using Stratum.Studio.ViewModels.Snapshots;
using Stratum.Studio.ViewModels.Workloads;
using Stratum.Studio.Views;

namespace Stratum.Studio.App;

/// <summary>Builds the dependency injection container of the Studio.</summary>
internal static class CompositionRoot
{
    /// <summary>Builds the application container for <paramref name="application"/>.</summary>
    public static ServiceProvider Build(Application application)
    {
        ServiceCollection services = new();
        services.AddStudioShell(application);
        services.AddStudioServices();
        services.AddPage<ConnectionViewModel, ConnectionView>(PageKey.Connection);
        services.AddPage<KeyExplorerViewModel, KeyExplorerView>(PageKey.KeyExplorer);
        services.AddPage<SnapshotsViewModel, SnapshotsView>(PageKey.Snapshots);
        services.AddPage<LsmViewModel, LsmView>(PageKey.LsmTree);
        services.AddPage<MetricsViewModel, MetricsView>(PageKey.Metrics);
        services.AddPage<SstInspectorViewModel, SstInspectorView>(PageKey.SstInspector);
        services.AddPage<WalInspectorViewModel, WalInspectorView>(PageKey.WalInspector);
        services.AddPage<WorkloadLabViewModel, WorkloadLabView>(PageKey.WorkloadLab);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
    }

    /// <summary>
    /// Registers the shell: UI dispatcher, theme, version information, folder picker and clipboard,
    /// section registry, navigation and the shell view model. The session, engine monitor and recent
    /// database services, and the sections themselves, are registered next to it.
    /// </summary>
    public static IServiceCollection AddStudioShell(this IServiceCollection services, Application application)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(application);
        services.AddSingleton<IUiDispatcher, AvaloniaUiDispatcher>();
        services.AddSingleton<IThemeService>(_ => new ThemeService(application));
        services.AddSingleton<IStudioInfo, StudioInfo>();
        services.AddSingleton(new TopLevelServices(() => (application.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow));
        services.AddSingleton<IFolderPicker>(static provider => provider.GetRequiredService<TopLevelServices>());
        services.AddSingleton<IClipboardService>(static provider => provider.GetRequiredService<TopLevelServices>());
        services.AddSingleton<IFilePicker>(static provider => provider.GetRequiredService<TopLevelServices>());
        services.AddSingleton<IFileSaver>(static provider => provider.GetRequiredService<TopLevelServices>());
        services.AddSingleton<PageRegistry>();
        services.AddSingleton<IPageFactory>(static provider => provider.GetRequiredService<PageRegistry>());
        services.AddSingleton<NavigationService>();
        services.AddSingleton<INavigationService>(static provider => provider.GetRequiredService<NavigationService>());
        services.AddSingleton<ShellViewModel>();
        return services;
    }
}
