using Microsoft.Extensions.DependencyInjection;
using Stratum.Studio.Services.Engine;
using Stratum.Studio.Services.Inspection;
using Stratum.Studio.Services.Keys;
using Stratum.Studio.Services.Lsm;
using Stratum.Studio.Services.Metrics;
using Stratum.Studio.Services.Sessions;
using Stratum.Studio.Services.Snapshots;
using Stratum.Studio.Services.Workloads;
using Stratum.Studio.Services.Writes;

namespace Stratum.Studio.Services;

internal static class ServiceRegistration
{
    public static IServiceCollection AddStudioServices(this IServiceCollection services)
    {
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<RecentDatabaseStore>();
        services.AddSingleton<IRecentDatabaseStore>(provider => provider.GetRequiredService<RecentDatabaseStore>());
        services.AddSingleton<EngineEventHub>();
        services.AddSingleton<DatabaseSession>();
        services.AddSingleton<IDatabaseSession>(provider => provider.GetRequiredService<DatabaseSession>());
        services.AddSingleton<IDatabaseAccess>(provider => provider.GetRequiredService<DatabaseSession>());
        services.AddSingleton<EngineMonitor>();
        services.AddSingleton<IEngineMonitor>(provider => provider.GetRequiredService<EngineMonitor>());
        services.AddSingleton<SnapshotService>();
        services.AddSingleton<ISnapshotService>(provider => provider.GetRequiredService<SnapshotService>());
        services.AddSingleton<IKeyBrowser, KeyBrowser>();
        services.AddSingleton<IKeyWriter, KeyWriter>();
        services.AddSingleton<ILsmProjection, LsmProjection>();
        services.AddSingleton<IEngineMaintenance, EngineMaintenance>();
        services.AddSingleton<IMetricsService, MetricsService>();
        services.AddSingleton<ISstInspector, SstInspector>();
        services.AddSingleton<ILogInspector, LogInspector>();
        services.AddSingleton<IWorkloadRunner, WorkloadRunner>();
        return services;
    }
}
