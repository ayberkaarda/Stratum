using System.Diagnostics;
using Stratum.Engine.IO;
using Stratum.Engine.Wal;
using Stratum.Engine.Write;

namespace Stratum.Engine.IntegrationTests;

public sealed class LsmCrashTests(ITestOutputHelper output)
{
    [Fact(Timeout = 45000)]
    public async Task Multi_segment_read_only_recovery_is_unchanged_and_writable_recovery_reports_discarded_bytes()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        string path = IntegrationSupport.MemoryPath("lsm-read-only");
        InMemoryFileSystem fileSystem = await PrepareAsync(path, "recovery");
        var before = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (string name in fileSystem.ListFiles(path)) { before.Add(name, IntegrationSupport.ReadAll(fileSystem, Path.Combine(path, name))); }
        fileSystem.ClearBoundaries();
        await using (StratumDb readOnly = await StratumDb.OpenAsync(path, Options("recovery") with { ReadOnly = true }, fileSystem.CreateCrashSession(),
            ct: TestContext.Current.CancellationToken))
        {
            WalCrashTests.AssertPrefix(readOnly, 2, 2);
            Assert.Equal(3, Assert.Single(readOnly.RecoveryFindings).DiscardedBytes);
        }

        Assert.DoesNotContain(fileSystem.Boundaries, boundary => IsMutation(boundary.Operation));
        Assert.Equal(before.Count, fileSystem.ListFiles(path).Length);
        foreach (KeyValuePair<string, byte[]> pair in before)
        {
            Assert.Equal(pair.Value, IntegrationSupport.ReadAll(fileSystem, Path.Combine(path, pair.Key)));
        }

        var listener = new RecoveryListener();
        await using (StratumDb recovered = await StratumDb.OpenAsync(path, Options("recovery") with { EventListener = listener }, fileSystem.CreateCrashSession(),
            ct: TestContext.Current.CancellationToken))
        {
            WalCrashTests.AssertPrefix(recovered, 2, 2);
        }

