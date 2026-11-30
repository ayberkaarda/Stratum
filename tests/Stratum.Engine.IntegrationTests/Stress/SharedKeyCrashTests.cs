using System.Buffers.Binary;
using Stratum.Engine.IO;
using Stratum.Engine.Primitives;
using Stratum.Engine.Wal;
using Stratum.Engine.Write;

namespace Stratum.Engine.IntegrationTests.Stress;

public sealed class SharedKeyCrashTests(ITestOutputHelper output)
{
    [Fact(Timeout = 45000)]
    public async Task Shared_keys_and_pipelined_puts_match_last_wal_entry_after_abrupt_crash()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        var storage = new InMemoryFileSystem();
        string path = IntegrationSupport.MemoryPath("shared-wal-order");
        StratumOptions options = IntegrationSupport.Options(SyncMode.Always) with { MemTableBytes = 16 * 1024 * 1024 };
        StratumDb database = await StratumDb.OpenAsync(path, options, storage.CreateCrashSession(), ct: token);
        using var resume = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource[] ready = Enumerable.Range(0, 8)
            .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var nextRound = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writers = new List<Task>();
        int groups = 0;
        int joined = 0;
        database.Writer!.StageHook = stage =>
        {
            if (stage == WriteQueueStage.JoinGroup) { Interlocked.Increment(ref joined); }
            if (stage == WriteQueueStage.ComposeGroup && Interlocked.Increment(ref groups) == 1)
            {
                entered.SetResult();
                resume.Wait(token);
            }
        };
        try
        {
            Task first = WriteAsync(0);
            writers.Add(first);
            await entered.Task.WaitAsync(token);
            Task[] others = Enumerable.Range(1, 7).Select(WriteAsync).ToArray();
            writers.AddRange(others);
            resume.Set();
            await Task.WhenAll(ready.Select(signal => signal.Task)).WaitAsync(token);
            Assert.True(joined >= 6, "The contended workload must contain a multi-writer group.");
            AssertWalState(database, storage, path);
            nextRound.SetResult();
            await Task.WhenAll(writers).WaitAsync(token);
            AssertWalState(database, storage, path);

            // A single caller submits multiple writes before awaiting any of them.
            Task[] pipeline = Enumerable.Range(0, 64).Select(index =>
                database.PutAsync(new byte[] { 16 }, new byte[] { (byte)index }, ct: token).AsTask()).ToArray();
            await Task.WhenAll(pipeline).WaitAsync(token);
            Assert.Equal(new byte[] { 63 }, IntegrationSupport.Get(database, [16]));
            SortedDictionary<byte[], byte[]> expected = AssertWalState(database, storage, path);
            Assert.Null(database.GetStats().OldestRetainedSequence);
            storage.Crash();
            await WalCrashTests.DisposeAfterCrashAsync(database);
            await using StratumDb recovered = await StratumDb.OpenAsync(path, options with { ReadOnly = true },
                storage.CreateCrashSession(), ct: token);
            IntegrationSupport.AssertState(recovered, expected);
            Assert.Null(recovered.GetStats().OldestRetainedSequence);
        }
        finally
        {
            resume.Set();
            nextRound.TrySetResult();
            await Task.WhenAll(writers).WaitAsync(token);
            await WalCrashTests.DisposeAfterCrashAsync(database);
        }

