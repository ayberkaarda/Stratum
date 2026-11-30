using Stratum.Engine.IO;
using Stratum.Engine.Write;

namespace Stratum.Engine.IntegrationTests;

public sealed class ConcurrentModelTests(ITestOutputHelper output)
{
    private const int Writers = 4;
    private const int Batches = 24;
    private const int Entries = 16;

    [Theory]
    [InlineData(17)]
    [InlineData(104729)]
    [InlineData(8675309)]
    public async Task Concurrent_batches_and_readers_match_snapshot_model(int seed)
    {
        output.WriteLine($"Concurrent model seed: {seed}; writers: {Writers}; batches per writer: {Batches}; entries: {Entries}");
        var fileSystem = new InMemoryFileSystem();
        await using StratumDb database = await StratumDb.OpenAsync(IntegrationSupport.MemoryPath("concurrent-" + seed),
            IntegrationSupport.Options(), fileSystem, ct: TestContext.Current.CancellationToken);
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
                    using StratumIterator iterator = database.CreateIterator();
                    Assert.True(iterator.SnapshotSequence >= visible, $"Seed {seed}: sequence regressed.");
                    CheckSnapshot(database, iterator, seed);
                    Interlocked.Increment(ref reads);
                    Thread.Yield();
                } while (Volatile.Read(ref finished) < Writers);
            }, TestContext.Current.CancellationToken));
        }

        // Check every apply boundary as well as reads racing with the actual insertion loop.
        database.Writer!.StageHook = stage =>
        {
            if (stage != WriteQueueStage.Apply) { return; }
            using StratumIterator iterator = database.CreateIterator();
            CheckSnapshot(database, iterator, seed);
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
                    var pending = new List<Task>();
                    var batches = new List<WriteBatch>();
                    try
                    {
                        for (int batchId = identity * Batches; batchId < (identity + 1) * Batches; batchId++)
                        {
                            var batch = new WriteBatch();
                            batches.Add(batch);
                            for (int entry = 0; entry < Entries; entry++)
                            {
                                batch.Put(Key(batchId, entry), Value(seed, batchId, entry));
                            }

                            pending.Add(database.WriteAsync(batch, new WriteOptions { SyncMode = (SyncMode)random.Next(3) },
                                TestContext.Current.CancellationToken).AsTask());
                        }

                        await Task.WhenAll(pending);
                    }
                    finally
                    {
                        foreach (WriteBatch batch in batches) { batch.Dispose(); }
                    }
                }
                finally { Interlocked.Increment(ref finished); }
            }, TestContext.Current.CancellationToken));
        }

        start.Set();
        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        Assert.True(reads > 0);
        Assert.Equal((ulong)(Writers * Batches * Entries), database.VisibleSequence);
        using StratumIterator final = database.CreateIterator();
        CheckSnapshot(database, final, seed);
        // Retain a populated iterator across a later atomic write, then repeat both directions.
        database.Writer.StageHook = null;
        using (var later = new WriteBatch())
        {
            for (int entry = 0; entry < Entries; entry++) { later.Put([0xfe, (byte)entry], [(byte)entry]); }
            await database.WriteAsync(later, ct: TestContext.Current.CancellationToken);
        }

        CheckSnapshot(database, final, seed);
        before.SeekToFirst();
        Assert.Equal(0UL, before.SnapshotSequence);
        Assert.False(before.IsValid);
        output.WriteLine($"Seed {seed}: {reads} concurrent snapshot checks.");
    }

    private static void CheckSnapshot(StratumDb database, StratumIterator iterator, int seed)
    {
        int[] counts = new int[Writers * Batches];
        ulong total = 0;
        iterator.SeekToFirst();
        while (iterator.IsValid)
        {
            int batch = iterator.Key[0];
            int entry = iterator.Key[1];
            Assert.InRange(batch, 0, counts.Length - 1);
            Assert.InRange(entry, 0, Entries - 1);
            byte[] expected = Value(seed, batch, entry);
            Assert.Equal(expected, iterator.Value.ToArray());
            // Keys are inserted once: a later point read must retain every snapshot entry.
            Assert.Equal(expected, IntegrationSupport.Get(database, Key(batch, entry)));
            Assert.InRange(iterator.Sequence, 1UL, iterator.SnapshotSequence);
            counts[batch]++;
            total++;
            iterator.Next();
        }

        Assert.True(total == iterator.SnapshotSequence,
            $"Seed {seed}: snapshot {iterator.SnapshotSequence} contains {total} entries.");
        foreach (int count in counts) { Assert.True(count is 0 or Entries, $"Seed {seed}: partial batch has {count} entries."); }
        iterator.SeekToLast();
        ulong reverse = 0;
        while (iterator.IsValid) { reverse++; iterator.Prev(); }
        Assert.Equal(total, reverse);
    }

    private static byte[] Key(int batch, int entry) => [(byte)batch, (byte)entry];

    private static byte[] Value(int seed, int batch, int entry)
    {
        byte[] value = new byte[entry == 0 && batch % 12 == 0 ? 70000 : 7];
        new Random(seed ^ (batch * Entries + entry)).NextBytes(value);
        return value;
    }
}
