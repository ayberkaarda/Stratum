using System.Diagnostics;
using Stratum.Engine.IO;
using Stratum.Engine.Recovery;
using Stratum.Engine.Write;

namespace Stratum.Engine.IntegrationTests;

public sealed class WalCrashTests(ITestOutputHelper output)
{
    [Theory(Timeout = 45000)]
    [InlineData(SyncMode.None, false)]
    [InlineData(SyncMode.None, true)]
    [InlineData(SyncMode.Interval, false)]
    [InlineData(SyncMode.Interval, true)]
    public async Task Successful_barrier_requires_the_entire_prefix_after_crash(SyncMode mode, bool close)
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var fileSystem = new InMemoryFileSystem();
        string path = IntegrationSupport.MemoryPath($"barrier-{mode}-{close}");
        StratumDb database = await StratumDb.OpenAsync(path, IntegrationSupport.Options(mode), fileSystem.CreateCrashSession(),
            ct: TestContext.Current.CancellationToken);
        try
        {
            for (int index = 0; index < 3; index++)
            {
                using WriteBatch batch = Batch(index);
                await database.WriteAsync(batch, ct: TestContext.Current.CancellationToken);
            }

            if (close) { await database.DisposeAsync(); }
            else { await database.FlushAsync(TestContext.Current.CancellationToken); }
            fileSystem.Crash();
        }
        finally { await DisposeAfterCrashAsync(database); }

