using BenchmarkDotNet.Attributes;

namespace Stratum.Benchmarks;

/// <summary>
/// Base of the write workloads. Every iteration runs against a fresh database in a new temporary directory; the
/// iteration setup and cleanup are not measured. The measured region covers acknowledged writes only: the background
/// flush and compaction that follow are not waited for.
/// </summary>
public abstract class FillBenchmarkBase
{
    private DataSet _data = null!;
    private BenchmarkDatabase _database = null!;

    /// <summary>Gets or sets the number of entries written per invocation.</summary>
    [ParamsSource(nameof(Counts))]
    public int Count { get; set; }

    /// <summary>Gets or sets the write-ahead log sync mode of the database under test.</summary>
    [ParamsSource(nameof(Modes))]
    public SyncMode Sync { get; set; }

    /// <summary>Gets the entry counts to run.</summary>
    public IEnumerable<int> Counts => [BenchmarkSettings.ResolveCount(DefaultEntryCount)];

    /// <summary>Gets the sync modes to run.</summary>
    public IEnumerable<SyncMode> Modes => [SyncModeUnderTest];

    /// <summary>Gets the dataset of the current run.</summary>
    protected DataSet Data => _data;

    /// <summary>Gets the open database of the current iteration.</summary>
    protected StratumDb Db => _database.Db;

    /// <summary>Gets the entry count used when the environment does not override it.</summary>
    protected abstract int DefaultEntryCount { get; }

    /// <summary>Gets the sync mode stated by the workload.</summary>
    protected abstract SyncMode SyncModeUnderTest { get; }

    /// <summary>Gets the workload name written with the metrics line.</summary>
    protected abstract string Workload { get; }

    /// <summary>Builds the dataset once per parameter combination.</summary>
    [GlobalSetup]
    public void BuildDataSet() => _data = new DataSet(Count);

    /// <summary>Creates the database of the next iteration.</summary>
    [IterationSetup]
    public void CreateDatabase()
    {
        _database = BenchmarkDatabase.CreateAsync(Sync, Workload).GetAwaiter().GetResult();
        PrepareAsync(_database).GetAwaiter().GetResult();
    }

    /// <summary>Records the engine metrics and deletes the database of the finished iteration.</summary>
    [IterationCleanup]
    public void DeleteDatabase()
    {
        FinishAsync().GetAwaiter().GetResult();
    }

    /// <summary>Prepares the database before the measured region; the default does nothing.</summary>
    /// <param name="database">The fresh database.</param>
    /// <returns>A task that completes when the database is ready.</returns>
    protected virtual Task PrepareAsync(BenchmarkDatabase database) => Task.CompletedTask;

    private async Task FinishAsync()
    {
        await _database.Db.FlushAsync().ConfigureAwait(false);
        await _database.RecordMetricsAsync(Count).ConfigureAwait(false);
        await _database.DisposeAsync().ConfigureAwait(false);
    }
}
