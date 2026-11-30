using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Stratum.Studio.App;
using Stratum.Studio.Services;
using Stratum.Studio.Services.Engine;
using Stratum.Studio.Services.Navigation;
using Stratum.Studio.Services.Sessions;
using Stratum.Studio.Services.Snapshots;
using Stratum.Studio.Services.Theming;
using Stratum.Studio.Services.Threading;
using Stratum.Studio.Services.Writes;
using Stratum.Studio.ViewModels.Connection;
using Stratum.Studio.ViewModels.Keys;
using Stratum.Studio.ViewModels.Shell;
using Stratum.Studio.ViewModels.Snapshots;
using Stratum.Studio.Views;

namespace Stratum.Studio.Tests.Infrastructure;

/// <summary>
/// The real Studio composition (shell, services, sections and views) over a database in a temporary
/// directory, with the recent database list kept in the same directory. Used by view tests to
/// render sections with real data.
/// </summary>
internal sealed class StudioEnvironment : IAsyncDisposable
{
    private readonly ServiceProvider _provider;

    private StudioEnvironment(ServiceProvider provider, string root)
    {
        _provider = provider;
        Root = root;
        Shell = provider.GetRequiredService<ShellViewModel>();
        Navigation = provider.GetRequiredService<INavigationService>();
        Session = provider.GetRequiredService<IDatabaseSession>();
        Recent = provider.GetRequiredService<IRecentDatabaseStore>();
        Monitor = provider.GetRequiredService<IEngineMonitor>();
        Snapshots = provider.GetRequiredService<ISnapshotService>();
        Writer = provider.GetRequiredService<IKeyWriter>();
        Theme = provider.GetRequiredService<IThemeService>();
        Pages = provider.GetRequiredService<PageRegistry>();
    }

    public string Root { get; }

    public string DatabasePath => Path.Combine(Root, "telemetry-db");

    public ShellViewModel Shell { get; }

    public INavigationService Navigation { get; }

    public IDatabaseSession Session { get; }

    public IRecentDatabaseStore Recent { get; }

    public IEngineMonitor Monitor { get; }

    public ISnapshotService Snapshots { get; }

    public IKeyWriter Writer { get; }

    public IThemeService Theme { get; }

    public PageRegistry Pages { get; }

