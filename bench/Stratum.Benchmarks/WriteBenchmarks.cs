using BenchmarkDotNet.Attributes;

namespace Stratum.Benchmarks;

/// <summary>Writes the keys in ascending order into an empty database; the log is not synced per write.</summary>
public class FillSequentialBenchmarks : FillBenchmarkBase
{
    /// <inheritdoc />
    protected override int DefaultEntryCount => BenchmarkSettings.DefaultCount;

    /// <inheritdoc />
    protected override SyncMode SyncModeUnderTest => SyncMode.None;

    /// <inheritdoc />
    protected override string Workload => "fill-sequential";

    /// <summary>Writes every entry once, in key order.</summary>
    /// <returns>A task that completes when every write is acknowledged.</returns>
    [Benchmark]
    public async Task FillSequential()
    {
        for (int i = 0; i < Data.Count; i++)
        {
            await Db.PutAsync(Data.Key(i), Data.Value(i)).ConfigureAwait(false);
        }
    }
}

/// <summary>Writes the keys in ascending order and syncs the log before every acknowledgment.</summary>
public class FillSequentialSyncedBenchmarks : FillBenchmarkBase
{
    /// <inheritdoc />
    protected override int DefaultEntryCount => BenchmarkSettings.DefaultDurableCount;

    /// <inheritdoc />
    protected override SyncMode SyncModeUnderTest => SyncMode.Always;

    /// <inheritdoc />
    protected override string Workload => "fill-sequential-synced";

    /// <summary>Writes every entry once, in key order, with a log sync per write.</summary>
    /// <returns>A task that completes when every write is acknowledged.</returns>
    [Benchmark]
    public async Task FillSequentialSynced()
    {
        for (int i = 0; i < Data.Count; i++)
        {
            await Db.PutAsync(Data.Key(i), Data.Value(i)).ConfigureAwait(false);
        }
    }
}

/// <summary>Writes the keys in a seeded random order into an empty database; the log is not synced per write.</summary>
public class FillRandomBenchmarks : FillBenchmarkBase
{
    /// <inheritdoc />
    protected override int DefaultEntryCount => BenchmarkSettings.DefaultCount;

    /// <inheritdoc />
    protected override SyncMode SyncModeUnderTest => SyncMode.None;

    /// <inheritdoc />
    protected override string Workload => "fill-random";

    /// <summary>Writes every entry once, in a seeded random key order.</summary>
    /// <returns>A task that completes when every write is acknowledged.</returns>
    [Benchmark]
    public async Task FillRandom()
    {
        int[] order = Data.Shuffled;
        for (int i = 0; i < order.Length; i++)
        {
            int index = order[i];
            await Db.PutAsync(Data.Key(index), Data.Value(index)).ConfigureAwait(false);
        }
    }
}

/// <summary>
/// Replaces every existing key, in a seeded random order, with a different value. The database is filled and
/// compacted in the iteration setup, so the overwrites shadow data that already lives in tables.
/// </summary>
public class OverwriteBenchmarks : FillBenchmarkBase
{
    /// <inheritdoc />
    protected override int DefaultEntryCount => BenchmarkSettings.DefaultCount;

    /// <inheritdoc />
    protected override SyncMode SyncModeUnderTest => SyncMode.None;

    /// <inheritdoc />
    protected override string Workload => "overwrite";

    /// <summary>Replaces every entry once, in a seeded random key order.</summary>
    /// <returns>A task that completes when every write is acknowledged.</returns>
    [Benchmark]
    public async Task Overwrite()
    {
        int[] order = Data.Shuffled;
        for (int i = 0; i < order.Length; i++)
        {
            int index = order[i];
            int valueIndex = index + 1 == Data.Count ? 0 : index + 1;
            await Db.PutAsync(Data.Key(index), Data.Value(valueIndex)).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    protected override async Task PrepareAsync(BenchmarkDatabase database)
    {
        await database.LoadAsync(Data).ConfigureAwait(false);
        await database.SettleAsync().ConfigureAwait(false);
    }
}
