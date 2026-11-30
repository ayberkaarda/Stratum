using System.Globalization;
using Stratum.Engine.IO;

namespace Stratum.Engine.IntegrationTests;

public sealed class ModelTests(ITestOutputHelper output)
{
    // Add reproduced seeds here; CI seeds are listed separately.
    public static IReadOnlyList<int> RegressionSeeds => [];

    [Theory(Timeout = 45000)]
    [InlineData(17)]
    [InlineData(104729)]
    [InlineData(8675309)]
    public Task Seed_matches_reference_model(int seed) => RunAsync(seed).WaitAsync(TestContext.Current.CancellationToken);

    [Fact(Timeout = 45000)]
    public async Task Regression_seeds_match_reference_model()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        foreach (int seed in RegressionSeeds) { await RunAsync(seed); }
    }

    private async Task RunAsync(int seed)
    {
        output.WriteLine($"Seed: {seed}");
        await IntegrationSupport.AssertVersionHistoryAsync(seed);
        await IntegrationSupport.AssertObsoleteWalAsync(seed);
        int operations = ReadRunCount();
        output.WriteLine($"Operation count: {operations}");
        var random = new Random(seed);
        var fileSystem = new InMemoryFileSystem();
        string path = IntegrationSupport.MemoryPath("model-" + seed.ToString(CultureInfo.InvariantCulture));
        SortedDictionary<byte[], byte[]> model = IntegrationSupport.NewModel();
        StratumOptions options = IntegrationSupport.SmallOptions();
        StratumDb database = await StratumDb.OpenAsync(path, options, fileSystem.CreateCrashSession(), 512, ct: TestContext.Current.CancellationToken);
        var snapshots = new List<(Snapshot Handle, SortedDictionary<byte[], byte[]> Model)>();
        ulong sequence = 0;
        int step = -1;
        try
        {
            for (int index = 0; index < 3; index++)
            {
                byte[] key = [(byte)index, 0];
                byte[] value = Value(random);
                await database.PutAsync(key, value, ct: TestContext.Current.CancellationToken);
                model[key] = value;
                sequence++;
                snapshots.Add((database.AcquireSnapshot(), new SortedDictionary<byte[], byte[]>(model, ByteArrayComparer.Instance)));
            }
            await database.CompactRangeAsync(null, null, ct: TestContext.Current.CancellationToken);
            foreach ((Snapshot Handle, SortedDictionary<byte[], byte[]> Model) retained in snapshots) { CheckIterator(database, retained.Model, random, retained.Handle); }

            for (step = 0; step < operations; step++)
            {
                byte[] key = Key(random);
                switch (random.Next(15))
                {
                    case 0:
                    case 1:
                        byte[] value = Value(random);
                        await database.PutAsync(key, value, new WriteOptions { SyncMode = (SyncMode)random.Next(3) }, ct: TestContext.Current.CancellationToken);
                        model[key] = value;
                        sequence++;
                        break;
                    case 2:
                        await database.DeleteAsync(key, new WriteOptions { SyncMode = (SyncMode)random.Next(3) }, ct: TestContext.Current.CancellationToken);
                        model.Remove(key);
                        sequence++;
                        break;
                    case 3:
                        using (var batch = new WriteBatch())
                        {
                            var changes = new List<(byte[] Key, byte[]? Value)>();
                            int count = random.Next(7);
                            for (int i = 0; i < count; i++)
                            {
                                byte[] batchKey = i % 2 == 0 ? key : Key(random);
                                byte[]? batchValue = random.Next(3) == 0 ? null : Value(random);
                                if (batchValue is null) { batch.Delete(batchKey); }
                                else { batch.Put(batchKey, batchValue); }
                                changes.Add((batchKey, batchValue));
                            }

                            await database.WriteAsync(batch, new WriteOptions { SyncMode = (SyncMode)random.Next(3) }, ct: TestContext.Current.CancellationToken);
                            foreach ((byte[] changedKey, byte[]? changedValue) in changes)
                            {
                                if (changedValue is null) { model.Remove(changedKey); }
                                else { model[changedKey] = changedValue; }
                            }

                            sequence += (ulong)count;
                        }

                        break;
                    case 4:
                        Assert.Equal(model.TryGetValue(key, out byte[]? expected) ? expected : null,
                            IntegrationSupport.Get(database, key));
                        break;
                    case 5:
                    case 6:
                    case 7:
                        CheckIterator(database, model, random);
                        break;
                    case 8:
                        await database.FlushAsync(ct: TestContext.Current.CancellationToken);
                        break;
                    case 9:
                        foreach ((Snapshot Handle, SortedDictionary<byte[], byte[]> Model) retained in snapshots)
                        {
                            CheckIterator(database, retained.Model, random, retained.Handle);
                            retained.Handle.Dispose();
                        }
                        snapshots.Clear();
                        Assert.Null(database.GetStats().OldestRetainedSequence);

                        await database.DisposeAsync();
                        database = await StratumDb.OpenAsync(path, options, fileSystem.CreateCrashSession(), 512, ct: TestContext.Current.CancellationToken);
                        IntegrationSupport.AssertState(database, model);
                        break;
                    case 10:
                        if (snapshots.Count == 3)
                        {
                            int released = random.Next(snapshots.Count);
                            snapshots[released].Handle.Dispose();
                            snapshots.RemoveAt(released);
                        }
                        snapshots.Add((database.AcquireSnapshot(), new SortedDictionary<byte[], byte[]>(model, ByteArrayComparer.Instance)));
                        break;
                    case 11:
                        foreach ((Snapshot Handle, SortedDictionary<byte[], byte[]> Model) retained in snapshots) { CheckIterator(database, retained.Model, random, retained.Handle); }
                        break;
                    case 12:
                        await database.CompactRangeAsync(null, null, ct: TestContext.Current.CancellationToken);
                        foreach ((Snapshot Handle, SortedDictionary<byte[], byte[]> Model) retained in snapshots) { CheckIterator(database, retained.Model, random, retained.Handle); }
                        break;
                    case 13:
                        byte[] end = Key(random);
                        if (key.AsSpan().SequenceCompareTo(end) > 0) { (key, end) = (end, key); }
                        await database.CompactRangeAsync(key, end, ct: TestContext.Current.CancellationToken);
                        foreach ((Snapshot Handle, SortedDictionary<byte[], byte[]> Model) retained in snapshots) { CheckIterator(database, retained.Model, random, retained.Handle); }
                        break;
                    case 14:
                        foreach ((Snapshot Handle, SortedDictionary<byte[], byte[]> Model) retained in snapshots)
                        {
                            CheckIterator(database, retained.Model, random, retained.Handle);
                            retained.Handle.Dispose();
                        }
                        snapshots.Clear();
                        Assert.Null(database.GetStats().OldestRetainedSequence);

                        await database.DisposeAsync();
                        database = await StratumDb.OpenAsync(path, options with { ReadOnly = true },
                            fileSystem.CreateCrashSession(), ct: TestContext.Current.CancellationToken);
                        IntegrationSupport.AssertState(database, model);
                        CheckIterator(database, model, random);
                        Assert.Equal(sequence, database.VisibleSequence);
                        await database.DisposeAsync();
                        database = await StratumDb.OpenAsync(path, options, fileSystem.CreateCrashSession(), 512,
                            ct: TestContext.Current.CancellationToken);
                        break;
                }

                Assert.Equal(sequence, database.VisibleSequence);
                if (step % 23 == 0) { IntegrationSupport.AssertState(database, model); }
            }

            IntegrationSupport.AssertState(database, model);
            foreach ((Snapshot Handle, SortedDictionary<byte[], byte[]> Model) retained in snapshots)
            {
                CheckIterator(database, retained.Model, random, retained.Handle);
                retained.Handle.Dispose();
            }
            snapshots.Clear();
            await IntegrationSupport.AssertCollectedAsync(database, fileSystem, path);
            Assert.Contains(database.DescribeCurrentVersion().Files, file => file.Level > 0);
            await database.DisposeAsync();
            database = await StratumDb.OpenAsync(path, options, fileSystem.CreateCrashSession(), ct: TestContext.Current.CancellationToken);
            IntegrationSupport.AssertState(database, model);
            Assert.Equal(sequence, database.VisibleSequence);
        }
        catch (Exception error)
        {
            throw new InvalidOperationException($"Seed {seed}, step {step}, run count {operations}.", error);
        }
        finally
        {
            foreach ((Snapshot Handle, SortedDictionary<byte[], byte[]> Model) retained in snapshots) { retained.Handle.Dispose(); }
            await database.DisposeAsync();
        }
    }

    private static int ReadRunCount()
    {
        string? value = Environment.GetEnvironmentVariable("STRATUM_MODEL_OPERATIONS");
        if (value is null) { return 180; }
        if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int count) && count > 0)
        {
            return count;
        }

        throw new InvalidOperationException("STRATUM_MODEL_OPERATIONS must be a positive integer.");
    }

    private static byte[] Key(Random random) => [(byte)random.Next(4), (byte)random.Next(16)];

    private static byte[] Value(Random random)
    {
        byte[] value = new byte[random.Next(12) == 0 ? 70000 : random.Next(6) == 0 ? 0 : random.Next(1, 48)];
        random.NextBytes(value);
        return value;
    }

    internal static void CheckIterator(StratumDb database, SortedDictionary<byte[], byte[]> model, Random random, Snapshot? snapshot = null)
    {
        var options = new ReadOptions
        {
            Snapshot = snapshot,
            LowerBound = random.Next(2) == 0 ? (ReadOnlyMemory<byte>?)null : Key(random),
            UpperBound = random.Next(2) == 0 ? (ReadOnlyMemory<byte>?)null : Key(random),
            Prefix = random.Next(2) == 0 ? (ReadOnlyMemory<byte>?)null : new byte[] { (byte)random.Next(4) },
        };
        var expected = new List<KeyValuePair<byte[], byte[]>>();
        foreach (KeyValuePair<byte[], byte[]> pair in model)
        {
            if (options.LowerBound is { } lower && pair.Key.AsSpan().SequenceCompareTo(lower.Span) < 0) { continue; }
            if (options.UpperBound is { } upper && pair.Key.AsSpan().SequenceCompareTo(upper.Span) >= 0) { continue; }
            if (options.Prefix is { } prefix && pair.Key[0] != prefix.Span[0]) { continue; }
            expected.Add(pair);
        }

        using StratumIterator iterator = database.CreateIterator(options);
        Assert.Equal(snapshot?.Sequence ?? database.VisibleSequence, iterator.SnapshotSequence);
        for (int prefixIndex = 0; prefixIndex < 4; prefixIndex++)
        {
            for (int keyIndex = 0; keyIndex < 16; keyIndex++)
            {
                byte[] key = [(byte)prefixIndex, (byte)keyIndex];
                var destination = new System.Buffers.ArrayBufferWriter<byte>();
                Assert.Equal(model.TryGetValue(key, out byte[]? expectedValue), database.TryGet(key, destination, new ReadOptions { Snapshot = snapshot }));
                if (expectedValue is not null) { Assert.Equal(expectedValue, destination.WrittenSpan.ToArray()); }
            }
        }
        iterator.SeekToFirst();
        for (int i = 0; i < expected.Count; i++)
        {
            AssertEntry(iterator, expected[i]);
            if (i > 0)
            {
                iterator.Prev();
                AssertEntry(iterator, expected[i - 1]);
                iterator.Next();
                AssertEntry(iterator, expected[i]);
            }

            iterator.Next();
        }

        Assert.False(iterator.IsValid);
        iterator.SeekToLast();
        for (int i = expected.Count - 1; i >= 0; i--)
        {
            AssertEntry(iterator, expected[i]);
            iterator.Prev();
        }

        Assert.False(iterator.IsValid);
        byte[] target = Key(random);
        iterator.Seek(target);
        int next = expected.FindIndex(pair => ByteArrayComparer.Instance.Compare(pair.Key, target) >= 0);
        if (next < 0) { Assert.False(iterator.IsValid); }
        else { AssertEntry(iterator, expected[next]); }
        iterator.SeekForPrev(target);
        int previous = expected.FindLastIndex(pair => ByteArrayComparer.Instance.Compare(pair.Key, target) <= 0);
        if (previous < 0) { Assert.False(iterator.IsValid); }
        else { AssertEntry(iterator, expected[previous]); }
    }

    private static void AssertEntry(StratumIterator iterator, KeyValuePair<byte[], byte[]> expected)
    {
        Assert.True(iterator.IsValid);
        Assert.Equal(expected.Key, iterator.Key.ToArray());
        Assert.Equal(expected.Value, iterator.Value.ToArray());
        Assert.InRange(iterator.Sequence, 1UL, iterator.SnapshotSequence);
    }
}
