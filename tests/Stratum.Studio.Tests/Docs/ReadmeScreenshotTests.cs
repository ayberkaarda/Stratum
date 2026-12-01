using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Presenters;
using Avalonia.Data;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Stratum.Studio.App;
using Stratum.Studio.Services;
using Stratum.Studio.Services.Engine;
using Stratum.Studio.Services.Inspection;
using Stratum.Studio.Services.Lsm;
using Stratum.Studio.Services.Metrics;
using Stratum.Studio.Services.Navigation;
using Stratum.Studio.Services.Sessions;
using Stratum.Studio.Services.Snapshots;
using Stratum.Studio.Services.Theming;
using Stratum.Studio.Services.Threading;
using Stratum.Studio.Services.Workloads;
using Stratum.Studio.Tests.Infrastructure;
using Stratum.Studio.ViewModels.Connection;
using Stratum.Studio.ViewModels.Inspection;
using Stratum.Studio.ViewModels.Keys;
using Stratum.Studio.ViewModels.Lsm;
using Stratum.Studio.ViewModels.Metrics;
using Stratum.Studio.ViewModels.Shell;
using Stratum.Studio.ViewModels.Snapshots;
using Stratum.Studio.ViewModels.Workloads;
using Stratum.Studio.Views;

namespace Stratum.Studio.Tests.Docs;

/// <summary>
/// Renders the README screenshots of every Studio page, in both themes at 1440 x 900, into
/// <c>docs/images</c>. The pages run on the real composition over a real database that a telemetry
/// ingest keeps busy for several minutes, so flushes, leveled compactions, snapshots and metric
/// history are genuine. Directory paths are shown under a neutral root instead of the temporary
/// folder. The capture takes minutes and rewrites tracked files, so it runs only when the
/// <c>STRATUM_CAPTURE_DOCS</c> environment variable is <c>1</c>.
/// </summary>
public sealed class ReadmeScreenshotTests
{
    private const int Width = 1440;
    private const int Height = 900;
    private const string NeutralRoot = @"D:\data";
    private const long MaxImageBytes = 400 * 1024;

    private static readonly TimeSpan Warmup = TimeSpan.FromSeconds(285);

