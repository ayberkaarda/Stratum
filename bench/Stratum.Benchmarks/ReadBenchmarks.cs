using System.Buffers;
using BenchmarkDotNet.Attributes;

namespace Stratum.Benchmarks;

/// <summary>
/// The read workloads. One database is filled in the global setup, flushed and fully compacted, so every read is
/// served from tables (the block cache warms during the run, as in a long-lived process).
/// </summary>
[WarmupCount(6)]
[IterationCount(30)]
public class ReadBenchmarks
{
    private DataSet _data = null!;
    private BenchmarkDatabase _database = null!;

    /// <summary>Gets or sets the number of entries in the database and operations per invocation.</summary>
    [ParamsSource(nameof(Counts))]
    public int Count { get; set; }

    /// <summary>Gets or sets the sync mode used while filling; reads do not depend on it.</summary>
    [ParamsSource(nameof(Modes))]
    public SyncMode Sync { get; set; }

    /// <summary>Gets the entry counts to run.</summary>
    public static IEnumerable<int> Counts => [BenchmarkSettings.ResolveCount(BenchmarkSettings.DefaultCount)];

    /// <summary>Gets the sync modes to run.</summary>
    public static IEnumerable<SyncMode> Modes => [SyncMode.None];

    /// <summary>Fills, flushes and compacts the database.</summary>
    [GlobalSetup]
    public void FillDatabase()
    {
        _data = new DataSet(Count);
        _database = BenchmarkDatabase.CreateAsync(Sync, "read").GetAwaiter().GetResult();
        _database.FillAsync(_data, shuffled: false).GetAwaiter().GetResult();
        _database.SettleAsync().GetAwaiter().GetResult();

        // Unmeasured passes: JIT tiering and the block cache must be in their steady state before the first iteration.
        for (int pass = 0; pass < 3; pass++)
        {
            ReadRandom();
            ReadSequential();
            SeekRandom();
        }
    }

    /// <summary>Records the engine metrics and deletes the database.</summary>
    [GlobalCleanup]
    public void DeleteDatabase()
    {
        _database.RecordMetricsAsync(Count).GetAwaiter().GetResult();
        _database.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    /// <summary>Looks up every key once with a point read, in a seeded random order.</summary>
    /// <returns>The total number of value bytes read.</returns>
    [Benchmark]
    public long ReadRandom()
    {
        var destination = new ArrayBufferWriter<byte>(BenchmarkSettings.ValueBytes);
        long bytes = 0;
        int[] order = _data.Shuffled;
        for (int i = 0; i < order.Length; i++)
        {
            destination.ResetWrittenCount();
            if (!_database.Db.TryGet(_data.Key(order[i]).Span, destination))
            {
                throw new InvalidOperationException("A written key was not found.");
            }

            bytes += destination.WrittenCount;
        }

        return bytes;
    }

    /// <summary>Scans the whole database once, forward, with one iterator.</summary>
    /// <returns>The total number of key and value bytes read.</returns>
    [Benchmark]
    public long ReadSequential()
    {
        long bytes = 0;
        int entries = 0;
        using StratumIterator iterator = _database.Db.CreateIterator();
        for (iterator.SeekToFirst(); iterator.IsValid; iterator.Next())
        {
            bytes += iterator.Key.Length + iterator.Value.Length;
            entries++;
        }

        if (entries != Count)
        {
            throw new InvalidOperationException("The scan did not visit every entry.");
        }

        return bytes;
    }

    /// <summary>Seeks to every key once, in a seeded random order, and reads the entry found.</summary>
    /// <returns>The total number of key and value bytes read.</returns>
    [Benchmark]
    public long SeekRandom()
    {
        long bytes = 0;
        int[] order = _data.Shuffled;
        using StratumIterator iterator = _database.Db.CreateIterator();
        for (int i = 0; i < order.Length; i++)
        {
            iterator.Seek(_data.Key(order[i]).Span);
            if (!iterator.IsValid)
            {
                throw new InvalidOperationException("A seek to a written key found nothing.");
            }

            bytes += iterator.Key.Length + iterator.Value.Length;
        }

        return bytes;
    }
}