        async Task WriteAsync(int writer)
        {
            for (int round = 0; round < 48; round++)
            {
                using var batch = new WriteBatch();
                for (byte key = 0; key < 4; key++) { batch.Put([key], [(byte)writer, (byte)round]); }
                await database.WriteAsync(batch, new WriteOptions { SyncMode = SyncMode.Always }, token);
                if (round == 0)
                {
                    ready[writer].SetResult();
                    await nextRound.Task.WaitAsync(token);
                }
            }
        }
    }

    [Fact(Timeout = 45000)]
    public async Task Crash_during_seeded_traffic_preserves_every_always_acknowledged_atomic_round()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        int seed = int.TryParse(Environment.GetEnvironmentVariable("STRATUM_STRESS_SEED"), out int configured) ? configured : 4242;
        output.WriteLine($"Traffic crash seed: {seed}");
        var random = new Random(seed);
        int checkpoint = random.Next(16, 33);
        int crashWrite = random.Next(3, 12);
        var storage = new InMemoryFileSystem();
        string path = IntegrationSupport.MemoryPath("traffic-crash");
        StratumOptions options = IntegrationSupport.SmallOptions();
        StratumDb database = await StratumDb.OpenAsync(path, options, storage.CreateCrashSession(), ct: token);
        int[] acknowledged = [-1, -1, -1, -1];
        TaskCompletionSource[] ready = Enumerable.Range(0, 4).Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task[] writers = Enumerable.Range(0, 4).Select(WriteAsync).ToArray();
        try
        {
            await Task.WhenAll(ready.Select(signal => signal.Task)).WaitAsync(token);
            storage.InjectFault(FileSystemOperation.Write, crashWrite, crash: true,
                pathPredicate: name => name.EndsWith(".log", StringComparison.Ordinal));
            resume.SetResult();
            await Task.WhenAll(writers).WaitAsync(token);
            await WalCrashTests.DisposeAfterCrashAsync(database);
            await using StratumDb recovered = await StratumDb.OpenAsync(path, options with { ReadOnly = true },
                storage.CreateCrashSession(), ct: token);
            for (byte writer = 0; writer < 4; writer++)
            {
                byte[] marker = Assert.IsType<byte[]>(IntegrationSupport.Get(recovered, [writer, 0]));
                int round = BinaryPrimitives.ReadInt32LittleEndian(marker);
                Assert.True(round >= acknowledged[writer], $"Seed {seed}: writer {writer} lost acknowledged round {acknowledged[writer]} at crash write {crashWrite}.");
                for (byte key = 0; key < 8; key++)
                {
                    Assert.Equal(TrafficValue(seed, writer, key, round), IntegrationSupport.Get(recovered, [writer, key]));
                }
            }
        }
        finally
        {
            resume.TrySetResult();
            await Task.WhenAll(writers).WaitAsync(token);
            await WalCrashTests.DisposeAfterCrashAsync(database);
        }

        async Task WriteAsync(int writer)
        {
            var choices = new Random(seed ^ writer);
            try
            {
                for (int round = 0; ; round++)
                {
                    if (round == checkpoint)
                    {
                        ready[writer].SetResult();
                        await resume.Task.WaitAsync(token);
                    }
                    using var batch = new WriteBatch();
                    for (byte key = 0; key < 8; key++) { batch.Put([(byte)writer, key], TrafficValue(seed, writer, key, round)); }
                    SyncMode mode = round == checkpoint - 1 ? SyncMode.Always : (SyncMode)choices.Next(3);
                    await database.WriteAsync(batch, new WriteOptions { SyncMode = mode }, token);
                    if (mode == SyncMode.Always) { Volatile.Write(ref acknowledged[writer], round); }
                    await Task.Yield();
                }
            }
            catch (Exception error) when (WalCrashTests.ContainsCrash(error))
            {
                Assert.True(ready[writer].Task.IsCompleted, "Traffic failed before the crash was armed.");
            }
        }
    }

    private static byte[] TrafficValue(int seed, int writer, int key, int round)
    {
        byte[] value = new byte[100];
        new Random(unchecked(seed ^ writer * 397 ^ round * 7919 ^ key * 104729)).NextBytes(value);
        BinaryPrimitives.WriteInt32LittleEndian(value, round);
        return value;
    }

    private static SortedDictionary<byte[], byte[]> AssertWalState(StratumDb database, InMemoryFileSystem storage, string path)
    {
        SortedDictionary<byte[], byte[]> expected = IntegrationSupport.NewModel();
        var sequences = new SortedDictionary<byte[], ulong>(ByteArrayComparer.Instance);
        ulong last = 0;
        foreach (string name in storage.ListFiles(path).Where(name => name.EndsWith(".log", StringComparison.Ordinal)).Order(StringComparer.Ordinal))
        {
            using IRandomAccessFile file = storage.OpenFile(Path.Combine(path, name));
            using var log = new LogReader(file, Path.GetFileName(name));
            while (log.ReadRecord(out ReadOnlySpan<byte> record) == LogReadResult.Record)
            {
                var reader = new WriteBatchReader(record);
                Assert.Equal(last + 1, reader.FirstSequence);
                while (reader.TryReadNext(out EntryType type, out ReadOnlySpan<byte> key, out ReadOnlySpan<byte> value))
                {
                    last++;
                    Assert.Equal(EntryType.Put, type);
                    expected[key.ToArray()] = value.ToArray();
                    sequences[key.ToArray()] = last;
                }
                Assert.Equal(WriteBatchStatus.Valid, reader.Status);
            }
            Assert.Null(log.DefectReason);
        }
        Assert.Equal(last, database.GetStats().VisibleSequence);
        using (Snapshot snapshot = database.AcquireSnapshot())
        using (StratumIterator iterator = database.CreateIterator(new ReadOptions { Snapshot = snapshot }))
        {
            for (iterator.SeekToFirst(); iterator.IsValid; iterator.Next())
            {
                Assert.Equal(sequences[iterator.Key.ToArray()], iterator.Sequence);
            }
        }
        IntegrationSupport.AssertState(database, expected);
        return expected;
    }
}
