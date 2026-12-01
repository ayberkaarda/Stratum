namespace Stratum.Studio.Services.Metrics;

internal sealed class MetricSeries : IChartSeries
{
    private readonly MetricPoint[] _points;
    private int _start;
    public MetricSeries(MetricKey key, string unit, int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        Key = key; Unit = unit; _points = new MetricPoint[capacity];
    }
    public MetricKey Key { get; }
    public string Unit { get; }
    public int Capacity => _points.Length;
    public int Count { get; private set; }
    public long Version { get; private set; }
    public MetricPoint this[int index] => index >= 0 && index < Count ? _points[(_start + index) % Capacity] : throw new ArgumentOutOfRangeException(nameof(index));
    public MetricPoint? Latest => Count == 0 ? null : this[Count - 1];
    public long TicksAt(int index) => this[index].UtcTicks;
    public double ValueAt(int index) => this[index].Value;
    public void Append(MetricPoint point)
    {
        _points[(_start + Count) % Capacity] = point;
        if (Count == Capacity) { _start = (_start + 1) % Capacity; } else { Count++; }
        Version++;
    }
    public void Clear() { _start = 0; Count = 0; Version++; }
    public int FirstIndexAtOrAfter(long utcTicks)
    {
        int lo = 0; int hi = Count;
        while (lo < hi) { int mid = lo + (hi - lo) / 2; if (this[mid].UtcTicks < utcTicks) { lo = mid + 1; } else { hi = mid; } }
        return lo;
    }
}