    public static StudioEnvironment Create()
    {
        Application application = Application.Current ?? throw new InvalidOperationException("The headless application is not running.");
        string root = Path.Combine(Path.GetTempPath(), "stratum-studio-views-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        ServiceCollection services = new();
        services.AddStudioShell(application);
        services.AddStudioServices();
        string recentPath = Path.Combine(root, "recent-databases.json");
        services.AddSingleton(provider => new RecentDatabaseStore(provider.GetRequiredService<IUiDispatcher>(), recentPath));
        services.AddPage<ConnectionViewModel, ConnectionView>(PageKey.Connection);
        services.AddPage<KeyExplorerViewModel, KeyExplorerView>(PageKey.KeyExplorer);
        services.AddPage<SnapshotsViewModel, SnapshotsView>(PageKey.Snapshots);
        return new StudioEnvironment(services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true }), root);
    }

    public T Page<T>()
        where T : PageViewModel =>
        Navigation.CurrentPage as T ?? throw new InvalidOperationException($"The current page is not {typeof(T).Name}.");

    /// <summary>
    /// Creates the telemetry database, writes device events in three waves and acquires a snapshot
    /// between them, so snapshots trail the visible sequence.
    /// </summary>
    public async Task SeedAsync(CancellationToken cancellationToken)
    {
        await Recent.LoadAsync(cancellationToken);
        await Recent.RecordAsync(new RecentDatabase(Path.Combine(Root, "lab-scratch"), "lab-scratch", DateTimeOffset.UtcNow.AddDays(-1), 3_650_722_201, RecentDatabaseState.ClosedCleanly), cancellationToken);
        await Recent.RecordAsync(new RecentDatabase(Path.Combine(Root, "backups", "telemetry-db"), "telemetry-db (backup)", DateTimeOffset.UtcNow.AddDays(-2), 21_152_514_048, RecentDatabaseState.NotClosedCleanly), cancellationToken);
        await Recent.RecordAsync(new RecentDatabase(Path.Combine(Root, "orders-replay"), "orders-replay", DateTimeOffset.UtcNow.AddDays(-4), 9_556_302_438, RecentDatabaseState.LockedByAnotherProcess), cancellationToken);

        OpenOutcome outcome = await Session.OpenAsync(
            new OpenRequest(DatabasePath, OpenMode.CreateNew, DatabaseOptionsModel.Default with { MetricsLabel = "telemetry" }),
            cancellationToken);
        if (!outcome.Succeeded)
        {
            throw new InvalidOperationException("Opening the seed database failed: " + outcome.Failure?.Message);
        }

        await WriteWaveAsync(0, 700, cancellationToken);
        await Snapshots.AcquireAsync("before-backfill", cancellationToken);
        await WriteWaveAsync(700, 400, cancellationToken);
        await Snapshots.AcquireAsync("lab-baseline", cancellationToken);
        await WriteWaveAsync(1100, 300, cancellationToken);
        await Monitor.RefreshAsync(cancellationToken);
    }

    /// <summary>Closes the seeded database and opens it again with <paramref name="options"/>.</summary>
    public async Task ReopenAsync(DatabaseOptionsModel options, CancellationToken cancellationToken)
    {
        await Session.CloseAsync(cancellationToken);
        OpenOutcome outcome = await Session.OpenAsync(new OpenRequest(DatabasePath, OpenMode.OpenExisting, options), cancellationToken);
        if (!outcome.Succeeded)
        {
            throw new InvalidOperationException("Reopening the seed database failed: " + outcome.Failure?.Message);
        }

        await Monitor.RefreshAsync(cancellationToken);
    }

    /// <summary>Runs dispatcher work until <paramref name="condition"/> holds or the time runs out.</summary>
    public static async Task WaitUntilAsync(Func<bool> condition, string what, int timeoutMs = 10_000)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Timed out waiting for " + what + ".");
            }

            Dispatcher.UIThread.RunJobs();
            await Task.Delay(20);
        }

        Dispatcher.UIThread.RunJobs();
    }

    public static string EventKey(int index)
    {
        int second = 22 * 60 + (index / 3);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"evt/2026-11-14T03:{second / 60 % 60:00}:{second % 60:00}Z/dev-{(index * 7919 % 997) + 3:0000}");
    }

    public async ValueTask DisposeAsync()
    {
        Theme.Apply(ThemeChoice.System);
        Shell.Dispose();
        if (Session.Status.IsOpen)
        {
            await Session.CloseAsync(CancellationToken.None);
        }

        await _provider.DisposeAsync();
        Directory.Delete(Root, recursive: true);
    }

    private async Task WriteWaveAsync(int first, int count, CancellationToken cancellationToken)
    {
        List<BatchOperation> operations = [];
        for (int i = first; i < first + count; i++)
        {
            string key = EventKey(i);
            string device = key[^8..];
            string value = string.Create(
                CultureInfo.InvariantCulture,
                $"{{\"device\":\"{device}\",\"ts\":\"{key[4..24]}\",\"fw\":\"2.8.1\",\"temp_c\":{20 + (i % 37 / 10.0):0.0},\"rh\":{40 + (i % 19)}.2,\"battery_v\":3.{60 + (i % 30)},\"site\":\"ist-k3\",\"samples\":[21.38,21.41,21.40,21.44,21.42],\"flags\":{{\"door_open\":false,\"tamper\":false}},\"seq_local\":{88_000 + i}}}");
            operations.Add(new BatchOperation(BatchOperationKind.Put, Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(value)));
        }

        WriteOutcome outcome = await Writer.ApplyBatchAsync(operations, null, cancellationToken);
        if (!outcome.Succeeded)
        {
            throw new InvalidOperationException("Seeding failed: " + outcome.Message);
        }
    }
}
