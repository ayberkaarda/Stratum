using Stratum.Engine.IO;
using Stratum.Engine.Write;

namespace Stratum.Engine.IntegrationTests;

public sealed class ConcurrentModelTests(ITestOutputHelper output)
{
    private const int Writers = 4;
    private static int Batches => int.TryParse(Environment.GetEnvironmentVariable("STRATUM_CONCURRENT_BATCHES"), out int count)
        && count is > 0 and <= 60 ? count : 24;
    private const int Entries = 16;

    [Theory(Timeout = 45000)]
    [InlineData(17)]
    [InlineData(104729)]
    [InlineData(8675309)]
    public async Task Concurrent_batches_and_readers_match_snapshot_model(int seed)
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        try { await RunAsync(seed); }
        catch (Exception error) { throw new InvalidOperationException($"Concurrent model seed {seed}.", error); }
    }

    private async Task RunAsync(int seed)
    {
        output.WriteLine($"Concurrent model seed: {seed}; writers: {Writers}; batches per writer: {Batches}; entries: {Entries}");
        await IntegrationSupport.AssertVersionHistoryAsync(seed);
        var fileSystem = new InMemoryFileSystem();
        await using StratumDb database = await StratumDb.OpenAsync(IntegrationSupport.MemoryPath("concurrent-" + seed),
            IntegrationSupport.SmallOptions(), fileSystem.CreateCrashSession(), 512, ct: TestContext.Current.CancellationToken);
        using StratumIterator before = database.CreateIterator();
        using var start = new ManualResetEventSlim();
        int finished = 0;
        int reads = 0;
        var tasks = new List<Task>();
        for (int reader = 0; reader < 2; reader++)
        {
            tasks.Add(Task.Run(() =>
            {
                start.Wait(TestContext.Current.CancellationToken);
                do
                {
                    ulong visible = database.VisibleSequence;
                    using Snapshot snapshot = database.AcquireSnapshot();
                    using StratumIterator iterator = database.CreateIterator(new ReadOptions { Snapshot = snapshot });
                    Assert.True(iterator.SnapshotSequence >= visible, $"Seed {seed}: sequence regressed.");
                    CheckSnapshot(database, iterator, seed, snapshot);
                    Thread.Yield();
                    using StratumIterator repeated = database.CreateIterator(new ReadOptions { Snapshot = snapshot });
                    Assert.Equal(iterator.SnapshotSequence, repeated.SnapshotSequence);
                    CheckSnapshot(database, repeated, seed, snapshot);
                    Interlocked.Increment(ref reads);
                    Thread.Yield();
                } while (Volatile.Read(ref finished) < Writers);
            }, TestContext.Current.CancellationToken));
        }

        tasks.Add(Task.Run(async () =>
        {
            start.Wait(TestContext.Current.CancellationToken);
            do
            {
                await database.FlushAsync(TestContext.Current.CancellationToken);
                await database.CompactRangeAsync(null, null, ct: TestContext.Current.CancellationToken);
                await Task.Delay(1, TestContext.Current.CancellationToken);
            } while (Volatile.Read(ref finished) < Writers);
        }, TestContext.Current.CancellationToken));

        // Check every apply boundary as well as reads racing with the actual insertion loop.
        database.Writer!.StageHook = stage =>
        {
            if (stage != WriteQueueStage.Apply) { return; }
            using Snapshot snapshot = database.AcquireSnapshot();
            using StratumIterator iterator = database.CreateIterator(new ReadOptions { Snapshot = snapshot });
            CheckSnapshot(database, iterator, seed, snapshot);
        };
        for (int writer = 0; writer < Writers; writer++)
        {
            int identity = writer;
            tasks.Add(Task.Run(async () =>
            {
                start.Wait(TestContext.Current.CancellationToken);
                var random = new Random(seed ^ identity);
                try
                {
                    for (int round = 0; round < 3; round++)
                    {
                        for (int batchId = identity * Batches; batchId < (identity + 1) * Batches; batchId++)
                        {
                            using var batch = new WriteBatch();
                            for (int entry = 0; entry < Entries; entry++)
                            {
                                if (round == 2 && entry is > 0 and < 6) { batch.Delete(Key(batchId, entry)); }
                                else { batch.Put(Key(batchId, entry), Value(seed, batchId, entry, round)); }
                            }
                            await database.WriteAsync(batch, new WriteOptions { SyncMode = (SyncMode)random.Next(3) },
                                TestContext.Current.CancellationToken);
                        }
                    }
                }
                finally { Interlocked.Increment(ref finished); }
            }, TestContext.Current.CancellationToken));
        }

        start.Set();
        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        Assert.True(reads > 0);
        Assert.Equal((ulong)(Writers * Batches * Entries * 3), database.VisibleSequence);
        await database.CompactRangeAsync(null, null, ct: TestContext.Current.CancellationToken);
        Assert.NotEmpty(database.DescribeCurrentVersion().Files);
        using Snapshot finalSnapshot = database.AcquireSnapshot();
        using StratumIterator final = database.CreateIterator(new ReadOptions { Snapshot = finalSnapshot });
        CheckSnapshot(database, final, seed, finalSnapshot);
        // Retain a populated iterator across a later atomic write, then repeat both directions.
        database.Writer.StageHook = null;
        using (var later = new WriteBatch())
        {
            for (int entry = 0; entry < Entries; entry++) { later.Put([0xfe, (byte)entry], [(byte)entry]); }
            await database.WriteAsync(later, ct: TestContext.Current.CancellationToken);
        }

        CheckSnapshot(database, final, seed, finalSnapshot);
        before.SeekToFirst();
        Assert.Equal(0UL, before.SnapshotSequence);
        Assert.False(before.IsValid);
        final.Dispose();
        finalSnapshot.Dispose();
        before.Dispose();
        Assert.Null(database.GetStats().OldestRetainedSequence);
        await IntegrationSupport.AssertCollectedAsync(database, fileSystem,
            IntegrationSupport.MemoryPath("concurrent-" + seed));
        output.WriteLine($"Seed {seed}: {reads} concurrent snapshot checks.");
    }

    private static void CheckSnapshot(StratumDb database, StratumIterator iterator, int seed, Snapshot? snapshot = null)
    {
        int[] counts = new int[Writers * Batches];
        int[] rounds = new int[counts.Length];
        Array.Fill(rounds, -1);
        ulong total = 0;
        byte[]? previous = null;
        iterator.SeekToFirst();
        while (iterator.IsValid)
        {
            int batch = iterator.Key[0];
            int entry = iterator.Key[1];
            Assert.InRange(batch, 0, counts.Length - 1);
            Assert.InRange(entry, 0, Entries - 1);
            if (entry == 0) { rounds[batch] = iterator.Value[0]; }
            int round = rounds[batch];
            Assert.InRange(round, 0, 2);
            Assert.False(round == 2 && entry is > 0 and < 6);
            byte[] expected = Value(seed, batch, entry, round);
            byte[] key = iterator.Key.ToArray();
            if (previous is not null) { Assert.True(previous.AsSpan().SequenceCompareTo(key) < 0, $"Seed {seed}: forward order."); }
            previous = key;
            Assert.Equal(expected, iterator.Value.ToArray());
            // Point reads use the same retained sequence as the iterator.
            Assert.Equal(expected, IntegrationSupport.Get(database, Key(batch, entry), new ReadOptions { Snapshot = snapshot }));
            Assert.InRange(iterator.Sequence, 1UL, iterator.SnapshotSequence);
            counts[batch]++;
            total++;
            iterator.Next();
        }

        ulong mutations = 0;
        for (int batch = 0; batch < counts.Length; batch++)
        {
            int round = rounds[batch];
            Assert.Equal(round < 0 ? 0 : round == 2 ? Entries - 5 : Entries, counts[batch]);
            mutations += (ulong)((round + 1) * Entries);
            if (round == 2)
            {
                for (int entry = 1; entry < 6; entry++)
                {
                    Assert.Null(IntegrationSupport.Get(database, Key(batch, entry), new ReadOptions { Snapshot = snapshot }));
                }
            }
        }
        Assert.True(mutations == iterator.SnapshotSequence,
            $"Seed {seed}: snapshot {iterator.SnapshotSequence} accounts for {mutations} mutations.");
        iterator.SeekToLast();
        ulong reverse = 0;
        previous = null;
        while (iterator.IsValid)
        {
            byte[] key = iterator.Key.ToArray();
            if (previous is not null) { Assert.True(previous.AsSpan().SequenceCompareTo(key) > 0, $"Seed {seed}: reverse order."); }
            previous = key;
            reverse++;
            iterator.Prev();
        }
        Assert.Equal(total, reverse);
    }

    private static byte[] Key(int batch, int entry) => [(byte)batch, (byte)entry];

    private static byte[] Value(int seed, int batch, int entry, int round)
    {
        byte[] value = new byte[entry == 0 && batch % 12 == 0 ? 70000 : 7];
        new Random(seed ^ (batch * Entries + entry) ^ (round << 20)).NextBytes(value);
        if (entry == 0) { value[0] = (byte)round; }
        return value;
    }
}
