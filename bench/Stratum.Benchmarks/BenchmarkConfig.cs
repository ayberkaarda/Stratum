using BenchmarkDotNet.Columns;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Diagnosers;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Reports;
using BenchmarkDotNet.Running;
using BenchmarkDotNet.Toolchains.InProcess.Emit;

namespace Stratum.Benchmarks;

/// <summary>Builds the BenchmarkDotNet configurations: the full baseline run and the quick smoke run.</summary>
internal static class BenchmarkConfig
{
    /// <summary>
    /// Creates the baseline configuration: 2 warmup and 10 measured iterations. The in-process toolchain is used
    /// because the out-of-process project generator of this BenchmarkDotNet version does not recognize the net11.0
    /// runtime moniker.
    /// </summary>
    /// <returns>The configuration.</returns>
    public static IConfig CreateFull() => Create(
        Job.Default.WithToolchain(InProcessEmitToolchain.Instance).WithLaunchCount(1).WithWarmupCount(2)
            .WithIterationCount(10));

    /// <summary>Creates the smoke configuration: in-process, one warmup and two measured iterations.</summary>
    /// <param name="artifactsPath">The directory that receives the BenchmarkDotNet artifacts.</param>
    /// <returns>The configuration.</returns>
    public static IConfig CreateSmoke(string artifactsPath) => Create(
        Job.Default.WithToolchain(InProcessEmitToolchain.Instance).WithLaunchCount(1).WithWarmupCount(1)
            .WithIterationCount(2))
        .WithArtifactsPath(artifactsPath);

    // Each invocation is one whole workload (Count operations), so the per-operation columns are derived from Count.
    // One invocation per iteration is required because the fill workloads set up a fresh database per iteration.
    private static ManualConfig Create(Job job) => ManualConfig.Create(DefaultConfig.Instance)
        .AddJob(job.WithInvocationCount(1).WithUnrollFactor(1).WithEvaluateOverhead(false))
        .AddDiagnoser(MemoryDiagnoser.Default)
        .HideColumns("Gen0", "Gen1", "Gen2")
        .AddColumn(new OperationsPerSecondColumn(), new AllocatedPerOperationColumn(), new Gen0PerThousandColumn())
        .WithOptions(ConfigOptions.DisableOptimizationsValidator);

    private static int ReadCount(BenchmarkCase benchmarkCase) =>
        (int)benchmarkCase.Parameters["Count"];

    /// <summary>Operations per second: the entry count divided by the mean invocation time.</summary>
    private sealed class OperationsPerSecondColumn : IColumn
    {
        public string Id => nameof(OperationsPerSecondColumn);

        public string ColumnName => "Ops/s";

        public bool AlwaysShow => true;

        public ColumnCategory Category => ColumnCategory.Custom;

        public int PriorityInCategory => 0;

        public bool IsNumeric => true;

        public UnitType UnitType => UnitType.Dimensionless;

        public string Legend => "Entries per invocation divided by the mean invocation time";

        public bool IsDefault(Summary summary, BenchmarkCase benchmarkCase) => false;

        public bool IsAvailable(Summary summary) => true;

        public string GetValue(Summary summary, BenchmarkCase benchmarkCase) => GetValue(summary, benchmarkCase, SummaryStyle.Default);

        public string GetValue(Summary summary, BenchmarkCase benchmarkCase, SummaryStyle style)
        {
            BenchmarkReport? report = summary[benchmarkCase];
            if (report?.ResultStatistics is null)
            {
                return "NA";
            }

            double seconds = report.ResultStatistics.Mean / 1e9;
            return (ReadCount(benchmarkCase) / seconds).ToString("N0", System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    /// <summary>Allocated bytes per operation: the invocation allocation divided by the entry count.</summary>
    private sealed class AllocatedPerOperationColumn : IColumn
    {
        public string Id => nameof(AllocatedPerOperationColumn);

        public string ColumnName => "Alloc B/op";

        public bool AlwaysShow => true;

        public ColumnCategory Category => ColumnCategory.Custom;

        public int PriorityInCategory => 1;

        public bool IsNumeric => true;

        public UnitType UnitType => UnitType.Size;

        public string Legend => "Allocated bytes per invocation divided by the entry count";

        public bool IsDefault(Summary summary, BenchmarkCase benchmarkCase) => false;

        public bool IsAvailable(Summary summary) => true;

        public string GetValue(Summary summary, BenchmarkCase benchmarkCase) => GetValue(summary, benchmarkCase, SummaryStyle.Default);

        public string GetValue(Summary summary, BenchmarkCase benchmarkCase, SummaryStyle style)
        {
            BenchmarkReport? report = summary[benchmarkCase];
            if (report is null || report.GcStats.GetBytesAllocatedPerOperation(benchmarkCase) is not { } bytes)
            {
                return "NA";
            }

            return ((double)bytes / ReadCount(benchmarkCase)).ToString("N1", System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    /// <summary>Gen-0 collections per 1000 entries: collections of the measured invocations divided by the entries.</summary>
    private sealed class Gen0PerThousandColumn : IColumn
    {
        public string Id => nameof(Gen0PerThousandColumn);

        public string ColumnName => "Gen0/1k ops";

        public bool AlwaysShow => true;

        public ColumnCategory Category => ColumnCategory.Custom;

        public int PriorityInCategory => 2;

        public bool IsNumeric => true;

        public UnitType UnitType => UnitType.Dimensionless;

        public string Legend => "Gen0 collections per 1000 entries (the BenchmarkDotNet Gen0 column counts per 1000 invocations)";

        public bool IsDefault(Summary summary, BenchmarkCase benchmarkCase) => false;

        public bool IsAvailable(Summary summary) => true;

        public string GetValue(Summary summary, BenchmarkCase benchmarkCase) => GetValue(summary, benchmarkCase, SummaryStyle.Default);

        public string GetValue(Summary summary, BenchmarkCase benchmarkCase, SummaryStyle style)
        {
            BenchmarkReport? report = summary[benchmarkCase];
            if (report is null || report.GcStats.TotalOperations <= 0)
            {
                return "NA";
            }

            double entries = (double)report.GcStats.TotalOperations * ReadCount(benchmarkCase);
            return (report.GcStats.Gen0Collections * 1000.0 / entries).ToString("0.000", System.Globalization.CultureInfo.InvariantCulture);
        }
    }
}
