using Avalonia;
using Microsoft.Extensions.DependencyInjection;
using Stratum.Studio.App;
using Stratum.Studio.Services.Engine;
using Stratum.Studio.Services.Navigation;
using Stratum.Studio.Services.Sessions;
using Stratum.Studio.Services.Theming;
using Stratum.Studio.Services.Threading;
using Stratum.Studio.ViewModels.Shell;

namespace Stratum.Studio.Tests.Infrastructure;

/// <summary>
/// Builds the real shell composition (navigation, page registry, theme, shell view model) over
/// session, monitor and recent-list doubles.
/// </summary>
internal sealed class ShellHarness : IAsyncDisposable
{
    private readonly ServiceProvider _provider;

    private ShellHarness(ServiceProvider provider)
    {
        _provider = provider;
        Session = (FakeDatabaseSession)provider.GetRequiredService<IDatabaseSession>();
        Monitor = (FakeEngineMonitor)provider.GetRequiredService<IEngineMonitor>();
        Recent = (FakeRecentDatabaseStore)provider.GetRequiredService<IRecentDatabaseStore>();
        Navigation = provider.GetRequiredService<INavigationService>();
        Pages = provider.GetRequiredService<PageRegistry>();
        Shell = provider.GetRequiredService<ShellViewModel>();
        Theme = provider.GetRequiredService<IThemeService>();
    }

    public FakeDatabaseSession Session { get; }

    public FakeEngineMonitor Monitor { get; }

    public FakeRecentDatabaseStore Recent { get; }

    public INavigationService Navigation { get; }

    public PageRegistry Pages { get; }

    public ShellViewModel Shell { get; }

    public IThemeService Theme { get; }

    public T GetPage<T>()
        where T : PageViewModel =>
        Navigation.CurrentPage as T ?? throw new InvalidOperationException($"The current page is not {typeof(T).Name}.");

    /// <summary>Creates a harness; <paramref name="registerPages"/> registers the test sections.</summary>
    public static ShellHarness Create(bool registerPages = true)
    {
        Application application = Application.Current ?? throw new InvalidOperationException("The headless application is not running.");
        ServiceCollection services = new();
        services.AddStudioShell(application);
        services.AddSingleton<IUiDispatcher, InlineUiDispatcher>();
        services.AddSingleton<IDatabaseSession, FakeDatabaseSession>();
        services.AddSingleton<IEngineMonitor, FakeEngineMonitor>();
        services.AddSingleton<IRecentDatabaseStore, FakeRecentDatabaseStore>();
        if (registerPages)
        {
            services.AddPage<TestConnectionPage, TestPageView>(PageKey.Connection);
            services.AddPage<TestKeyExplorerPage, TestPageView>(PageKey.KeyExplorer);
            services.AddPage<TestSnapshotsPage, TestPageView>(PageKey.Snapshots);
            services.AddPage<TestSstInspectorPage, TestPageView>(PageKey.SstInspector);
        }

        return new ShellHarness(services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true }));
    }

    /// <summary>A representative engine sample for <paramref name="session"/>.</summary>
    public static EngineStatus SampleStatus(SessionInfo session, StallState stall = StallState.Normal, bool faulted = false) => new(
        session.SessionId,
        DateTimeOffset.UnixEpoch,
        VersionId: 3127,
        VisibleSequence: 18_442_907,
        Stall: stall,
        IsFaulted: faulted,
        LastBackgroundError: faulted ? "compaction failed" : null,
        ActiveMemTableBytes: 22_439_526,
        MemTableBudgetBytes: 32L * 1024 * 1024,
        ImmutableCount: 1,
        MaxImmutableCount: 2,
        L0FileCount: 4,
        L0SlowdownTrigger: 8,
        L0StopTrigger: 12,
        PendingCompactionBytes: 412L * 1024 * 1024,
        SnapshotCount: 2,
        PinnedVersionCount: 3,
        PendingWriteRequests: 0,
        PendingWriteBytes: 0,
        EventsObserved: 88_412,
        EventsDropped: 0,
        RunningJobs:
        [
            new RunningJob(412, EngineJobKind.Compaction, 1, 2, DateTimeOffset.UnixEpoch, 369L * 1024 * 1024),
            new RunningJob(411, EngineJobKind.Flush, null, 0, DateTimeOffset.UnixEpoch, 32L * 1024 * 1024),
        ]);

    public async ValueTask DisposeAsync()
    {
        Theme.Apply(ThemeChoice.System);
        Shell.Dispose();
        await _provider.DisposeAsync();
    }
}