    /// <summary>Gets a value indicating whether the capture was requested.</summary>
    public static bool CaptureEnabled => Environment.GetEnvironmentVariable("STRATUM_CAPTURE_DOCS") == "1";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact(SkipUnless = nameof(CaptureEnabled), Skip = "Set STRATUM_CAPTURE_DOCS=1 to refresh the README screenshots in docs/images.")]
    public Task Renders_every_page_for_the_readme() => Headless.RunAsync(async () =>
    {
        await using var studio = DocsStudio.Create();
        await studio.OpenAsync(Token);
        await studio.ScanAllAsync(Token);
        await studio.Shell.InitializeAsync(Token);

        using CancellationTokenSource ingestStop = new();
        var clock = Stopwatch.StartNew();
        var ingest = Task.Run(() => studio.IngestAsync(ingestStop.Token), CancellationToken.None);

        await PumpUntilAsync(clock, TimeSpan.FromSeconds(20), ingest);
        await studio.Snapshots.AcquireAsync("before-backfill", Token);
        await PumpUntilAsync(clock, TimeSpan.FromSeconds(110), ingest);
        await studio.Snapshots.AcquireAsync("nightly-export", Token);
        await PumpUntilAsync(clock, TimeSpan.FromSeconds(200), ingest);
        await studio.Snapshots.AcquireAsync("pre-migration", Token);

        await studio.Navigation.NavigateAsync(PageKey.Metrics, null, Token);
        MetricsViewModel metrics = studio.Page<MetricsViewModel>();
        metrics.Window = TimeSpan.FromMinutes(5);
        await PumpUntilAsync(clock, Warmup, ingest);
        await CaptureAsync(studio, "studio-metrics");

        await studio.Navigation.NavigateAsync(PageKey.LsmTree, null, Token);
        LsmViewModel lsm = studio.Page<LsmViewModel>();
        await WaitUntilAsync(() => lsm.Tree is { } tree && tree.Levels.Count(static l => !l.IsEmpty) >= 3, "the LSM tree");
        LsmLevel[] filled = lsm.Tree!.Levels.Where(static l => l.Number > 0 && !l.IsEmpty).ToArray();
        LsmLevel deepest = filled[^1];
        LsmLevel middle = filled[Math.Min(1, filled.Length - 1)];
        ulong selected = middle.Files[middle.Files.Length / 2].Number;
        lsm.SelectedFileNumber = selected;
        await WaitUntilAsync(() => lsm.SelectedFile is not null, "the selected file");
        await PumpAsync(TimeSpan.FromSeconds(1));
        await CaptureAsync(studio, "studio-lsm");

        await studio.Navigation.NavigateAsync(PageKey.SstInspector, new SstTarget.Live(deepest.Files[deepest.Files.Length / 2].Number), Token);
        SstInspectorViewModel sst = studio.Page<SstInspectorViewModel>();
        await WaitUntilAsync(() => sst.State == InspectorState.Loaded && sst.Blocks.Count > 4, "the SSTable");
        sst.SelectedBlock = sst.Blocks[3];
        await WaitUntilAsync(() => sst.Entries.Count > 0, "the block entries");
        await CaptureAsync(studio, "studio-sstable-inspector");

        await studio.Navigation.NavigateAsync(PageKey.WalInspector, null, Token);
        WalInspectorViewModel wal = studio.Page<WalInspectorViewModel>();
        await WaitUntilAsync(() => wal.LiveFiles.Any(static f => f.Model.Role == LogFileRole.ActiveWal), "the live WAL list");
        wal.SelectedFile = wal.LiveFiles.First(static f => f.Model.Role == LogFileRole.ActiveWal);
        await WaitUntilAsync(() => wal.State == InspectorState.Loaded && wal.Records.Count > 8, "the WAL records");
        wal.SelectedRecord = wal.Records[6];
        await WaitUntilAsync(() => wal.Batch is not null, "the batch contents");
        await CaptureAsync(studio, "studio-wal-inspector");

        await studio.Navigation.NavigateAsync(PageKey.KeyExplorer, null, Token);
        KeyExplorerViewModel keys = studio.Page<KeyExplorerViewModel>();
        keys.LowerBoundText = "evt/2026-11-14T03:00:00Z";
        keys.UpperBoundText = "evt/2026-11-14T04:00:00Z";
        await keys.ScanCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => keys.Rows.Count > 0 && !keys.IsLoading, "the first page");
        await SelectRowAsync(keys, 17);
        keys.Editor.AddPutToBatchCommand.Execute(null);
        await SelectRowAsync(keys, 5);
        keys.Editor.AddDeleteToBatchCommand.Execute(null);
        await SelectRowAsync(keys, 9);
        keys.Editor.View = ValueView.Json;
        await PumpAsync(TimeSpan.FromMilliseconds(500));
        await CaptureAsync(studio, "studio-key-explorer");

        await studio.Navigation.NavigateAsync(PageKey.Snapshots, null, Token);
        SnapshotsViewModel snapshots = studio.Page<SnapshotsViewModel>();
        await WaitUntilAsync(() => snapshots.Snapshots.Count == 3 && snapshots.SequenceLine.Marks.Count >= 3, "the snapshot rows");
        snapshots.Selected = snapshots.Snapshots.First(static s => s.Label == "nightly-export");
        await WaitUntilAsync(() => snapshots.ReleaseImpactText is not null, "the selection details");
        await CaptureAsync(studio, "studio-snapshots");

        await studio.Navigation.NavigateAsync(PageKey.WorkloadLab, null, Token);
        WorkloadLabViewModel lab = studio.Page<WorkloadLabViewModel>();
        lab.ConfirmTargetCommand.Execute(null);
        lab.KeySpaceText = "250,000 keys";
        lab.WorkersText = "1";
        lab.Kind = WorkloadKind.ReadRandom;
        lab.DurationText = "8 s";
        await lab.RunCommand.ExecuteAsync(null);
        lab.Kind = WorkloadKind.ReadSequential;
        lab.WorkersText = "2";
        lab.DurationText = "6 s";
        await lab.RunCommand.ExecuteAsync(null);
        lab.Kind = WorkloadKind.Mixed;
        lab.ReadPercent = 95;
        lab.WorkersText = "1";
        lab.DurationText = "40 s";
        lab.Sync = SyncMode.Always;
        Task running = lab.RunCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => lab.LiveThroughput.Count >= 12, "the live run", 60_000);
        lab.SelectedResult = lab.Results.FirstOrDefault();
        await CaptureAsync(studio, "studio-workload-lab");
        lab.CancelCommand.Execute(null);
        await running;

        await ingestStop.CancelAsync();
        await ingest;
        await studio.Session.CloseAsync(Token);
        await studio.Navigation.NavigateAsync(PageKey.Connection, null, Token);
        ConnectionViewModel connection = studio.Page<ConnectionViewModel>();
        await WaitUntilAsync(() => connection.RecentDatabases.Any(r => r.DirectoryPath == studio.DatabasePath), "the recent entry");
        connection.SelectedRecent = connection.RecentDatabases.First(r => r.DirectoryPath == studio.DatabasePath);
        await WaitUntilAsync(() => connection.Probe is not null && !connection.IsProbing, "the directory probe");
        await CaptureAsync(studio, "studio-connection");
        Assert.Equal(studio.DatabasePath, connection.DirectoryPath);
    });

    private static async Task SelectRowAsync(KeyExplorerViewModel keys, int index)
    {
        KeyRowViewModel row = keys.Rows[index];
        keys.SelectedRow = row;
        await WaitUntilAsync(() => keys.Editor.HasValue && keys.Editor.KeyText == row.KeyText, "the selected value");
    }

    private static async Task CaptureAsync(DocsStudio studio, string name)
    {
        foreach ((string suffix, ThemeVariant variant, ThemeChoice choice) in new[] { ("light", ThemeVariant.Light, ThemeChoice.Light), ("dark", ThemeVariant.Dark, ThemeChoice.Dark) })
        {
            studio.Theme.Apply(choice);
            ShellView shell = new() { DataContext = studio.Shell };
            Window window = HeadlessCapture.Show(shell, variant, Width, Height, w => w.DataTemplates.Add(studio.Pages));
            try
            {
                await PumpAsync(TimeSpan.FromMilliseconds(1500));
                NeutralizePaths(window, studio.Root);
                Dispatcher.UIThread.RunJobs();
                using WriteableBitmap frame = window.CaptureRenderedFrame()
                    ?? throw new InvalidOperationException("The headless renderer produced no frame.");
                AssertNoLocalPaths(window, studio.Root);
                string path = Path.Combine(ImageDirectory, $"{name}-{suffix}.png");
                frame.Save(path, PngBitmapEncoderOptions.Default);
                Assert.True(new FileInfo(path).Length <= MaxImageBytes, $"{path} is larger than {MaxImageBytes} bytes.");
            }
            finally
            {
                window.Close();
            }
        }
    }

    /// <summary>Shows every directory under the temporary root as if it lived under <see cref="NeutralRoot"/>.</summary>
    private static void NeutralizePaths(Visual root, string realRoot)
    {
        foreach (Visual visual in root.GetVisualDescendants())
        {
            switch (visual)
            {
                case TextBox box when Contains(box.Text, realRoot):
                    // Ending the view-model binding first keeps the new text from flowing back
                    // into the view model, which would probe the neutral path.
                    string shown = Replace(box.Text!, realRoot);
                    BindingOperations.GetBindingExpressionBase(box, TextBox.TextProperty)?.Dispose();
                    box.Text = shown;
                    break;
                case TextBlock block when block.Inlines is { Count: > 0 } inlines:
                    foreach (Run run in inlines.OfType<Run>().Where(r => Contains(r.Text, realRoot)))
                    {
                        run.Text = Replace(run.Text!, realRoot);
                    }

                    break;
                case TextBlock block when Contains(block.Text, realRoot):
                    block.Text = Replace(block.Text!, realRoot);
                    break;
            }
        }
    }

    private static void AssertNoLocalPaths(Visual root, string realRoot)
    {
        string temp = Path.TrimEndingDirectorySeparator(Path.GetTempPath());
        string user = Environment.UserName;
        foreach (string text in VisibleTexts(root))
        {
            Assert.False(Contains(text, realRoot) || Contains(text, temp), "A local path is visible: " + text);
            Assert.False(user.Length >= 3 && text.Contains(user, StringComparison.OrdinalIgnoreCase), "The user name is visible: " + text);
        }
    }

    private static IEnumerable<string> VisibleTexts(Visual root)
    {
        foreach (Visual visual in root.GetVisualDescendants())
        {
            if (visual is TextPresenter { Text: { } presented })
            {
                yield return presented;
            }
            else if (visual is TextBlock block)
            {
                if (block.Text is { } text)
                {
                    yield return text;
                }

                foreach (Run run in block.Inlines?.OfType<Run>() ?? [])
                {
                    if (run.Text is { } inline)
                    {
                        yield return inline;
                    }
                }
            }
        }
    }

    private static bool Contains(string? text, string value) =>
        text is not null && text.Contains(value, StringComparison.OrdinalIgnoreCase);

    private static string Replace(string text, string realRoot) =>
        text.Replace(realRoot, NeutralRoot, StringComparison.OrdinalIgnoreCase);

    private static string ImageDirectory
    {
        get
        {
            DirectoryInfo? current = new(AppContext.BaseDirectory);
            while (current is not null && !File.Exists(Path.Combine(current.FullName, "Stratum.slnx")))
            {
                current = current.Parent;
            }

            string directory = Path.Combine(current?.FullName ?? throw new InvalidOperationException("The repository root was not found."), "docs", "images");
            Directory.CreateDirectory(directory);
            return directory;
        }
    }

    private static async Task PumpUntilAsync(Stopwatch clock, TimeSpan until, Task ingest)
    {
        while (clock.Elapsed < until)
        {
            if (ingest.IsCompleted)
            {
                await ingest;
                throw new InvalidOperationException("The ingest stopped early.");
            }

            Dispatcher.UIThread.RunJobs();
            await Task.Delay(50);
        }
    }

    private static async Task PumpAsync(TimeSpan duration)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < duration)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(25);
        }

        Dispatcher.UIThread.RunJobs();
    }

    private static Task WaitUntilAsync(Func<bool> condition, string what, int timeoutMs = 20_000) =>
        StudioEnvironment.WaitUntilAsync(condition, what, timeoutMs);

    /// <summary>The full Studio composition over a telemetry database in a temporary directory.</summary>
    private sealed class DocsStudio : IAsyncDisposable
    {
        private const int Devices = 997;
        private readonly ServiceProvider _provider;
        private readonly IDatabaseAccess _access;

        private DocsStudio(ServiceProvider provider, string root)
        {
            _provider = provider;
            Root = root;
            Shell = provider.GetRequiredService<ShellViewModel>();
            Navigation = provider.GetRequiredService<INavigationService>();
            Session = provider.GetRequiredService<IDatabaseSession>();
            Recent = provider.GetRequiredService<IRecentDatabaseStore>();
            Monitor = provider.GetRequiredService<IEngineMonitor>();
            Snapshots = provider.GetRequiredService<ISnapshotService>();
            Theme = provider.GetRequiredService<IThemeService>();
            Pages = provider.GetRequiredService<PageRegistry>();
            _access = provider.GetRequiredService<IDatabaseAccess>();

            // Started before the database opens, as in a Studio session that was open all along, so the
            // event stream, the job timeline and the metric history cover the whole ingest.
            _ = provider.GetRequiredService<ILsmProjection>();
            _ = provider.GetRequiredService<IMetricsService>();
        }

        public string Root { get; }

        public string DatabasePath => Path.Combine(Root, "telemetry-db");

        public ShellViewModel Shell { get; }

        public INavigationService Navigation { get; }

        public IDatabaseSession Session { get; }

        public IRecentDatabaseStore Recent { get; }

        public IEngineMonitor Monitor { get; }

        public ISnapshotService Snapshots { get; }

        public IThemeService Theme { get; }

        public PageRegistry Pages { get; }

        public static DocsStudio Create()
        {
            Application application = Application.Current ?? throw new InvalidOperationException("The headless application is not running.");
            string root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "stratum-docs-" + Guid.NewGuid().ToString("N")));
            Directory.CreateDirectory(root);
            ServiceCollection services = new();
            services.AddStudioShell(application);
            services.AddStudioServices();
            string recentPath = Path.Combine(root, "recent-databases.json");
            services.AddSingleton(provider => new RecentDatabaseStore(provider.GetRequiredService<IUiDispatcher>(), recentPath));
            services.AddPage<ConnectionViewModel, ConnectionView>(PageKey.Connection);
            services.AddPage<KeyExplorerViewModel, KeyExplorerView>(PageKey.KeyExplorer);
            services.AddPage<SnapshotsViewModel, SnapshotsView>(PageKey.Snapshots);
            services.AddPage<LsmViewModel, LsmView>(PageKey.LsmTree);
            services.AddPage<MetricsViewModel, MetricsView>(PageKey.Metrics);
            services.AddPage<SstInspectorViewModel, SstInspectorView>(PageKey.SstInspector);
            services.AddPage<WalInspectorViewModel, WalInspectorView>(PageKey.WalInspector);
            services.AddPage<WorkloadLabViewModel, WorkloadLabView>(PageKey.WorkloadLab);
            return new DocsStudio(services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true }), root);
        }

        public T Page<T>()
            where T : PageViewModel =>
            Navigation.CurrentPage as T ?? throw new InvalidOperationException($"The current page is not {typeof(T).Name}.");

        /// <summary>
        /// Creates, fills and closes two smaller databases so the recent list holds real entries, then
        /// creates the telemetry database with small levels.
        /// </summary>
        public async Task OpenAsync(CancellationToken cancellationToken)
        {
            await Recent.LoadAsync(cancellationToken);
            await CreateClosedAsync("orders-replay", "order:", 6_000, cancellationToken);
            await CreateClosedAsync("lab-scratch", "bench:", 2_500, cancellationToken);

            DatabaseOptionsModel options = DatabaseOptionsModel.Default with
            {
                MetricsLabel = "telemetry",
                MemTableBytes = 2L * 1024 * 1024,
                TargetFileBytes = 768L * 1024,
                Level1Bytes = 1024L * 1024,
                LevelSizeMultiplier = 4,
                BlockCacheBytes = 8L * 1024 * 1024,
            };
            OpenOutcome outcome = await Session.OpenAsync(new OpenRequest(DatabasePath, OpenMode.CreateNew, options), cancellationToken);
            if (!outcome.Succeeded)
            {
                throw new InvalidOperationException("Opening the telemetry database failed: " + outcome.Failure?.Message);
            }

            await Monitor.RefreshAsync(cancellationToken);
        }

        private async Task CreateClosedAsync(string name, string prefix, int count, CancellationToken cancellationToken)
        {
            string path = Path.Combine(Root, name);
            OpenOutcome outcome = await Session.OpenAsync(new OpenRequest(path, OpenMode.CreateNew, DatabaseOptionsModel.Default with { MetricsLabel = name }), cancellationToken);
            if (!outcome.Succeeded)
            {
                throw new InvalidOperationException($"Creating {name} failed: " + outcome.Failure?.Message);
            }

            await _access.RunAsync(
                async (db, ct) =>
                {
                    using WriteBatch batch = new();
                    for (int i = 0; i < count; i++)
                    {
                        batch.Put(
                            Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{prefix}{i:000000}")),
                            Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{{\"id\":{i},\"status\":\"{(i % 3 == 0 ? "shipped" : "pending")}\"}}")));
                    }

                    await db.WriteAsync(batch, null, ct);
                    await db.FlushAsync(ct);
                    return true;
                },
                cancellationToken);
            await Session.CloseAsync(cancellationToken);
        }

        /// <summary>
        /// Runs one full forward scan, which makes the logical size estimate behind space amplification
        /// valid; on the new database it finishes at once and leaves no spike in the throughput chart.
        /// </summary>
        public Task<long> ScanAllAsync(CancellationToken cancellationToken) =>
            _access.RunAsync(
                static (db, ct) =>
                {
                    long count = 0;
                    using StratumIterator iterator = db.CreateIterator();
                    for (iterator.SeekToFirst(); iterator.IsValid; iterator.Next())
                    {
                        count++;
                    }

                    return count;
                },
                cancellationToken);

        /// <summary>
        /// Writes device events at a slowly varying rate of about 1,200 per second, overwrites device
        /// state, expires the oldest events and serves point reads and short scans until cancelled.
        /// </summary>
        public async Task IngestAsync(CancellationToken cancellationToken)
        {
            Random random = new(1729);
            string[] recent = new string[4096];
            long written = 0;
            long expired = 0;
            var clock = Stopwatch.StartNew();
            while (!cancellationToken.IsCancellationRequested)
            {
                double seconds = clock.Elapsed.TotalSeconds;
                double rate = 1200 * (1 + (0.3 * Math.Sin(seconds / 28)) + (seconds is > 150 and < 175 ? 0.8 : 0));
                long due = (long)(seconds * 1200) + (long)(0.3 * 1200 * 28 * (1 - Math.Cos(seconds / 28))) + (long)(Math.Clamp(seconds - 150, 0, 25) * 0.8 * 1200);
                if (written >= due)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(5, 40 * 1200 / rate)), CancellationToken.None);
                    continue;
                }

                int count = (int)Math.Min(64, due - written);
                long first = written;
                written += count;
                try
                {
                    await _access.RunAsync(
                        async (db, ct) =>
                        {
                            using WriteBatch batch = new();
                            for (long i = first; i < first + count; i++)
                            {
                                int device = (int)(i * 7919 % Devices);
                                string key = EventKey(i, device);
                                recent[i % recent.Length] = key;
                                batch.Put(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(EventValue(i, device, key)));
                                if (i % 4 == 0)
                                {
                                    batch.Put(Encoding.UTF8.GetBytes(StateKey(device)), Encoding.UTF8.GetBytes(StateValue(i, device)));
                                }
                            }

                            while (expired * 4 < first)
                            {
                                batch.Delete(Encoding.UTF8.GetBytes(EventKey(expired, (int)(expired * 7919 % Devices))));
                                expired++;
                            }

                            await db.WriteAsync(batch, null, ct);
                            ArrayBufferWriter<byte> value = new();
                            for (int r = 0; r < count * 2; r++)
                            {
                                value.Clear();
                                string probe = r % 5 == 0 ? StateKey(random.Next(Devices)) : recent[random.Next((int)Math.Min(recent.Length, first + count))] ?? StateKey(0);
                                db.TryGet(Encoding.UTF8.GetBytes(r % 9 == 0 ? probe + "-missing" : probe), value);
                            }

                            if (first % 512 < count)
                            {
                                using StratumIterator iterator = db.CreateIterator(new ReadOptions { LowerBound = Encoding.UTF8.GetBytes("dev/"), UpperBound = Encoding.UTF8.GetBytes("dev0") });
                                int seen = 0;
                                for (iterator.SeekToFirst(); iterator.IsValid && seen < 400; iterator.Next())
                                {
                                    seen++;
                                }
                            }

                            return true;
                        },
                        cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
            }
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

        private static string EventKey(long index, int device)
        {
            long second = index / 24;
            return string.Create(
                CultureInfo.InvariantCulture,
                $"evt/2026-11-14T{second / 3600 % 24:00}:{second / 60 % 60:00}:{second % 60:00}Z/dev-{device + 3:0000}");
        }

        private static string EventValue(long index, int device, string key) => string.Create(
            CultureInfo.InvariantCulture,
            $"{{\"device\":\"dev-{device + 3:0000}\",\"ts\":\"{key[4..24]}\",\"fw\":\"2.8.1\",\"temp_c\":{20 + (index % 37 / 10.0):0.0},\"rh\":{40 + (index % 19)}.2,\"battery_v\":3.{60 + (index % 30)},\"site\":\"ist-k3\",\"samples\":[21.38,21.41,21.40,21.44,21.42],\"flags\":{{\"door_open\":false,\"tamper\":false}},\"seq_local\":{88_000 + index}}}");

        private static string StateKey(int device) =>
            string.Create(CultureInfo.InvariantCulture, $"dev/dev-{device + 3:0000}/state");

        private static string StateValue(long index, int device) => string.Create(
            CultureInfo.InvariantCulture,
            $"{{\"device\":\"dev-{device + 3:0000}\",\"last_event\":{88_000 + index},\"online\":true,\"fw\":\"2.8.1\"}}");
    }
}
