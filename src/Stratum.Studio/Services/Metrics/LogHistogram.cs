namespace Stratum.Studio.Services.Metrics;

// Fixed storage: 129 buckets per second, with no work proportional to observation count.
internal sealed class LogHistogram(int seconds = 60)
{
    private const int Buckets = 129;
    private sealed record Epoch(long Second) { public long[] Counts { get; } = new long[Buckets]; }
    private readonly Epoch?[] _slots = new Epoch?[seconds];
    public void Record(double value, long second)
    {
        if (!double.IsFinite(value) || value < 0) { return; }
        int bucket = Math.Clamp((int)Math.Ceiling(Math.Log10(Math.Max(1e-6, value) / 1e-6) * 16), 0, Buckets - 1);
        int slot = (int)((second % seconds + seconds) % seconds);
        Epoch? epoch = Volatile.Read(ref _slots[slot]);
        while (epoch is null || epoch.Second != second)
        {
            if (epoch is not null && epoch.Second > second) { return; }
            Epoch replacement = new(second);
            Epoch? observed = Interlocked.CompareExchange(ref _slots[slot], replacement, epoch);
            if (ReferenceEquals(observed, epoch)) { epoch = replacement; break; }
            epoch = observed;
        }
        Interlocked.Increment(ref epoch.Counts[bucket]);
    }
    public (double Value, long Count) Percentile(double percentile, long second)
    {
        Span<long> sums = stackalloc long[Buckets];
        for (int slot = 0; slot < seconds; slot++)
        {
            Epoch? epoch = Volatile.Read(ref _slots[slot]);
            if (epoch is not null && epoch.Second <= second && epoch.Second > second - seconds)
            { for (int b = 0; b < Buckets; b++) { sums[b] += Interlocked.Read(ref epoch.Counts[b]); } }
        }
        long total = 0; foreach (long count in sums) { total += count; }
        if (total == 0) { return (double.NaN, 0); }
        double rank = total * percentile; long before = 0;
        for (int b = 0; b < Buckets; b++)
        {
            if (sums[b] > 0 && before + sums[b] >= rank)
            {
                double upper = 1e-6 * Math.Pow(10, b / 16d);
                double lower = b == 0 ? 0 : 1e-6 * Math.Pow(10, (b - 1) / 16d);
                return (lower + (upper - lower) * (rank - before) / sums[b], total);
            }
            before += sums[b];
        }
        return (100, total);
    }
    public void Clear() { for (int i = 0; i < _slots.Length; i++) { Interlocked.Exchange(ref _slots[i], null); } }
}