        await using StratumDb recovered = await StratumDb.OpenAsync(path, IntegrationSupport.Options(), fileSystem.CreateCrashSession(),
            ct: TestContext.Current.CancellationToken);
        AssertPrefix(recovered, 3, 3);
    }

    [Fact(Timeout = 45000)]
    public async Task Interval_sync_establishes_a_required_crash_prefix()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var fileSystem = new InMemoryFileSystem();
        string path = IntegrationSupport.MemoryPath("interval-prefix");
        var options = new StratumOptions { SyncMode = SyncMode.Interval, SyncInterval = TimeSpan.FromMilliseconds(5), PrefixExtractor = new FixedPrefixExtractor() };
        StratumDb database = await StratumDb.OpenAsync(path, options, fileSystem.CreateCrashSession(), ct: TestContext.Current.CancellationToken);
        try
        {
            using WriteBatch batch = Batch(0);
            await database.WriteAsync(batch, ct: TestContext.Current.CancellationToken);
            // Ignore segment-creation flushes: only a flush observed after the append establishes this prefix.
            string log = IntegrationSupport.LastLog(fileSystem, path);
            DateTime deadline = DateTime.UtcNow.AddSeconds(5);
            bool synced = false;
            while (!synced && DateTime.UtcNow < deadline)
            {
                bool appended = false;
                foreach (FileSystemBoundary boundary in fileSystem.Boundaries)
                {
                    if (boundary.Path != log || boundary.Timing != FaultTiming.After) { continue; }
                    if (boundary.Operation == FileSystemOperation.Write) { appended = true; }
                    if (appended && boundary.Operation == FileSystemOperation.Flush) { synced = true; }
                }

                if (!synced) { await Task.Delay(1, TestContext.Current.CancellationToken); }
            }

            Assert.True(synced, "The interval timer did not sync the appended record.");
            fileSystem.Crash();
        }
        finally { await DisposeAfterCrashAsync(database); }

        await using StratumDb recovered = await StratumDb.OpenAsync(path, IntegrationSupport.Options(), fileSystem.CreateCrashSession(),
            ct: TestContext.Current.CancellationToken);
        AssertPrefix(recovered, 1, 1);
    }

    [Theory(Timeout = 45000)]
    [InlineData(false, false, false, false)]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(false, true, false, true)]
    [InlineData(false, true, true, false)]
    [InlineData(false, true, true, true)]
    public async Task Mixed_concurrent_group_acknowledges_only_after_the_strongest_mode(bool alwaysFirst, bool crash, bool flush, bool after)
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var fileSystem = new InMemoryFileSystem();
        string path = IntegrationSupport.MemoryPath("mixed-group-" + alwaysFirst);
        StratumDb database = await StratumDb.OpenAsync(path, IntegrationSupport.Options(), fileSystem.CreateCrashSession(),
            ct: TestContext.Current.CancellationToken);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int composed = 0;
        int joined = 0;
        database.Writer!.StageHook = stage =>
        {
            if (stage == WriteQueueStage.JoinGroup) { Interlocked.Increment(ref joined); }
            if (stage != WriteQueueStage.ComposeGroup) { return; }
            int group = Interlocked.Increment(ref composed);
            if (group == 1)
            {
                entered.SetResult();
                if (!release.Wait(TimeSpan.FromSeconds(5))) { throw new TimeoutException("The first group was not released."); }
            }
            else if (group == 2 && crash)
            {
                fileSystem.InjectFault(flush ? FileSystemOperation.Flush : FileSystemOperation.Write,
                    timing: after ? FaultTiming.After : FaultTiming.Before, crash: true);
            }
        };
        var batches = new List<WriteBatch>();
        var pending = new List<Task>();
        try
        {
            batches.Add(Batch(0));
            pending.Add(database.WriteAsync(batches[0], ct: TestContext.Current.CancellationToken).AsTask());
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            for (int i = 1; i < 4; i++)
            {
                batches.Add(Batch(i));
                SyncMode mode = i == (alwaysFirst ? 1 : 3) ? SyncMode.Always : i == 2 ? SyncMode.Interval : SyncMode.None;
                pending.Add(database.WriteAsync(batches[i], new WriteOptions { SyncMode = mode }, TestContext.Current.CancellationToken).AsTask());
            }

            release.Set();
            Exception? failure = await Record.ExceptionAsync(() => Task.WhenAll(pending)
                .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            if (crash)
            {
                Assert.NotNull(failure);
                Assert.True(ContainsCrash(failure));
                fileSystem.ClearFault();
            }
            else { Assert.Null(failure); }
            Assert.Equal(2, composed);
            Assert.Equal(2, joined);
            if (!crash) { fileSystem.Crash(); }
        }
        finally
        {
            release.Set();
            await DisposeAfterCrashAsync(database);
            foreach (WriteBatch batch in batches) { batch.Dispose(); }
        }

        await using StratumDb recovered = await StratumDb.OpenAsync(path, IntegrationSupport.Options(), fileSystem.CreateCrashSession(),
            ct: TestContext.Current.CancellationToken);
        int prefix = AssertPrefix(recovered, 4, crash ? 0 : 4);
        Assert.True(prefix is 0 or 1 or 4, "Recovery exposed part of the three-batch group.");
    }

    internal static async Task DisposeAfterCrashAsync(StratumDb database)
    {
        Exception? failure = await Record.ExceptionAsync(() => database.DisposeAsync().AsTask());
        if (failure is not null) { Assert.True(ContainsCrash(failure), $"Unexpected disposal failure: {failure}"); }
    }

    [Theory(Timeout = 45000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Recovery_of_crash_damage_survives_another_crash_at_every_mutating_boundary(bool pages)
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        string path = IntegrationSupport.MemoryPath("double-crash-" + pages);
        InMemoryFileSystem baseline = await DamagedStateAsync(path, pages);
        baseline.ClearBoundaries();
        await using (StratumDb recovered = await StratumDb.OpenAsync(path, IntegrationSupport.Options(), baseline.CreateCrashSession(),
            ct: TestContext.Current.CancellationToken))
        {
            AssertPrefix(recovered, 1, 1);
            Assert.True(Assert.Single(recovered.RecoveryFindings).Truncated);
        }

        var occurrences = new Dictionary<FileSystemBoundary, int>();
        foreach (FileSystemBoundary boundary in baseline.Boundaries)
        {
            if (!IsCrashBoundary(boundary.Operation)) { continue; }
            occurrences.TryGetValue(boundary, out int occurrence);
            occurrences[boundary] = ++occurrence;
            InMemoryFileSystem fileSystem = await DamagedStateAsync(path, pages);
            int matches = 0;
            bool selected = false;
            fileSystem.InjectFault(boundary.Operation, occurrence, boundary.Timing, crash: true,
                pathPredicate: candidate =>
                {
                    if (candidate != boundary.Path) { return false; }
                    selected = ++matches == occurrence;
                    return true;
                });
            StratumDb? interrupted = null;
            Exception? failure = await Record.ExceptionAsync(async () =>
            {
                interrupted = await StratumDb.OpenAsync(path, IntegrationSupport.Options(), fileSystem.CreateCrashSession(),
                    ct: TestContext.Current.CancellationToken);
                await interrupted.DisposeAsync();
            });
            Assert.True(selected, $"Second crash boundary was not reached: {boundary} #{occurrence}");
            if (failure is not null) { Assert.True(ContainsCrash(failure), $"Second crash at {boundary}: {failure}"); }
            fileSystem.ClearFault();
            if (interrupted is not null) { await DisposeAfterCrashAsync(interrupted); }
            await using StratumDb final = await StratumDb.OpenAsync(path, IntegrationSupport.Options(), fileSystem.CreateCrashSession(),
                ct: TestContext.Current.CancellationToken);
            AssertPrefix(final, 1, 1);
        }

        output.WriteLine($"Double crash, pages={pages}: {occurrences.Count} distinct recovery boundaries.");
    }

    private static async Task<InMemoryFileSystem> DamagedStateAsync(string path, bool pages)
    {
        var fileSystem = new InMemoryFileSystem();
        StratumDb database = await StratumDb.OpenAsync(path, IntegrationSupport.Options(), fileSystem.CreateCrashSession(),
            ct: TestContext.Current.CancellationToken);
        try
        {
            using WriteBatch first = Batch(0);
            await database.WriteAsync(first, new WriteOptions { SyncMode = SyncMode.Always }, TestContext.Current.CancellationToken);
            string log = IntegrationSupport.LastLog(fileSystem, path);
            CrashOptions damage = pages
                ? new CrashOptions(Files: new Dictionary<string, FileCrashOptions>(StringComparer.Ordinal)
                {
                    [log] = new(Pages: new HashSet<int> { 0, 8, 16 }),
                })
                : new CrashOptions(TornWriteBytes: 32775);
            fileSystem.InjectFault(FileSystemOperation.Write, timing: FaultTiming.After, crash: true, damage: damage);
            using WriteBatch second = Batch(1);
            Exception? failure = await Record.ExceptionAsync(() => database.WriteAsync(second,
                ct: TestContext.Current.CancellationToken).AsTask());
            Assert.NotNull(failure);
            Assert.True(ContainsCrash(failure));
            fileSystem.ClearFault();
        }
        finally { await DisposeAfterCrashAsync(database); }

        return fileSystem;
    }

    // Each row replays about 1,300 crash recoveries, so its duration scales with CPU contention (about 3 to 6 s
    // unloaded, up to about 30 s with twenty test processes on twelve threads, with or without coverage) while the
    // slowest single recovery stays below half a second. The Interval row runs with an hour-long sync interval, so its timer never
    // fires and it costs the same as the None row. The summary line reports the slowest recovery so a hang stands
    // out from slowness.
    [Theory(Timeout = 180000)]
    [InlineData(SyncMode.Always)]
    [InlineData(SyncMode.Interval)]
    [InlineData(SyncMode.None)]
    public async Task Every_storage_boundary_preserves_atomic_batch_prefix(SyncMode mode)
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var elapsed = Stopwatch.StartNew();
        int runs = 0;
        TimeSpan slowest = TimeSpan.Zero;
        string slowestName = string.Empty;
        string path = IntegrationSupport.MemoryPath("crash-" + mode);
        var baseline = new InMemoryFileSystem();
        await PrepareAsync(baseline, path);
        baseline.ClearBoundaries();
        await RunWorkloadAsync(baseline, path, mode, new Progress());
        var boundaries = new List<FileSystemBoundary>();
        foreach (FileSystemBoundary boundary in baseline.Boundaries)
        {
            if (IsCrashBoundary(boundary.Operation)) { boundaries.Add(boundary); }
        }

        Assert.NotEmpty(boundaries);
        foreach (FileSystemOperation operation in new[]
        {
            FileSystemOperation.Write, FileSystemOperation.Flush, FileSystemOperation.Create,
            FileSystemOperation.Truncate, FileSystemOperation.SyncDirectory,
        })
        {
            Assert.Contains(boundaries, boundary => boundary.Operation == operation && boundary.Timing == FaultTiming.Before);
            Assert.Contains(boundaries, boundary => boundary.Operation == operation && boundary.Timing == FaultTiming.After);
        }

        var occurrences = new Dictionary<FileSystemBoundary, int>();
        foreach (FileSystemBoundary boundary in boundaries)
        {
            occurrences.TryGetValue(boundary, out int occurrence);
            occurrences[boundary] = ++occurrence;
            foreach ((string name, CrashOptions damage) in DamageVariants(baseline, path))
            {
                runs++;
                string label = $"{boundary.Operation}/{boundary.Timing}/{Path.GetFileName(boundary.Path)} #{occurrence}, {name}";
                long started = Stopwatch.GetTimestamp();
                try { await CheckCrashAsync(path, mode, boundary, occurrence, damage); }
                catch (Exception error)
                {
                    throw new InvalidOperationException($"{mode}: {label}", error);
                }

                TimeSpan duration = Stopwatch.GetElapsedTime(started);
                if (duration > slowest)
                {
                    slowest = duration;
                    slowestName = label;
                }
            }
        }
        output.WriteLine($"{mode}: {boundaries.Count} boundaries, {runs} crash recoveries, {elapsed.Elapsed.TotalSeconds:F2}s, slowest recovery {slowest.TotalMilliseconds:F0} ms at {slowestName}.");
    }

    private static bool IsCrashBoundary(FileSystemOperation operation) => operation is
        FileSystemOperation.Write or FileSystemOperation.Flush or FileSystemOperation.Create or
        FileSystemOperation.Truncate or FileSystemOperation.Rename or FileSystemOperation.Delete or FileSystemOperation.SyncDirectory;

    private static async Task PrepareAsync(InMemoryFileSystem fileSystem, string path)
    {
        await using (StratumDb database = await StratumDb.OpenAsync(path, IntegrationSupport.Options(), fileSystem.CreateCrashSession(), ct: TestContext.Current.CancellationToken))
        {
            Assert.Equal(0UL, database.VisibleSequence);
        }

        IntegrationSupport.AppendDamagedTail(fileSystem, IntegrationSupport.LastLog(fileSystem, path));
    }

    internal static IEnumerable<(string Name, CrashOptions Damage)> DamageVariants(InMemoryFileSystem baseline, string path)
    {
        yield return ("drop-unsynced", new CrashOptions());
        foreach (int bytes in new[] { 1, 6, 19, 32775 })
        {
            yield return ($"torn-{bytes}", new CrashOptions(TornWriteBytes: bytes));
        }

        var zeroFill = new Dictionary<string, FileCrashOptions>(StringComparer.Ordinal);
        var evenPages = new Dictionary<string, FileCrashOptions>(StringComparer.Ordinal);
        var latePages = new Dictionary<string, FileCrashOptions>(StringComparer.Ordinal);
        var files = new HashSet<string>(StringComparer.Ordinal);
        foreach (FileSystemBoundary boundary in baseline.Boundaries)
        {
            if (boundary.Operation == FileSystemOperation.Create)
            {
                files.Add(boundary.Path);
            }
        }

        // The prepared segment predates the recorded workload boundaries.
        foreach (string name in baseline.ListFiles(path))
        {
            if (name.EndsWith(".log", StringComparison.Ordinal) || name.EndsWith(".sst", StringComparison.Ordinal) ||
                name.EndsWith(".dbtmp", StringComparison.Ordinal) || name.StartsWith("MANIFEST-", StringComparison.Ordinal))
            {
                files.Add(Path.Combine(path, name));
            }
        }

        Assert.NotEmpty(files);
        foreach (string file in files)
        {
            zeroFill.Add(file, new FileCrashOptions(PersistedWrites: 0, TornWriteBytes: 7, ZeroFillExtent: true));
            evenPages.Add(file, new FileCrashOptions(Pages: new HashSet<int> { 0, 2, 4, 6, 8, 10, 12, 14, 16, 18 }));
            latePages.Add(file, new FileCrashOptions(Pages: new HashSet<int> { 0, 8, 9, 10, 16, 17, 18, 19, 20 }));
        }

        yield return ("zero-filled-extent", new CrashOptions(Files: zeroFill));
        yield return ("page-mask-even", new CrashOptions(Files: evenPages));
        yield return ("page-mask-late", new CrashOptions(Files: latePages));
        yield return ("page-seed-17", new CrashOptions(ReorderUnsyncedPages: true, Seed: 17));
        yield return ("page-seed-104729", new CrashOptions(ReorderUnsyncedPages: true, Seed: 104729));
    }

    [Fact(Timeout = 45000)]
    public void Page_masks_resolve_only_files_present_at_the_crash_boundary()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var fileSystem = new InMemoryFileSystem();
        string path = IntegrationSupport.MemoryPath("damage-paths");
        fileSystem.CreateDirectory(path);
        string missing = Path.Combine(path, "000001.log");
        string created = Path.Combine(path, "000099.log");
        var damage = new CrashOptions(Files: new Dictionary<string, FileCrashOptions>
        {
            [missing] = new(Pages: new HashSet<int> { 0 }),
        });
        CrashOptions? resolved = null;
        fileSystem.InjectFault(FileSystemOperation.Create, timing: FaultTiming.After, crash: true,
            crashDamageFactory: () => resolved = ResolveDamage(fileSystem, path, damage));
        Assert.Throws<SimulatedCrashException>(() => fileSystem.CreateFile(created));
        Assert.NotNull(resolved);
        Assert.Equal(created, Assert.Single(resolved.Files!).Key);
    }

    internal static CrashOptions ResolveDamage(InMemoryFileSystem fileSystem, string path, CrashOptions damage)
    {
        if (damage.Files is null) { return damage; }
        FileCrashOptions plan = damage.Files.Values.First();
        var files = new Dictionary<string, FileCrashOptions>(StringComparer.Ordinal);
        foreach (string file in fileSystem.ListFiles(path)) { files.Add(file, plan); }
        Assert.NotEmpty(files);
        return damage with { Files = files };
    }

    private static async Task CheckCrashAsync(string path, SyncMode mode, FileSystemBoundary boundary,
        int occurrence, CrashOptions damage)
    {
        var fileSystem = new InMemoryFileSystem();
        await PrepareAsync(fileSystem, path);
        fileSystem.ClearBoundaries();
        int matchingCalls = 0;
        bool crashSelected = false;
        fileSystem.InjectFault(boundary.Operation, occurrence, boundary.Timing, crash: true, damage: damage, crashDamageFactory: () => ResolveDamage(fileSystem, path, damage),
            pathPredicate: candidate =>
            {
                if (!string.Equals(candidate, boundary.Path, StringComparison.Ordinal)) { return false; }
                crashSelected = ++matchingCalls == occurrence;
                return true;
            });
        var progress = new Progress();
        Exception? failure = await Record.ExceptionAsync(() => RunWorkloadAsync(fileSystem, path, mode, progress,
            () => crashSelected));
        Assert.True(crashSelected, "The selected crash boundary was not reached.");
        // Clean shutdown may report a sync failure or finish disposal after fail-stop.
        if (failure is not null) { Assert.True(ContainsCrash(failure), $"Expected an injected crash, received {failure}"); }
        Assert.Contains(boundary, fileSystem.Boundaries);
        fileSystem.ClearFault();

        int readOnlyPrefix;
        StratumOptions readOnly = new() { ReadOnly = true, PrefixExtractor = new FixedPrefixExtractor() };
        await using (StratumDb inspection = await StratumDb.OpenAsync(path, readOnly, fileSystem.CreateCrashSession(), ct: TestContext.Current.CancellationToken))
        {
            readOnlyPrefix = AssertPrefix(inspection, progress.Attempted, progress.RequiredPrefix);
        }

        string lastLog = IntegrationSupport.LastLog(fileSystem, path);
        long lengthBefore = IntegrationSupport.ReadAll(fileSystem, lastLog).Length;
        int prefix;
        await using (StratumDb recovered = await StratumDb.OpenAsync(path, IntegrationSupport.Options(), fileSystem.CreateCrashSession(), ct: TestContext.Current.CancellationToken))
        {
            prefix = AssertPrefix(recovered, progress.Attempted, progress.RequiredPrefix);
            Assert.Equal(readOnlyPrefix, prefix);
            long discarded = 0;
            foreach (WalRecoveryFinding finding in recovered.RecoveryFindings)
            {
                Assert.True(finding.Truncated);
                Assert.Equal(Path.GetFileName(lastLog), finding.FileName);
                discarded += finding.DiscardedBytes;
            }

            Assert.Equal(discarded, lengthBefore - IntegrationSupport.ReadAll(fileSystem, lastLog).Length);
        }

        await using StratumDb reopened = await StratumDb.OpenAsync(path, IntegrationSupport.Options(), fileSystem.CreateCrashSession(), ct: TestContext.Current.CancellationToken);
        Assert.Equal(prefix, AssertPrefix(reopened, prefix, prefix));
        Assert.Empty(reopened.RecoveryFindings);
        ulong previousSequence = reopened.VisibleSequence;
        byte[] probe = [0xff, 0xff];
        await reopened.PutAsync(probe, new byte[] { 0x5a }, new WriteOptions { SyncMode = SyncMode.Always }, ct: TestContext.Current.CancellationToken);
        Assert.Equal(new byte[] { 0x5a }, IntegrationSupport.Get(reopened, probe));
        Assert.Equal(previousSequence + 1, reopened.VisibleSequence);
    }

    internal static bool ContainsCrash(Exception error)
    {
        for (Exception? current = error; current is not null; current = current.InnerException)
        {
            if (current is SimulatedCrashException) { return true; }
        }

        return false;
    }

    private static async Task RunWorkloadAsync(InMemoryFileSystem fileSystem, string path, SyncMode mode, Progress progress,
        Func<bool>? hasCrashed = null)
    {
        StratumDb? database = null;
        try
        {
            database = await StratumDb.OpenAsync(path, IntegrationSupport.Options(mode), fileSystem.CreateCrashSession(), ct: TestContext.Current.CancellationToken);
            if (hasCrashed?.Invoke() == true) { return; }
            for (int i = 0; i < 6; i++)
            {
                if (i == 3)
                {
                    StratumDb closing = database;
                    database = null;
                    await closing.DisposeAsync();
                    if (hasCrashed?.Invoke() == true) { return; }
                    progress.RequiredPrefix = 3;
                    database = await StratumDb.OpenAsync(path, IntegrationSupport.Options(mode), fileSystem.CreateCrashSession(), ct: TestContext.Current.CancellationToken);
                    if (hasCrashed?.Invoke() == true) { return; }
                }

                SyncMode writeMode = mode == SyncMode.Always ? (i % 3) switch
                {
                    0 => SyncMode.Always,
                    1 => SyncMode.None,
                    _ => SyncMode.Interval,
                } : mode;
                using WriteBatch batch = Batch(i);
                progress.Attempted = i + 1;
                await database.WriteAsync(batch, new WriteOptions { SyncMode = writeMode }, ct: TestContext.Current.CancellationToken);
                if (writeMode == SyncMode.Always) { progress.RequiredPrefix = i + 1; }
                if (hasCrashed?.Invoke() == true) { return; }
            }

            await database.FlushAsync(ct: TestContext.Current.CancellationToken);
            if (hasCrashed?.Invoke() == true) { return; }
            progress.RequiredPrefix = progress.Attempted;
            // The flush publishes before asynchronous WAL collection finishes. Drain that pass
            // so shutdown scheduling cannot change the boundary occurrence matrix.
            ulong liveLog = database.DescribeCurrentVersion().LogNumber;
            DateTime deadline = DateTime.UtcNow.AddSeconds(5);
            while (true)
            {
                bool obsolete = false;
                foreach (string name in fileSystem.ListFiles(path))
                {
                    if (name.EndsWith(".log", StringComparison.Ordinal) &&
                        ulong.TryParse(Path.GetFileNameWithoutExtension(name), out ulong number) && number < liveLog)
                    {
                        obsolete = true;
                    }
                }

                if (hasCrashed?.Invoke() == true) { return; }
                if (!obsolete) { break; }
                Assert.True(DateTime.UtcNow < deadline, "Obsolete WAL collection did not finish.");
                await Task.Delay(1, TestContext.Current.CancellationToken);
            }

            StratumDb last = database;
            database = null;
            await last.DisposeAsync();
        }
        finally
        {
            if (database is not null) { await database.DisposeAsync(); }
        }
    }

    internal static WriteBatch Batch(int index)
    {
        var batch = new WriteBatch();
        byte[] dataKey = [(byte)index, 0];
        byte[] markerKey = [(byte)index, 1];
        batch.Put(dataKey, Payload(index));
        batch.Put(markerKey, []);
        batch.Delete(markerKey);
        batch.Put(markerKey, new byte[] { (byte)(index + 1) });
        batch.Delete(new byte[] { index == 0 ? (byte)0xfe : (byte)(index - 1), 0 });
        return batch;
    }

    internal static byte[] Payload(int index)
    {
        byte[] bytes = new byte[index is 1 or 4 ? 70000 : 37];
        new Random(12345 + index).NextBytes(bytes);
        return bytes;
    }

    internal static int AssertPrefix(StratumDb database, int maximum, int minimum)
    {
        Assert.Equal(0UL, database.VisibleSequence % 5);
        // A synced manifest may preserve assigned sequences from an unsynced suffix.
        // Durable markers identify the data prefix independently of that high-water mark.
        int prefix = 0;
        while (prefix < maximum && IntegrationSupport.Get(database, [(byte)prefix, 1]) is not null) { prefix++; }
        Assert.InRange(prefix, minimum, maximum);
        Assert.True(database.VisibleSequence >= (ulong)(prefix * 5));
        SortedDictionary<byte[], byte[]> model = IntegrationSupport.NewModel();
        for (int i = 0; i < prefix; i++)
        {
            model[new byte[] { (byte)i, 0 }] = Payload(i);
            model[new byte[] { (byte)i, 1 }] = [(byte)(i + 1)];
            model.Remove(new byte[] { i == 0 ? (byte)0xfe : (byte)(i - 1), 0 });
        }

        IntegrationSupport.AssertState(database, model);
        for (int i = 0; i < 6; i++)
        {
            foreach (byte suffix in new byte[] { 0, 1 })
            {
                byte[] key = [(byte)i, suffix];
                Assert.Equal(model.TryGetValue(key, out byte[]? expected) ? expected : null,
                    IntegrationSupport.Get(database, key));
            }
        }

        return prefix;
    }

    private sealed class Progress
    {
        internal int Attempted { get; set; }
        internal int RequiredPrefix { get; set; }
    }
}
