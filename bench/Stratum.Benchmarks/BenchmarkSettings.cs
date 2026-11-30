using System.Globalization;

namespace Stratum.Benchmarks;

/// <summary>Fixed parameters shared by every benchmark: key and value shape, seed and dataset sizes.</summary>
internal static class BenchmarkSettings
{
    /// <summary>The environment variable that overrides every dataset size (used by the smoke run).</summary>
    internal const string CountVariable = "STRATUM_BENCH_COUNT";

    /// <summary>The environment variable naming a file that receives one line of engine metrics per database.</summary>
    internal const string MetricsVariable = "STRATUM_BENCH_METRICS";

    /// <summary>The key length in bytes.</summary>
    internal const int KeyBytes = 16;

    /// <summary>The value length in bytes.</summary>
    internal const int ValueBytes = 100;

    /// <summary>The seed of every random sequence, so runs are reproducible.</summary>
    internal const int Seed = 20240611;

    /// <summary>The default entry count of workloads that do not sync the log on every write.</summary>
    internal const int DefaultCount = 100_000;

    /// <summary>The default entry count of workloads that sync the log on every write.</summary>
    internal const int DefaultDurableCount = 5_000;

    /// <summary>Returns the entry count, honoring the environment override.</summary>
    /// <param name="fallback">The count used when no override is set.</param>
    /// <returns>The entry count.</returns>
    internal static int ResolveCount(int fallback)
    {
        string? text = Environment.GetEnvironmentVariable(CountVariable);
        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int value) && value > 0
            ? value
            : fallback;
    }
}
