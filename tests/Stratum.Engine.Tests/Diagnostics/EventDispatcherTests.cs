using System.Diagnostics.Metrics;
using Stratum.Engine.Diagnostics;

namespace Stratum.Engine.Tests.Diagnostics;

public sealed class EventDispatcherTests
{
    private static readonly JobEventData Job = new(1, JobStatus.Running, [], [], 0, 0, TimeSpan.Zero);
    private static readonly StallEventData Stall = new(StallState.Normal, StallState.Slowdown, "l0-slowdown");
    private static readonly WalRollEventData Roll = new(3, 4);
    private static readonly ErrorEventData Error = new("flush", "Io", "failed");

    private static async Task WaitFor(Func<bool> condition)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Condition was not reached.");
            await Task.Delay(1, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task StampsIdentifierTimestampLabelAndVersion()
    {
        var clock = new StepClock();
        var listener = new Collector();
        ulong version = 7;
        await using var dispatcher = new EventDispatcher(listener, 8, "main", () => version, null, clock);

        dispatcher.Publish(EngineEventKind.FlushBegin, job: Job);
        clock.Advance(TimeSpan.FromSeconds(2));
        version = 9;
        dispatcher.Publish(EngineEventKind.StallChanged, stall: Stall);
        await WaitFor(() => listener.Count == 2);

        EngineEvent first = listener.Events[0], second = listener.Events[1];
        Assert.Equal(1UL, first.Id);
        Assert.Equal(2UL, second.Id);
        Assert.Equal("main", first.DatabaseLabel);
        Assert.Equal(7UL, first.VersionId);
        Assert.Equal(9UL, second.VersionId);
        Assert.Equal(TimeSpan.FromSeconds(2), second.Timestamp - first.Timestamp);
        Assert.Same(Job, first.Job);
        Assert.Same(Stall, second.Stall);
        Assert.Equal(2UL, dispatcher.LastEventId);
        Assert.Equal(0, dispatcher.DroppedCount);
    }

    [Fact]
    public void RejectsMismatchedPayloads()
    {
        var dispatcher = new EventDispatcher(null, 4, "x", () => 0, null, TimeProvider.System);

        foreach (EngineEventKind kind in new[] { EngineEventKind.FlushBegin, EngineEventKind.FlushEnd, EngineEventKind.CompactionBegin, EngineEventKind.CompactionEnd })
        {
            Assert.Throws<ArgumentException>(() => dispatcher.Publish(kind));
            Assert.Throws<ArgumentException>(() => dispatcher.Publish(kind, job: Job, error: Error));
            dispatcher.Publish(kind, job: Job);
        }

        Assert.Throws<ArgumentException>(() => dispatcher.Publish(EngineEventKind.StallChanged, job: Job));
        Assert.Throws<ArgumentException>(() => dispatcher.Publish(EngineEventKind.StallChanged, stall: Stall, walRoll: Roll));
        Assert.Throws<ArgumentException>(() => dispatcher.Publish(EngineEventKind.WalRolled, stall: Stall));
        Assert.Throws<ArgumentException>(() => dispatcher.Publish(EngineEventKind.WalRolled));
        Assert.Throws<ArgumentException>(() => dispatcher.Publish(EngineEventKind.BackgroundError, error: Error, job: Job));
        Assert.Throws<ArgumentException>(() => dispatcher.Publish(EngineEventKind.BackgroundError));
        Assert.Throws<ArgumentException>(() => dispatcher.Publish((EngineEventKind)99, job: Job));
        dispatcher.Publish(EngineEventKind.StallChanged, stall: Stall);
        dispatcher.Publish(EngineEventKind.WalRolled, walRoll: Roll);
        dispatcher.Publish(EngineEventKind.BackgroundError, error: Error);

        Assert.Equal(7UL, dispatcher.LastEventId);
    }

    [Fact]
    public void ConstructorValidatesArguments()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new EventDispatcher(null, 0, "x", () => 0, null, TimeProvider.System));
        Assert.Throws<ArgumentNullException>(() => new EventDispatcher(null, 1, null!, () => 0, null, TimeProvider.System));
        Assert.Throws<ArgumentNullException>(() => new EventDispatcher(null, 1, "x", null!, null, TimeProvider.System));
        Assert.Throws<ArgumentNullException>(() => new EventDispatcher(null, 1, "x", () => 0, null, null!));
    }

    [Fact]
    public async Task WithoutAListenerEventsAreNumberedAndNotCountedAsDropped()
    {
        await using var dispatcher = new EventDispatcher(null, 1, "x", () => 0, null, TimeProvider.System);

        for (int index = 0; index < 100; index++)
        {
            dispatcher.Publish(EngineEventKind.WalRolled, walRoll: Roll);
        }

        Assert.Equal(100UL, dispatcher.LastEventId);
        Assert.Equal(0, dispatcher.DroppedCount);
    }

    [Fact]
    public async Task BlockingListenerNeverBlocksProducersAndOldestEventsAreDropped()
    {
        using var metrics = new EngineMetrics("x", new NullMetricsSource());
        using var counted = new MetricRecorder(metrics.Meter);
        var listener = new Collector { Gate = new ManualResetEventSlim(false) };
        var dispatcher = new EventDispatcher(listener, 4, "x", () => 0, metrics, TimeProvider.System);

        dispatcher.Publish(EngineEventKind.WalRolled, walRoll: Roll);
        await WaitFor(() => listener.Entered == 1);
        for (int index = 0; index < 20; index++)
        {
            dispatcher.Publish(EngineEventKind.WalRolled, walRoll: Roll);
        }

        Assert.Equal(21UL, dispatcher.LastEventId);
        Assert.Equal(16, dispatcher.DroppedCount);
        listener.Gate.Set();
        await dispatcher.DisposeAsync();

        Assert.Equal([1UL, 18UL, 19UL, 20UL, 21UL], listener.Events.Select(static e => e.Id).ToArray());
        Assert.Equal(16, dispatcher.DroppedCount);
        counted.Collect();
        Assert.Equal(16, counted.Drops);
    }

    [Fact]
    public async Task ThrowingListenerIsIsolatedCountedAndNeverRepublished()
    {
        using var metrics = new EngineMetrics("x", new NullMetricsSource());
        var listener = new Collector { ThrowOn = static e => e.Id % 2 == 1 };
        await using var dispatcher = new EventDispatcher(listener, 16, "x", () => 0, metrics, TimeProvider.System);

        for (int index = 0; index < 6; index++)
        {
            dispatcher.Publish(EngineEventKind.BackgroundError, error: Error);
        }

        await WaitFor(() => listener.Entered == 6);
        await WaitFor(() => listener.Count == 3);

        Assert.Equal("InvalidOperationException: listener failed", dispatcher.LastListenerError);
        Assert.Equal(6UL, dispatcher.LastEventId);
        Assert.Equal(0, dispatcher.DroppedCount);
        Assert.Equal([2UL, 4UL, 6UL], listener.Events.Select(static e => e.Id).ToArray());
    }

    [Fact]
    public async Task BackgroundErrorEventsAndListenerFailuresRecordMetrics()
    {
        using var metrics = new EngineMetrics("x", new NullMetricsSource());
        using var recorder = new MetricRecorder(metrics.Meter);
        var listener = new Collector { ThrowOn = static _ => true };
        var dispatcher = new EventDispatcher(listener, 4, "x", () => 0, metrics, TimeProvider.System);

        dispatcher.Publish(EngineEventKind.BackgroundError, error: Error);
        dispatcher.Publish(EngineEventKind.FlushBegin, job: Job);
        await dispatcher.DisposeAsync();
        recorder.Collect();

        Assert.Equal(3, recorder.Errors);
    }

    [Fact]
    public async Task ConcurrentProducersDeliverStrictlyIncreasingIds()
    {
        var listener = new Collector();
        var dispatcher = new EventDispatcher(listener, 100_000, "x", () => 0, null, TimeProvider.System);

        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            for (int index = 0; index < 2_000; index++)
            {
                dispatcher.Publish(EngineEventKind.WalRolled, walRoll: Roll);
            }
        })));
        await dispatcher.DisposeAsync();

        Assert.Equal(8_000UL, dispatcher.LastEventId);
        List<EngineEvent> events = listener.Events;
        Assert.Equal(8_000, events.Count);
        for (int index = 0; index < events.Count; index++)
        {
            Assert.Equal((ulong)index + 1, events[index].Id);
        }
    }

    [Fact]
    public async Task DisposeDrainsQueuedEvents()
    {
        var listener = new Collector();
        var dispatcher = new EventDispatcher(listener, 64, "x", () => 0, null, TimeProvider.System);
        for (int index = 0; index < 50; index++)
        {
            dispatcher.Publish(EngineEventKind.WalRolled, walRoll: Roll);
        }

        await dispatcher.DisposeAsync();

        Assert.Equal(50, listener.Events.Count);
        Assert.Equal(0, dispatcher.DroppedCount);
    }

    [Fact]
    public async Task ShutdownDrainIsBoundedWithASlowListener()
    {
        var clock = new StepClock();
        var listener = new Collector { Gate = new ManualResetEventSlim(false) };
        var dispatcher = new EventDispatcher(listener, 16, "x", () => 0, null, clock);
        for (int index = 0; index < 5; index++)
        {
            dispatcher.Publish(EngineEventKind.WalRolled, walRoll: Roll);
        }

        await WaitFor(() => listener.Entered == 1);
        ValueTask disposal = dispatcher.DisposeAsync();
        Assert.False(disposal.IsCompleted);
        clock.Advance(EventDispatcher.ShutdownDrain - TimeSpan.FromMilliseconds(1));
        Assert.False(disposal.IsCompleted);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        await disposal;

        Assert.Equal(4, dispatcher.DroppedCount);
        listener.Gate.Set();
        await dispatcher.DisposeAsync();
        await WaitFor(() => listener.Count == 1);
        Assert.Equal(4, dispatcher.DroppedCount);
        Assert.Equal(TimeSpan.FromSeconds(5), EventDispatcher.ShutdownDrain);
    }

    [Fact]
    public async Task PublishAfterDisposeIsIgnoredAndDisposeIsIdempotent()
    {
        var listener = new Collector();
        var dispatcher = new EventDispatcher(listener, 4, "x", () => 0, null, TimeProvider.System);
        dispatcher.Publish(EngineEventKind.WalRolled, walRoll: Roll);

        await dispatcher.DisposeAsync();
        await dispatcher.DisposeAsync();
        dispatcher.Publish(EngineEventKind.WalRolled, walRoll: Roll);

        Assert.Equal(1UL, dispatcher.LastEventId);
        Assert.Single(listener.Events);
        var none = new EventDispatcher(null, 1, "x", () => 0, null, TimeProvider.System);
        await none.DisposeAsync();
        none.Publish(EngineEventKind.WalRolled, walRoll: Roll);
        Assert.Equal(0UL, none.LastEventId);
    }

    [Fact]
    public async Task ThrowingMetricObserverNeverFailsPublish()
    {
        using var metrics = new EngineMetrics("x", new NullMetricsSource());
        using var observer = new MeterListener();
        observer.InstrumentPublished = (instrument, listener) =>
        {
            if (ReferenceEquals(instrument.Meter, metrics.Meter))
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        observer.SetMeasurementEventCallback<long>((_, _, _, _) => throw new InvalidOperationException("observer failed"));
        observer.Start();
        var listener = new Collector();
        var dispatcher = new EventDispatcher(listener, 4, "x", () => 0, metrics, TimeProvider.System);

        dispatcher.Publish(EngineEventKind.BackgroundError, error: Error);
        await dispatcher.DisposeAsync();

        Assert.Single(listener.Events);
        Assert.True(metrics.ObserverFailures > 0);
    }

    [Fact]
    public async Task ReentrantMetricObserverCannotDuplicateEventIds()
    {
        using var metrics = new EngineMetrics("x", new NullMetricsSource());
        var listener = new Collector();
        var dispatcher = new EventDispatcher(listener, 16, "x", () => 0, metrics, TimeProvider.System);
        using var observer = new MeterListener();
        int reentered = 0;
        observer.InstrumentPublished = (instrument, l) =>
        {
            if (ReferenceEquals(instrument.Meter, metrics.Meter) && instrument.Name == "stratum.background.errors")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        observer.SetMeasurementEventCallback<long>((_, _, _, _) =>
        {
            if (Interlocked.Exchange(ref reentered, 1) == 0)
            {
                dispatcher.Publish(EngineEventKind.WalRolled, walRoll: Roll);
            }
        });
        observer.Start();

        dispatcher.Publish(EngineEventKind.BackgroundError, error: Error);
        await dispatcher.DisposeAsync();

        Assert.Equal([1UL, 2UL], listener.Events.Select(static e => e.Id).Order().ToArray());
        Assert.Equal(2UL, dispatcher.LastEventId);
    }

    [Fact]
    public async Task ConcurrentDisposeCallersAllAwaitTheSameDrain()
    {
        var clock = new StepClock();
        var listener = new Collector { Gate = new ManualResetEventSlim(false) };
        var dispatcher = new EventDispatcher(listener, 16, "x", () => 0, null, clock);
        dispatcher.Publish(EngineEventKind.WalRolled, walRoll: Roll);
        await WaitFor(() => listener.Entered == 1);

        ValueTask first = dispatcher.DisposeAsync();
        ValueTask second = dispatcher.DisposeAsync();
        Assert.False(first.IsCompleted);
        Assert.False(second.IsCompleted);
        clock.Advance(EventDispatcher.ShutdownDrain);
        await first;
        await second;
        listener.Gate.Set();
    }

    private sealed class Collector : IEngineEventListener
    {
        private readonly List<EngineEvent> _events = [];
        private int _entered;

        public ManualResetEventSlim? Gate { get; init; }

        public Func<EngineEvent, bool>? ThrowOn { get; init; }

        public int Entered => Volatile.Read(ref _entered);

        public int Count => Events.Count;

        public List<EngineEvent> Events
        {
            get
            {
                lock (_events)
                {
                    return [.. _events];
                }
            }
        }

        public void OnEvent(EngineEvent value)
        {
            Interlocked.Increment(ref _entered);
            Gate?.Wait();
            if (ThrowOn?.Invoke(value) == true)
            {
                throw new InvalidOperationException("listener failed");
            }

            lock (_events)
            {
                _events.Add(value);
            }
        }
    }

    private sealed class MetricRecorder : IDisposable
    {
        private readonly MeterListener _listener = new();
        private long _drops;
        private long _errors;

        public MetricRecorder(Meter meter)
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (ReferenceEquals(instrument.Meter, meter))
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((instrument, value, _, _) =>
            {
                if (instrument.Name == "stratum.events.dropped")
                {
                    Interlocked.Add(ref _drops, value);
                }
                else if (instrument.Name == "stratum.background.errors")
                {
                    Interlocked.Add(ref _errors, value);
                }
            });
            _listener.Start();
        }

        public long Drops => Interlocked.Read(ref _drops);

        public long Errors => Interlocked.Read(ref _errors);

        public void Collect() => _listener.RecordObservableInstruments();

        public void Dispose() => _listener.Dispose();
    }
}
