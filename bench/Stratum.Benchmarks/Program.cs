using BenchmarkDotNet.Reports;
using BenchmarkDotNet.Running;

namespace Stratum.Benchmarks;

/// <summary>
/// Entry point. Without arguments of its own it behaves like the BenchmarkDotNet switcher (use <c>--filter</c>,
/// <c>--list</c>, ...). <c>--smoke</c> runs every workload in-process with a tiny dataset and a short job and exits
/// non-zero when a benchmark fails. <c>--alloc-profile</c> runs one fill and one seek workload and attributes their
/// allocations to types (see <see cref="AllocationProfile"/>).
/// </summary>
internal static class Program
{
    private const string SmokeFlag = "--smoke";
    private const int SmokeCount = 2_000;

    private static int Main(string[] args)
    {
        if (args.Contains(AllocationProfile.Flag, StringComparer.Ordinal))
        {
            return AllocationProfile.Run();
        }

        var switcher = BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly);
        if (!args.Contains(SmokeFlag, StringComparer.Ordinal))
        {
            switcher.Run(args, BenchmarkConfig.CreateFull());
            return 0;
        }

        if (Environment.GetEnvironmentVariable(BenchmarkSettings.CountVariable) is null)
        {
            Environment.SetEnvironmentVariable(
                BenchmarkSettings.CountVariable, SmokeCount.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        string[] forwarded = args.Where(a => !string.Equals(a, SmokeFlag, StringComparison.Ordinal)).ToArray();
        if (!forwarded.Any(a => a is "--filter" or "-f" or "--list" or "-l"))
        {
            forwarded = [.. forwarded, "--filter", "*"];
        }

        string artifacts = Path.Combine(Path.GetTempPath(), "stratum-bench-smoke-" + Guid.NewGuid().ToString("N"));
        try
        {
            IEnumerable<Summary> summaries = switcher.Run(forwarded, BenchmarkConfig.CreateSmoke(artifacts));
            return summaries.Any() && summaries.All(s => !s.HasCriticalValidationErrors && s.Reports.All(r => r.Success))
                ? 0
                : 1;
        }
        finally
        {
            if (Directory.Exists(artifacts))
            {
                Directory.Delete(artifacts, recursive: true);
            }
        }
    }
}
