using System.Text.Json;
using Stratum.Studio.Services.Workloads;

namespace Stratum.Studio.Tests.Services;

public sealed class WorkloadServiceTests
{
    private static readonly string[] JsonFields = ["run", "workload", "database", "workers", "durationSeconds", "keySize", "valueSize", "operations", "opsPerSecond", "readLatencyMs", "writeLatencyMs", "writeAmplification", "stallSeconds", "state"];
    private static readonly string[] LatencyFields = ["p50", "p99", "p999"];
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public async Task Each_workload_runs_against_public_database(int workload)
    {
        await using ServiceDatabase database = new(); await database.OpenAsync();
        await database.Session.RunAsync(async (db, ct) => { for (int i = 0; i < 20; i++) { await db.PutAsync(BitConverter.GetBytes((long)i), new byte[16], ct: ct); } return true; }, TestContext.Current.CancellationToken);
        WorkloadRunner runner = new(database.Session, database.Session, database.Dispatcher, TimeProvider.System);
        var kind = (WorkloadKind)workload;
        WorkloadSpec spec = Spec(kind);
        WorkloadResult result = await runner.RunAsync(spec, TestContext.Current.CancellationToken);
        Assert.Equal(WorkloadRunState.Succeeded, result.State); Assert.True(result.Operations > 0); Assert.Equal(result.Reads + result.Writes, result.Operations);
        Assert.True(result.OpsPerSecond > 0); Assert.Single(runner.Results);
        if (kind is WorkloadKind.ReadRandom or WorkloadKind.ReadSequential) { Assert.Equal(0, result.Writes); Assert.Null(result.WriteAmplification); } else { Assert.True(result.Writes > 0); Assert.NotNull(result.Write); }
    }
    [Fact]
    public async Task Cancel_keeps_partial_counts_and_drain_succeeds_early()
    {
        await using ServiceDatabase database = new(); await database.OpenAsync();
        WorkloadRunner runner = new(database.Session, database.Session, database.Dispatcher, TimeProvider.System);
        using CancellationTokenSource stop = new(TimeSpan.FromMilliseconds(350));
        WorkloadResult canceled = await runner.RunAsync(Spec(WorkloadKind.FillSequential) with { Duration = TimeSpan.FromSeconds(10) }, stop.Token);
        Assert.Equal(WorkloadRunState.Canceled, canceled.State); Assert.True(canceled.Operations > 0);
        void Drain(object? sender, EventArgs args) { if (runner.Progress is not null && runner.State == WorkloadRunState.Running) { runner.Drain(); } }
        runner.Changed += Drain;
        WorkloadResult drained = await runner.RunAsync(Spec(WorkloadKind.Mixed) with { Duration = TimeSpan.FromSeconds(10) }, TestContext.Current.CancellationToken); runner.Changed -= Drain;
        Assert.Equal(WorkloadRunState.Succeeded, drained.State); Assert.True(drained.Elapsed < TimeSpan.FromSeconds(5)); Assert.True(drained.Operations > 0);
    }
    [Fact]
    public async Task Validation_and_json_preserve_measured_fields_without_paths()
    {
        await using ServiceDatabase database = new(); await database.OpenAsync();
        WorkloadRunner runner = new(database.Session, database.Session, database.Dispatcher, TimeProvider.System);
        Assert.NotEmpty(runner.Validate(Spec(WorkloadKind.FillRandom), true)); Assert.Empty(runner.Validate(Spec(WorkloadKind.ReadRandom), true));
        Assert.NotEmpty(runner.Validate(Spec(WorkloadKind.Mixed) with { Workers = 65, KeySize = SizeDistribution.Fixed(7), ReadPercent = 101 }, false));
        WorkloadResult result = await runner.RunAsync(Spec(WorkloadKind.Mixed), TestContext.Current.CancellationToken);
        using MemoryStream stream = new(); using (Utf8JsonWriter writer = new(stream)) { runner.WriteJson([result], writer); }
        using var document = JsonDocument.Parse(stream.ToArray()); JsonElement root = document.RootElement;
        Assert.Equal(JsonValueKind.Object, root.ValueKind); Assert.Equal("mixed", root.GetProperty("workload").GetString()); Assert.Equal(database.Session.Status.Session!.Name, root.GetProperty("database").GetString());
        Assert.Equal(result.Operations, root.GetProperty("operations").GetInt64()); Assert.Equal(result.OpsPerSecond, root.GetProperty("opsPerSecond").GetDouble());
        Assert.Equal(JsonFields, root.EnumerateObject().Select(p => p.Name));
        Assert.Equal(LatencyFields, root.GetProperty("writeLatencyMs").EnumerateObject().Select(p => p.Name));
        using MemoryStream array = new(); using (Utf8JsonWriter writer = new(array)) { runner.WriteJson([result, result], writer); }
        using var multiple = JsonDocument.Parse(array.ToArray()); Assert.Equal(2, multiple.RootElement.GetArrayLength());
    }
    [Fact]
    public async Task Json_matches_the_explicit_single_run_shape()
    {
        await using ServiceDatabase database = new(); await database.OpenAsync();
        using WorkloadRunner runner = new(database.Session, database.Session, database.Dispatcher, TimeProvider.System);
        WorkloadResult result = new(7, Spec(WorkloadKind.Mixed), "database", DateTimeOffset.UnixEpoch, TimeSpan.FromSeconds(1), WorkloadRunState.Succeeded, 4, 3, 1, 40, 4, new(0.001, 0.002, 0.003, 3), new(0.004, 0.005, 0.006, 1), 1.5, 0.25, null);
        using MemoryStream stream = new(); using (Utf8JsonWriter writer = new(stream)) { runner.WriteJson([result], writer); }
        const string Expected = """{"run":7,"workload":"mixed","database":"database","workers":2,"durationSeconds":1,"keySize":{"distribution":"fixed","bytes":8},"valueSize":{"distribution":"uniform","min":16,"max":32},"operations":4,"opsPerSecond":4,"readLatencyMs":{"p50":1,"p99":2,"p999":3},"writeLatencyMs":{"p50":4,"p99":5,"p999":6},"writeAmplification":1.5,"stallSeconds":0.25,"state":"succeeded"}""";
        Assert.Equal(Expected, System.Text.Encoding.UTF8.GetString(stream.ToArray()));
    }
    [Fact]
    public void Size_distributions_stay_in_range_and_zipf_favours_small_sizes()
    {
        Random random = new(42); long zipf = 0; long uniform = 0;
        for (int i = 0; i < 10000; i++)
        {
            int value = WorkloadRunner.Draw(new(SizeDistributionKind.Zipf, 8, 128), random); Assert.InRange(value, 8, 128); zipf += value;
            uniform += WorkloadRunner.Draw(new(SizeDistributionKind.Uniform, 8, 128), random);
        }
        Assert.True(zipf < uniform); Assert.Equal(24, WorkloadRunner.Draw(SizeDistribution.Fixed(24), random));
    }
    private static WorkloadSpec Spec(WorkloadKind kind) => new(kind, 70, SizeDistribution.Fixed(8), new(SizeDistributionKind.Uniform, 16, 32), 100, 2, TimeSpan.FromSeconds(1), SyncMode.None, 42);
}
