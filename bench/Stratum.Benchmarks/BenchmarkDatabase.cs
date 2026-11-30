using System.Globalization;
using System.Text;

namespace Stratum.Benchmarks;

/// <summary>A database in a fresh temporary directory on the physical file system, deleted on disposal.</summary>
public sealed class BenchmarkDatabase : IAsyncDisposable
{
    private static readonly string[] ReportedMetrics =
    [
        "stratum.write.amplification",
        "stratum.read.amplification",
        "stratum.space.amplification",
        "stratum.write.user.bytes",
        "stratum.wal.bytes",
        "stratum.flush.bytes",
        "stratum.compaction.read.bytes",
        "stratum.compaction.write.bytes",
        "stratum.cache.hit.ratio",
        "stratum.bloom.useful.ratio",
    ];

    private readonly string _directory;
    private readonly string _label;

    private BenchmarkDatabase(string directory, StratumDb db, string label)
    {
        _directory = directory;
        Db = db;
        _label = label;
    }

    /// <summary>Gets the open database.</summary>
    public StratumDb Db { get; }

    /// <summary>Creates and opens a database in a new directory under the temporary path.</summary>
    /// <param name="syncMode">The write-ahead log sync mode; stated explicitly by every benchmark.</param>
    /// <param name="label">The workload label written with the metrics line.</param>
    /// <returns>The open database.</returns>
    public static async Task<BenchmarkDatabase> CreateAsync(SyncMode syncMode, string label)
    {
        string directory = Path.Combine(Path.GetTempPath(), "stratum-bench-" + Guid.NewGuid().ToString("N"));
        var options = new StratumOptions { SyncMode = syncMode };
        StratumDb db = await StratumDb.OpenAsync(directory, options).ConfigureAwait(false);
        return new BenchmarkDatabase(directory, db, label);
    }

    /// <summary>Writes every entry of <paramref name="data"/>, one acknowledged write at a time.</summary>
    /// <param name="data">The dataset.</param>
    /// <param name="shuffled">True to insert in the seeded random order.</param>
    /// <returns>A task that completes when every write is acknowledged.</returns>
    public async Task FillAsync(DataSet data, bool shuffled)
    {
        for (int i = 0; i < data.Count; i++)
        {
            int index = shuffled ? data.Shuffled[i] : i;
            await Db.PutAsync(data.Key(index), data.Value(index)).ConfigureAwait(false);
        }
    }

    /// <summary>Loads every entry in key order with batched writes; used for setup that is not measured.</summary>
    /// <param name="data">The dataset.</param>
    /// <returns>A task that completes when every batch is acknowledged.</returns>
    public async Task LoadAsync(DataSet data)
    {
        const int BatchEntries = 1000;
        using var batch = new WriteBatch();
        for (int start = 0; start < data.Count; start += BatchEntries)
        {
            batch.Clear();
            int end = Math.Min(start + BatchEntries, data.Count);
            for (int i = start; i < end; i++)
            {
                batch.Put(data.Key(i).Span, data.Value(i).Span);
            }

            await Db.WriteAsync(batch).ConfigureAwait(false);
        }
    }

    /// <summary>Flushes the MemTable and compacts the whole key range so reads hit tables.</summary>
    /// <returns>A task that completes when the compaction is done.</returns>
    public async Task SettleAsync()
    {
        await Db.FlushAsync().ConfigureAwait(false);
        await Db.CompactRangeAsync(null, null).ConfigureAwait(false);
    }

    /// <summary>Appends the engine metrics to the file named by the metrics variable, if set.</summary>
    /// <param name="count">The entry count of the run.</param>
    /// <returns>A task that completes when the line is written.</returns>
    public async Task RecordMetricsAsync(int count)
    {
        string? path = Environment.GetEnvironmentVariable(BenchmarkSettings.MetricsVariable);
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        EngineStats stats = Db.GetStats();
        var line = new StringBuilder();
        line.Append(CultureInfo.InvariantCulture, $"{_label};count={count}");
        foreach (MetricSample sample in stats.Metrics)
        {
            if (Array.IndexOf(ReportedMetrics, sample.Name) >= 0)
            {
                line.Append(CultureInfo.InvariantCulture, $";{sample.Name}={sample.Value:R}");
            }
        }

        line.Append(CultureInfo.InvariantCulture, $";files-per-level={string.Join(',', stats.Levels.Select(l => l.FileCount))}");
        line.AppendLine();
        await File.AppendAllTextAsync(path, line.ToString()).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await Db.DisposeAsync().ConfigureAwait(false);
        Directory.Delete(_directory, recursive: true);
    }
}
