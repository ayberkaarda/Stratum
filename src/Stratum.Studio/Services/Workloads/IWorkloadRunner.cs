using System.Text.Json;

namespace Stratum.Studio.Services.Workloads;

internal enum WorkloadKind { FillSequential, FillRandom, ReadRandom, ReadSequential, Overwrite, Mixed }
internal enum SizeDistributionKind { Fixed, Uniform, Zipf }
internal sealed record SizeDistribution(SizeDistributionKind Kind, int Minimum, int Maximum, double ZipfExponent = 0.99)
{ public static SizeDistribution Fixed(int bytes) => new(SizeDistributionKind.Fixed, bytes, bytes); }
internal sealed record WorkloadSpec(WorkloadKind Kind, int ReadPercent, SizeDistribution KeySize, SizeDistribution ValueSize,
    long KeySpace, int Workers, TimeSpan Duration, SyncMode Sync, int Seed);
internal enum WorkloadRunState { Idle, Running, Draining, Succeeded, Canceled, Failed }
internal sealed record LatencySummary(double P50Seconds, double P99Seconds, double P999Seconds, long Count);
internal sealed record WorkloadProgress(int RunNumber, WorkloadSpec Spec, TimeSpan Elapsed, long Operations, long Reads, long Writes,
    double OpsPerSecond, LatencySummary? Read, LatencySummary? Write, double StallSeconds, int L0Files, int ImmutableCount,
    IReadOnlyList<double> ThroughputPerSecond);
internal sealed record WorkloadResult(int RunNumber, WorkloadSpec Spec, string DatabaseName, DateTimeOffset StartedAt, TimeSpan Elapsed,
    WorkloadRunState State, long Operations, long Reads, long Writes, long UserBytesWritten, double OpsPerSecond,
    LatencySummary? Read, LatencySummary? Write, double? WriteAmplification, double StallSeconds, string? Error);
internal sealed record WorkloadIssue(string Field, string Message);
internal interface IWorkloadRunner
{
    WorkloadRunState State { get; }
    WorkloadProgress? Progress { get; }
    IReadOnlyList<WorkloadResult> Results { get; }
    event EventHandler? Changed;
    IReadOnlyList<WorkloadIssue> Validate(WorkloadSpec spec, bool sessionIsReadOnly);
    Task<WorkloadResult> RunAsync(WorkloadSpec spec, CancellationToken cancellationToken = default);
    void Drain();
    void WriteJson(IReadOnlyList<WorkloadResult> results, Utf8JsonWriter writer);
}