        EngineEvent finding = Assert.Single(listener.Events, item => item.Kind == EngineEventKind.BackgroundError && item.Error?.Operation == "recovery");
        Assert.Equal(3, finding.Error!.DiscardedBytes);
        Assert.Equal("900000.log", finding.Error.FileName);
        Assert.False(fileSystem.FileExists(Path.Combine(path, "900001.sst")));
        Assert.False(fileSystem.FileExists(Path.Combine(path, "900002.dbtmp")));
    }

    // Each row replays about 1,000 to 2,500 crash recoveries; the duration scales with CPU contention (about 6 s
    // unloaded, up to 75 s with ten test processes on two cores) while the slowest single recovery stays below one
    // second. The summary line reports that slowest recovery so a hang stands out from slowness.
    [Theory(Timeout = 180000)]
    [InlineData("rotation")]
    [InlineData("flush")]
    [InlineData("compaction")]
    [InlineData("recovery")]
    [InlineData("obsolete-wal")]
    public async Task Every_lsm_boundary_preserves_durable_atomic_prefix_and_live_tables(string scenario)
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var elapsed = Stopwatch.StartNew();
        string path = IntegrationSupport.MemoryPath("lsm-crash-" + scenario);
        InMemoryFileSystem baseline = await PrepareAsync(path, scenario);
        baseline.ClearBoundaries();
        await RunAsync(baseline, path, scenario, new Progress());
        var counts = new Dictionary<FileSystemBoundary, int>();
        var failures = new List<string>();
        int runs = 0;
        TimeSpan slowest = TimeSpan.Zero;
        string slowestName = string.Empty;
        FileSystemBoundary[] expected = baseline.Boundaries.Where(boundary => IsMutation(boundary.Operation)).ToArray();
        for (int boundaryIndex = 0; boundaryIndex < expected.Length; boundaryIndex++)
        {
            FileSystemBoundary boundary = expected[boundaryIndex];
            // Group boundary counts by file kind; replay also checks the complete ordered prefix.
            FileSystemBoundary target = boundary with { Path = Kind(boundary.Path) };
            counts.TryGetValue(target, out int occurrence);
            counts[target] = ++occurrence;
            foreach ((string name, CrashOptions damage) in DamageVariants(baseline, path))
            {
                int repetitions = int.TryParse(Environment.GetEnvironmentVariable("STRATUM_CRASH_REPETITIONS"), out int count)
                    && count > 0 ? count : 1;
                for (int repetition = 0; repetition < repetitions; repetition++)
                {
                    runs++;
                    long started = Stopwatch.GetTimestamp();
                    Exception? failure = await Record.ExceptionAsync(() => CheckAsync(path, scenario, target, occurrence, damage, expected, boundaryIndex));
                    TimeSpan duration = Stopwatch.GetElapsedTime(started);
                    if (duration > slowest)
                    {
                        slowest = duration;
                        slowestName = $"{target.Operation}/{target.Timing}/{target.Path} #{occurrence}, {name}";
                    }

                    if (failure is not null)
                    {
                        string message = $"{scenario}: {target.Operation}/{target.Timing}/{target.Path} #{occurrence}, {name}, repetition {repetition}: {failure}";
                        output.WriteLine(message);
                        failures.Add(message);
                    }
                }
            }
        }

        Assert.Contains(counts.Keys, item => item.Operation == FileSystemOperation.Rename && item.Path == "CURRENT");
        Assert.Contains(counts.Keys, item => item.Operation == FileSystemOperation.Create && item.Path == "manifest");
        Assert.Contains(counts.Keys, item => item.Operation == FileSystemOperation.Create && item.Path == ".sst");
        Assert.Contains(counts.Keys, item => item.Operation == FileSystemOperation.Delete);
        Assert.Contains(counts.Keys, item => item.Operation == FileSystemOperation.Create && item.Path == ".dbtmp");
        if (scenario == "rotation") { Assert.Contains(counts.Keys, item => item.Operation == FileSystemOperation.Create && item.Path == ".log"); }
        if (scenario == "recovery") { Assert.Contains(counts.Keys, item => item.Operation == FileSystemOperation.Truncate); }
        if (scenario == "compaction")
        {
            Assert.True(counts[new FileSystemBoundary(FileSystemOperation.Create, FaultTiming.Before, "manifest")] >= 2,
                "The workload must roll the manifest after the snapshot installed during open.");
            Assert.Contains(counts.Keys, item => item.Operation == FileSystemOperation.Delete && item.Path == ".sst");
        }
        output.WriteLine($"{scenario}: {counts.Values.Sum()} boundaries, {runs} crash recoveries, {failures.Count} failures, {elapsed.Elapsed.TotalSeconds:F2}s, slowest recovery {slowest.TotalMilliseconds:F0} ms at {slowestName}.");
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures.Take(12)));
    }

    private static bool IsMutation(FileSystemOperation operation) => operation is
        FileSystemOperation.Write or FileSystemOperation.Flush or FileSystemOperation.Create or
        FileSystemOperation.Truncate or FileSystemOperation.Rename or FileSystemOperation.Delete or FileSystemOperation.SyncDirectory;

    private static IEnumerable<(string Name, CrashOptions Damage)> DamageVariants(InMemoryFileSystem baseline, string path)
    {
        foreach ((string Name, CrashOptions Damage) variant in WalCrashTests.DamageVariants(baseline, path)) { yield return variant; }
        yield return ("namespace-drop", new CrashOptions(DirectoryOperations: new Dictionary<string, IReadOnlySet<int>> { [path] = new HashSet<int>() }));
        yield return ("namespace-seed-17", new CrashOptions(ReorderDirectoryOperations: true, Seed: 17));
        yield return ("namespace-seed-104729", new CrashOptions(ReorderDirectoryOperations: true, Seed: 104729));
    }

    private static string Kind(string path)
    {
        string name = Path.GetFileName(path);
        if (name.StartsWith("MANIFEST-", StringComparison.Ordinal)) { return "manifest"; }
        string extension = Path.GetExtension(name);
        return extension.Length == 0 ? name : extension;
    }

    private static StratumOptions Options(string scenario) => IntegrationSupport.SmallOptions() with
    {
        MemTableBytes = scenario == "rotation" ? 8 * 1024 : 1024 * 1024,
        // This workload drives compaction explicitly, keeping background picks below their thresholds.
        L0CompactionTrigger = 4,
        Level1Bytes = 1024 * 1024,
    };

    private static async Task<InMemoryFileSystem> PrepareAsync(string path, string scenario)
    {
        var fileSystem = new InMemoryFileSystem();
        await using (StratumDb database = await StratumDb.OpenAsync(path, Options(scenario), fileSystem.CreateCrashSession(), 512,
            manualCollection: true, ct: TestContext.Current.CancellationToken))
        {
            using WriteBatch batch = WalCrashTests.Batch(0);
            await database.WriteAsync(batch, new WriteOptions { SyncMode = SyncMode.Always }, TestContext.Current.CancellationToken);
            if (scenario == "compaction")
            {
                await database.CompactRangeAsync(null, null, TestContext.Current.CancellationToken);
                using WriteBatch second = WalCrashTests.Batch(1);
                await database.WriteAsync(second, new WriteOptions { SyncMode = SyncMode.Always }, TestContext.Current.CancellationToken);
                await database.FlushAsync(TestContext.Current.CancellationToken);
            }

            await database.StopBackgroundWorkAndCollectAsync();
        }

        if (scenario == "recovery")
        {
            // Keep two replay segments and a torn tail; writable open must flush and clean orphans.
            using WriteBatch second = WalCrashTests.Batch(1);
            byte[] record = new byte[checked((int)second.EncodedSize)];
            Assert.True(second.TryCopyTo(record, out _, out int operations));
            WriteBatchFormat.WriteHeader(record, 6, (uint)operations);
            using (IRandomAccessFile file = fileSystem.CreateFile(Path.Combine(path, "900000.log")))
            using (var writer = new LogWriter(file))
            {
                writer.AddRecord(record);
                writer.Sync();
            }

            IntegrationSupport.AppendDamagedTail(fileSystem, Path.Combine(path, "900000.log"));
            foreach (string name in new[] { "900001.sst", "900002.dbtmp" })
            {
                using IRandomAccessFile orphan = fileSystem.CreateFile(Path.Combine(path, name));
                orphan.Write(new byte[] { 1, 2, 3 }, 0);
                orphan.FlushToDisk();
            }

            fileSystem.SyncDirectory(path);
        }

        return fileSystem;
    }

    private static async Task RunAsync(InMemoryFileSystem fileSystem, string path, string scenario, Progress progress,
        Func<bool>? crashed = null)
    {
        progress.Attempted = progress.Required = scenario is "compaction" or "recovery" ? 2 : 1;
        StratumDb? database = null;
        try
        {
            database = await StratumDb.OpenAsync(path, Options(scenario), fileSystem.CreateCrashSession(), 512, manualCollection: true, ct: TestContext.Current.CancellationToken);
            if (crashed?.Invoke() == true) { return; }
            if (scenario is "rotation" or "flush" or "obsolete-wal")
            {
                int batches = scenario == "rotation" ? 6 : scenario == "obsolete-wal" ? 3 : 2;
                for (int index = 1; index < batches; index++)
                {
                    using WriteBatch batch = WalCrashTests.Batch(index);
                    progress.Attempted = index + 1;
                    SyncMode mode = scenario == "rotation" && index is 1 or 4 ? SyncMode.None : SyncMode.Always;
                    await database.WriteAsync(batch, new WriteOptions { SyncMode = mode }, TestContext.Current.CancellationToken);
                    if (mode == SyncMode.Always) { progress.Required = index + 1; }
                    if (crashed?.Invoke() == true) { return; }
                    if (scenario == "obsolete-wal") { await database.FlushAsync(TestContext.Current.CancellationToken); }
                }
                await database.FlushAsync(TestContext.Current.CancellationToken);
            }
            else if (scenario == "compaction")
            {
                await database.CompactRangeAsync(null, null, TestContext.Current.CancellationToken);
            }

            if (crashed?.Invoke() == true) { return; }
            // Join both workers, including manifest rollover and input release, before collection.
            // Queued release notifications cannot split this explicit pass into different directory syncs.
            await database.StopBackgroundWorkAndCollectAsync();
            if (crashed?.Invoke() == true) { return; }
            VersionDescription version = database.DescribeCurrentVersion();
            var live = new HashSet<string>(StringComparer.Ordinal) { "CURRENT", "LOCK", "MANIFEST-" + version.ManifestNumber.ToString("D6", System.Globalization.CultureInfo.InvariantCulture) };
            foreach (FileDescription file in version.Files) { live.Add(file.Number.ToString("D6", System.Globalization.CultureInfo.InvariantCulture) + ".sst"); }
            foreach (ulong log in version.LiveWalNumbers) { live.Add(log.ToString("D6", System.Globalization.CultureInfo.InvariantCulture) + ".log"); }
            foreach (string name in fileSystem.ListFiles(path)) { Assert.Contains(Path.GetFileName(name), live); }
        }
        finally
        {
            if (database is not null) { await WalCrashTests.DisposeAfterCrashAsync(database); }
        }
    }

    private static async Task CheckAsync(string path, string scenario, FileSystemBoundary target, int occurrence, CrashOptions damage,
        FileSystemBoundary[] expected, int boundaryIndex)
    {
        InMemoryFileSystem fileSystem = await PrepareAsync(path, scenario);
        fileSystem.ClearBoundaries();
        int matches = 0;
        bool selected = false;
        fileSystem.InjectFault(target.Operation, occurrence, target.Timing, crash: true, damage: damage, crashDamageFactory: () => WalCrashTests.ResolveDamage(fileSystem, path, damage),
            pathPredicate: candidate =>
            {
                if (Kind(candidate) != target.Path) { return false; }
                selected = ++matches == occurrence;
                return true;
            });
        var progress = new Progress();
        Exception? failure = await Record.ExceptionAsync(() => RunAsync(fileSystem, path, scenario, progress, () => selected));
        Assert.True(selected, $"Boundary not reached: {target} #{occurrence}.");
        // Rotation permits the flush worker to overlap later WAL appends. Each kind still
        // has a stable occurrence count; serial scenarios also require the exact prefix.
        if (scenario != "rotation")
        {
            Assert.Equal(expected.Take(boundaryIndex + 1),
                fileSystem.Boundaries.Where(boundary => IsMutation(boundary.Operation)).Take(boundaryIndex + 1));
        }
        if (failure is not null) { Assert.True(WalCrashTests.ContainsCrash(failure), failure.ToString()); }
        fileSystem.ClearFault();
        int prefix;
        ulong highWater;
        await using (StratumDb recovered = await StratumDb.OpenAsync(path, Options(scenario), fileSystem.CreateCrashSession(), 512, TestContext.Current.CancellationToken))
        {
            prefix = WalCrashTests.AssertPrefix(recovered, progress.Attempted, progress.Required);
            highWater = recovered.VisibleSequence;
            Assert.InRange(highWater, (ulong)(progress.Required * 5), (ulong)(progress.Attempted * 5));
        }

        fileSystem.Crash();
        await using (StratumDb inspection = await StratumDb.OpenAsync(path, Options(scenario) with { ReadOnly = true }, fileSystem.CreateCrashSession(),
            ct: TestContext.Current.CancellationToken))
        {
            Assert.Equal(prefix, WalCrashTests.AssertPrefix(inspection, prefix, prefix));
            Assert.Equal(highWater, inspection.VisibleSequence);
            IntegrationSupport.AssertLiveTables(inspection, fileSystem, path);
        }

        await using StratumDb reopened = await StratumDb.OpenAsync(path, Options(scenario), fileSystem.CreateCrashSession(), 512, TestContext.Current.CancellationToken);
        Assert.Equal(prefix, WalCrashTests.AssertPrefix(reopened, prefix, prefix));
        Assert.Equal(highWater, reopened.VisibleSequence);
        Assert.Empty(reopened.RecoveryFindings);
    }

    private sealed class Progress
    {
        internal int Attempted { get; set; }
        internal int Required { get; set; }
    }

    private sealed class RecoveryListener : IEngineEventListener
    {
        internal System.Collections.Concurrent.ConcurrentQueue<EngineEvent> Events { get; } = new();
        public void OnEvent(EngineEvent value) => Events.Enqueue(value);
    }
}
