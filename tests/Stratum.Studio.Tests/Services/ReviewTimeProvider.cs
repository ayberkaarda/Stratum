namespace Stratum.Studio.Tests.Services;

// A manually advanced clock: no test depends on a debounce or polling wall-clock margin.
internal sealed class FakeTimeProvider : TimeProvider
{
    private DateTimeOffset _now = DateTimeOffset.UnixEpoch;
    private readonly List<ManualTimer> _timers = [];
    public TaskCompletionSource TimerCreated { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public override DateTimeOffset GetUtcNow() => _now;
    public override long GetTimestamp() => _now.UtcTicks;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        ManualTimer timer = new(this, callback, state);
        _timers.Add(timer); timer.Change(dueTime, period); TimerCreated.TrySetResult(); return timer;
    }
    public void Advance(TimeSpan by, bool fireTimers = true)
    {
        _now += by;
        if (!fireTimers) { return; }
        foreach (ManualTimer timer in _timers.ToArray()) { timer.Tick(); }
    }
    private sealed class ManualTimer(FakeTimeProvider clock, TimerCallback callback, object? state) : ITimer
    {
        private DateTimeOffset _due = DateTimeOffset.MaxValue;
        private TimeSpan _period;
        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            _due = dueTime == Timeout.InfiniteTimeSpan ? DateTimeOffset.MaxValue : clock._now + dueTime;
            _period = period; return true;
        }
        public void Tick()
        {
            if (_due > clock._now) { return; }
            _due = _period > TimeSpan.Zero ? clock._now + _period : DateTimeOffset.MaxValue;
            callback(state);
        }
        public void Dispose() { _due = DateTimeOffset.MaxValue; clock._timers.Remove(this); }
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}
