using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Stratum.Engine.IO;
using Stratum.Engine.Write;

namespace Stratum.Engine.IntegrationTests.Stress;

public sealed class ConcurrentStressTests(ITestOutputHelper output)
{
    private const int Writers = 3;
    private const int Keys = 24;
    private int _seed;

    [Fact(Timeout = 3660000)]
    public async Task Concurrent_operations_preserve_acknowledged_state_and_retained_snapshots()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        int seed = ReadSetting("STRATUM_STRESS_SEED", Random.Shared.Next(), int.MinValue, int.MaxValue);
        int seconds = ReadSetting("STRATUM_STRESS_SECONDS", 6, 1, 3600);
        output.WriteLine($"Stress seed: {seed}; duration: {seconds}s");
        try { await RunAsync(seed, seconds); }
        catch (Exception error) { throw new InvalidOperationException($"Stress seed {seed}; duration {seconds}s.", error); }
    }

    private async Task RunAsync(int seed, int seconds)
    {
        _seed = seed;
        CancellationToken token = TestContext.Current.CancellationToken;
        var fileSystem = new InMemoryFileSystem();
        string path = IntegrationSupport.MemoryPath("stress-" + seed.ToString(CultureInfo.InvariantCulture));
        StratumOptions options = IntegrationSupport.SmallOptions() with { MaxImmutableMemTables = 2 };
        StratumDb database = await StratumDb.OpenAsync(path, options, fileSystem.CreateCrashSession(), 4096, ct: token);
        var unobserved = new ConcurrentQueue<Exception>();
        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs args) => unobserved.Enqueue(args.Exception);
        TaskScheduler.UnobservedTaskException += OnUnobserved;
        int[] acknowledged = new int[Writers];
        Array.Fill(acknowledged, -1);
        long checks = 0;
        long barriers = 0;
        long compactions = 0;
        var elapsed = Stopwatch.StartNew();
        bool Running() => elapsed.Elapsed < TimeSpan.FromSeconds(seconds);
        var tasks = new List<Task>();
        // A published boundary must account for every complete atomic writer round, even before insertion starts.
        database.Writer!.StageHook = stage =>
        {
            if (stage != WriteQueueStage.Apply) { return; }
            using Snapshot snapshot = database.AcquireSnapshot();
            CheckAtomicRounds(Capture(database, snapshot), snapshot.Sequence);
        };
        try
        {
            for (int writer = 0; writer < Writers; writer++)
            {
                int identity = writer;
                tasks.Add(Task.Run(async () =>
                {
                    var random = new Random(seed ^ identity);
                    int round = 0;
                    do
                    {
                        using var batch = new WriteBatch();
                        int[] order = Enumerable.Range(0, Keys).ToArray();
                        random.Shuffle(order);
                        foreach (int key in order)
                        {
                            if (Deleted(identity, round, key)) { batch.Delete(Key(identity, key)); }
                            else { batch.Put(Key(identity, key), Value(identity, key, round)); }
                        }

                        await database.WriteAsync(batch, new WriteOptions { SyncMode = (SyncMode)random.Next(3) }, token);
                        Volatile.Write(ref acknowledged[identity], round++);
                        if (random.Next(8) == 0) { await Task.Delay(1, token); }
                        else { await Task.Yield(); }
                    } while (Running());
                }, token));
            }

            for (int reader = 0; reader < 2; reader++)
            {
                int identity = reader;
                tasks.Add(Task.Run(async () =>
                {
                    var random = new Random(seed ^ (0x1000 + identity));
                    ulong previous = 0;
                    do
                    {
                        using Snapshot snapshot = database.AcquireSnapshot();
                        Assert.True(snapshot.Sequence >= previous, "Snapshot sequence regressed.");
                        previous = snapshot.Sequence;
                        SortedDictionary<byte[], byte[]> retained = Capture(database, snapshot);
                        CheckAtomicRounds(retained, snapshot.Sequence);
                        ModelTests.CheckIterator(database, retained, random, snapshot);
                        // Keep this iterator's version pinned while maintenance replaces its input files.
                        using StratumIterator slow = database.CreateIterator(new ReadOptions { Snapshot = snapshot });
                        slow.SeekToFirst();
                        for (int step = 0; step < 4; step++)
                        {
                            await Task.Delay(random.Next(1, 5), token);
                            if (slow.IsValid)
                            {
                                Assert.Equal(retained[slow.Key.ToArray()], slow.Value.ToArray());
                                slow.Next();
                            }
                        }
                        CheckRetained(database, snapshot, retained);
                        CheckStats(database.GetStats());
                        Interlocked.Increment(ref checks);
                    } while (Running());
                }, token));
            }

            // Sample every writer-owned key, including deleted keys, without a snapshot.
            tasks.Add(Task.Run(async () =>
            {
                var random = new Random(seed ^ 0x2000);
                int[] previous = new int[Writers * Keys];
                Array.Fill(previous, -1);
                do
                {
                    for (int writer = 0; writer < Writers; writer++)
                    {
                        int key = random.Next(Keys);
                        int slot = writer * Keys + key;
                        byte[]? value = IntegrationSupport.Get(database, Key(writer, key));
                        if (value is null) { continue; }
                        int round = BinaryPrimitives.ReadInt32LittleEndian(value);
                        Assert.True(round >= previous[slot], "Point read sequence regressed.");
                        Assert.False(Deleted(writer, round, key));
                        Assert.Equal(Value(writer, key, round), value);
                        previous[slot] = round;
                    }

                    await Task.Delay(random.Next(3), token);
                } while (Running());
            }, token));

            tasks.Add(Task.Run(async () =>
            {
                var random = new Random(seed ^ 0x3000);
                do
                {
                    using Snapshot snapshot = database.AcquireSnapshot();
                    SortedDictionary<byte[], byte[]> retained = Capture(database, snapshot);
                    await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => database.FlushAsync(token).AsTask()));
                    Interlocked.Increment(ref barriers);
                    ReadOnlyMemory<byte>? start = random.Next(3) == 0 ? null : Key(random.Next(Writers), random.Next(Keys));
                    ReadOnlyMemory<byte>? end = random.Next(3) == 0 ? null : Key(random.Next(Writers), random.Next(Keys));
                    if (start is { } lower && end is { } upper && lower.Span.SequenceCompareTo(upper.Span) > 0)
                    { (start, end) = (end, start); }
                    if (random.Next(4) == 0) { end = start; }
                    await database.CompactRangeAsync(start, end, token);
                    CheckRetained(database, snapshot, retained);
                    Interlocked.Increment(ref compactions);
                    await Task.Delay(random.Next(6), token);
                } while (Running());
            }, token));

            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(seconds + 30), token);
            Assert.Null(database.GetStats().OldestRetainedSequence);
            database.Writer.StageHook = null;
            await database.CompactRangeAsync(null, null, token);
            SortedDictionary<byte[], byte[]> expected = IntegrationSupport.NewModel();
            for (int writer = 0; writer < Writers; writer++)
            {
                Assert.True(acknowledged[writer] >= 0);
                for (int key = 0; key < Keys; key++)
                {
                    if (!Deleted(writer, acknowledged[writer], key)) { expected[Key(writer, key)] = Value(writer, key, acknowledged[writer]); }
                }
            }

            IntegrationSupport.AssertState(database, expected);
            ulong mutations = (ulong)(acknowledged.Sum(round => (long)round + 1) * Keys);
            Assert.Equal(mutations, database.GetStats().VisibleSequence);
            CheckStats(database.GetStats());
            await IntegrationSupport.AssertCollectedAsync(database, fileSystem, path);
            await database.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15), token);
            fileSystem.Crash();
            await using (StratumDb recovered = await StratumDb.OpenAsync(path, options with { ReadOnly = true },
                fileSystem.CreateCrashSession(), ct: token))
            {
                IntegrationSupport.AssertState(recovered, expected);
                Assert.Equal(mutations, recovered.GetStats().VisibleSequence);
            }

            GC.Collect();
            GC.WaitForPendingFinalizers();
            Assert.Empty(unobserved);
            Assert.True(checks > 0 && barriers > 0 && compactions > 0);
            output.WriteLine($"Stress seed {seed}: {mutations} mutations; {checks} snapshot checks; {barriers} flush groups; {compactions} compactions.");
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
            await database.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15), token);
        }
    }

    private static SortedDictionary<byte[], byte[]> Capture(StratumDb database, Snapshot snapshot)
    {
        SortedDictionary<byte[], byte[]> retained = IntegrationSupport.NewModel();
        using StratumIterator iterator = database.CreateIterator(new ReadOptions { Snapshot = snapshot });
        byte[]? previous = null;
        for (iterator.SeekToFirst(); iterator.IsValid; iterator.Next())
        {
            byte[] key = iterator.Key.ToArray();
            if (previous is not null) { Assert.True(previous.AsSpan().SequenceCompareTo(key) < 0, "Forward order or duplicate key."); }
            Assert.InRange(iterator.Sequence, 1UL, snapshot.Sequence);
            retained.Add(key, iterator.Value.ToArray());
            previous = key;
        }

        return retained;
    }

    private static void CheckRetained(StratumDb database, Snapshot snapshot, SortedDictionary<byte[], byte[]> retained)
    {
        using StratumIterator iterator = database.CreateIterator(new ReadOptions { Snapshot = snapshot });
        iterator.SeekToLast();
        foreach (KeyValuePair<byte[], byte[]> pair in retained.Reverse())
        {
            Assert.True(iterator.IsValid, "Retained reverse iterator ended early.");
            Assert.Equal(pair.Key, iterator.Key.ToArray());
            Assert.Equal(pair.Value, iterator.Value.ToArray());
            Assert.Equal(pair.Value, IntegrationSupport.Get(database, pair.Key, new ReadOptions { Snapshot = snapshot }));
            iterator.Prev();
        }

        Assert.False(iterator.IsValid);
        for (int writer = 0; writer < Writers; writer++)
        {
            for (int key = 0; key < Keys; key++)
            {
                byte[] bytes = Key(writer, key);
                Assert.Equal(retained.TryGetValue(bytes, out byte[]? value) ? value : null,
                    IntegrationSupport.Get(database, bytes, new ReadOptions { Snapshot = snapshot }));
            }
        }
    }

    private void CheckAtomicRounds(SortedDictionary<byte[], byte[]> retained, ulong sequence)
    {
        ulong mutations = 0;
        for (int writer = 0; writer < Writers; writer++)
        {
            if (!retained.TryGetValue(Key(writer, 0), out byte[]? marker))
            {
                Assert.DoesNotContain(retained.Keys, key => key[0] == writer);
                continue;
            }

            int round = BinaryPrimitives.ReadInt32LittleEndian(marker);
            mutations += (ulong)(round + 1) * Keys;
            for (int key = 0; key < Keys; key++)
            {
                bool found = retained.TryGetValue(Key(writer, key), out byte[]? value);
                Assert.Equal(!Deleted(writer, round, key), found);
                if (found) { Assert.Equal(Value(writer, key, round), value); }
            }
        }

        Assert.Equal(sequence, mutations);
    }

    private static void CheckStats(EngineStats stats)
    {
        Assert.False(stats.IsFaulted, stats.LastBackgroundError);
        Assert.Equal(7, stats.Levels.Count);
        Assert.Equal(stats.L0FileCount, stats.Levels[0].FileCount);
        Assert.InRange(stats.ImmutableCount, 0, 2);
        Assert.True(stats.ActiveMemTableBytes >= 0 && stats.ImmutableMemTableBytes >= 0);
        Assert.True(stats.PendingWriteBytes >= 0 && stats.PendingWriteRequests >= 0);
        foreach (LevelStats level in stats.Levels)
        {
            Assert.True(level.FileCount >= 0 && level.Bytes >= 0);
            Assert.Equal(level.FileCount == 0, level.Bytes == 0);
        }

        if (stats.OldestRetainedSequence is { } oldest) { Assert.True(oldest <= stats.VisibleSequence); }
    }

    private bool Deleted(int writer, int round, int key) => key >= 16
        && new Random(unchecked(_seed ^ writer * 397 ^ round * 7919 ^ key * 104729)).Next(3) == 0;
    private static byte[] Key(int writer, int key) => [(byte)writer, (byte)key];

    private byte[] Value(int writer, int key, int round)
    {
        byte[] value = new byte[100];
        new Random(unchecked(_seed ^ writer * 397 ^ round * 7919 ^ key * 104729)).NextBytes(value);
        BinaryPrimitives.WriteInt32LittleEndian(value, round);
        return value;
    }

    private static int ReadSetting(string name, int fallback, int minimum, int maximum)
    {
        string? value = Environment.GetEnvironmentVariable(name);
        if (value is null) { return fallback; }
        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int result)
            && result >= minimum && result <= maximum) { return result; }
        throw new InvalidOperationException($"{name} must be an integer in {minimum}..{maximum}.");
    }
}
