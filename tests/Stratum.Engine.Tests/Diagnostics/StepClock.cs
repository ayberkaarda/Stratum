namespace Stratum.Engine.Tests.Diagnostics;

/// <summary>A deterministic clock whose time and timers advance only through <see cref="Advance"/>.</summary>
internal sealed class StepClock : TimeProvider
{
    private readonly Lock _gate = new();
    private readonly List<StepTimer> _timers = [];
    private long _ticks;

    public int PendingTimers
    {
        get
        {
            lock (_gate)
            {
                return _timers.Count;
            }
        }
    }

    public override long TimestampFrequency => 1_000_000;

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
        {
            return new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero).AddTicks(_ticks * 10);
        }
    }

    public override long GetTimestamp()
    {
        lock (_gate)
        {
            return _ticks;
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new StepTimer(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    public void Advance(TimeSpan amount)
    {
        List<StepTimer> due = [];
        long now;
        lock (_gate)
        {
            _ticks += amount.Ticks / 10;
            now = _ticks;
            foreach (StepTimer timer in _timers)
            {
                if (timer.IsDue(now))
                {
                    due.Add(timer);
                }
            }
        }

        foreach (StepTimer timer in due)
        {
            timer.Fire(now);
        }
    }

    private sealed class StepTimer(StepClock clock, TimerCallback callback, object? state) : ITimer
    {
        private long _dueAt = -1;
        private long _period;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (clock._gate)
            {
                clock._timers.Remove(this);
                if (dueTime == Timeout.InfiniteTimeSpan)
                {
                    _dueAt = -1;
                    return true;
                }

                _dueAt = clock._ticks + (dueTime.Ticks / 10);
                _period = period == Timeout.InfiniteTimeSpan ? 0 : period.Ticks / 10;
                clock._timers.Add(this);
                return true;
            }
        }

        public bool IsDue(long now) => _dueAt >= 0 && _dueAt <= now;

        public void Fire(long now)
        {
            lock (clock._gate)
            {
                if (_period > 0)
                {
                    _dueAt = now + _period;
                }
                else
                {
                    _dueAt = -1;
                    clock._timers.Remove(this);
                }
            }

            callback(state);
        }

        public void Dispose()
        {
            lock (clock._gate)
            {
                clock._timers.Remove(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
