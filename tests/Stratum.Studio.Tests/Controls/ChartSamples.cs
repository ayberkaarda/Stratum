using Stratum.Studio.Controls;
using Stratum.Studio.Services.Metrics;

namespace Stratum.Studio.Tests.Controls;

/// <summary>A list-backed series for chart tests.</summary>
internal sealed class TestSeries : IChartSeries
{
    private readonly List<(long Ticks, double Value)> _points = [];

    public int Count => _points.Count;

    public long Version { get; private set; }

    public long TicksAt(int index) => _points[index].Ticks;

    public double ValueAt(int index) => _points[index].Value;

    public void Add(DateTimeOffset at, double value)
    {
        _points.Add((at.UtcTicks, value));
        Version++;
    }
}

/// <summary>
/// Fifteen minutes of one-second samples shaped like the metrics design: steady writes and reads, a
/// slowdown with a two-second stop around 11:38, and a second short slowdown near 11:44.
/// </summary>
internal static class ChartSamples
{
    public static readonly DateTimeOffset Now = new(2026, 11, 30, 11, 47, 52, TimeSpan.Zero);

    public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);

    public static DateTimeOffset Start => Now - Window;

    public static IReadOnlyList<ChartBand> Stalls =>
    [
        new ChartBand(At(306), At(329), BadgeKind.Slowdown),
        new ChartBand(At(329), At(331), BadgeKind.Stopped),
        new ChartBand(At(331), At(348), BadgeKind.Slowdown),
        new ChartBand(At(694), At(706), BadgeKind.Slowdown),
    ];

    public static DateTimeOffset At(double seconds) => Start + TimeSpan.FromSeconds(seconds);

    public static string State(int second) =>
        second is >= 329 and < 331 ? "stop" : (second is >= 306 and < 348) || (second is >= 694 and < 706) ? "slow" : "ok";

    public static (TestSeries Writes, TestSeries Reads) Throughput()
    {
        Random random = new(9001);
        TestSeries writes = new();
        TestSeries reads = new();
        for (int second = 0; second <= 900; second++)
        {
            string state = State(second);
            writes.Add(At(second), second == 900 ? 48_200 : state == "stop" ? 0 : state == "slow" ? 24_000 + (random.NextDouble() * 6_000) : 46_500 + (random.NextDouble() * 3_600));
            reads.Add(At(second), second == 900 ? 112_600 : 109_000 + (random.NextDouble() * 7_000));
        }

        return (writes, reads);
    }

    public static TestSeries[] Latency()
    {
        Random random = new(77);
        TestSeries[] series = [new(), new(), new(), new()];
        for (int second = 0; second <= 900; second++)
        {
            string state = State(second);
            bool stop = state == "stop";
            bool slow = state == "slow";
            double[] ms =
            [
                stop ? 2.1 : slow ? 1.4 + (random.NextDouble() * 0.3) : 0.38 + (random.NextDouble() * 0.08),
                stop ? 1900 : slow ? 3.6 + random.NextDouble() : 1.0 + (random.NextDouble() * 0.2),
                stop ? 2100 : slow ? 9 + (random.NextDouble() * 3) : 2.6 + (random.NextDouble() * 0.5),
                stop ? 2140 : slow ? 21 + (random.NextDouble() * 6) : 7.0 + (random.NextDouble() * 1.6),
            ];
            if (second == 900)
            {
                ms = [0.41, 1.08, 2.84, 7.9];
            }

            for (int index = 0; index < 4; index++)
            {
                series[index].Add(At(second), ms[index] / 1000);
            }
        }

        return series;
    }

    public static (TestSeries L0, TestSeries Pending) Pressure()
    {
        Random random = new(5);
        int[] steps = [3, 4, 1, 2, 3, 4, 5, 6, 7, 8, 9, 3, 4, 1, 2, 3, 4, 1, 2, 3, 5, 7, 8, 4, 1, 2, 3, 4];
        TestSeries l0 = new();
        TestSeries pending = new();
        double bytes = 380;
        for (int second = 0; second <= 900; second++)
        {
            l0.Add(At(second), second == 900 ? 4 : steps[second * steps.Length / 901]);
            bytes += State(second) != "ok" ? 5.6 : (random.NextDouble() - 0.52) * 8;
            bytes = Math.Clamp(bytes, 180, 940);
            pending.Add(At(second), (second == 900 ? 412 : bytes) * 1024 * 1024);
        }

        return (l0, pending);
    }

    public static ChartSpec ThroughputSpec(TestSeries writes, TestSeries reads) =>
        new([new ChartLine(reads, "reads", ChartEmphasis.Secondary), new ChartLine(writes, "writes", ChartEmphasis.Primary)],
            ChartScale.Linear, ValueFormat.Rate, null, null, [], ShowBands: true);

    public static ChartSpec LatencySpec(TestSeries[] latency) =>
        new(
            [
                new ChartLine(latency[0], "p50", ChartEmphasis.Secondary),
                new ChartLine(latency[1], "p95", ChartEmphasis.Secondary),
                new ChartLine(latency[3], "p99.9", ChartEmphasis.Secondary),
                new ChartLine(latency[2], "p99", ChartEmphasis.Primary),
            ],
            ChartScale.Logarithmic, ValueFormat.Seconds, 1e-4, 10, [], ShowBands: true);

    public static ChartSpec L0Spec(TestSeries l0) =>
        new([new ChartLine(l0, "L0", ChartEmphasis.Primary, FillBelow: true, Stepped: true)], ChartScale.Linear, ValueFormat.Count, 0, 12,
            [
                new ChartThreshold(4, "4 trig", BadgeKind.Neutral),
                new ChartThreshold(8, "8 slow", BadgeKind.Slowdown),
                new ChartThreshold(12, "12 stop", BadgeKind.Stopped),
            ],
            ShowBands: false);

    public static ChartSpec PendingSpec(TestSeries pending) =>
        new([new ChartLine(pending, "pending", ChartEmphasis.Primary, FillBelow: true, State: BadgeKind.Compaction)], ChartScale.Linear,
            ValueFormat.Bytes, 0, 1024.0 * 1024 * 1024, [], ShowBands: false);
}
