using System.Diagnostics.Metrics;
using Stratum.Engine.Diagnostics;
using Stratum.Engine.Tests.Diagnostics;
using Stratum.Engine.Version;
using Stratum.Engine.Write;

namespace Stratum.Engine.Tests.Write;

public sealed class WriteStallControllerTests
{
    private static readonly StratumOptions Options = new()
    {
        L0CompactionTrigger = 2,
        L0SlowdownTrigger = 8,
        L0StopTrigger = 12,
        MaxImmutableMemTables = 2,
        WriteSlowdown = TimeSpan.FromMilliseconds(1),
    };

    private static async Task WaitForTimer(StepClock clock)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        while (clock.PendingTimers == 0)
        {
            Assert.True(DateTime.UtcNow < deadline, "No delay timer was created.");
            await Task.Delay(1, TestContext.Current.CancellationToken);
        }
    }

    private sealed class Harness
    {
        public Harness(StratumOptions? options = null)
        {
            Controller = new WriteStallController(options ?? Options, () => Inputs, Events, null, Clock);
        }

        public StepClock Clock { get; } = new();

        public RecordingSink Events { get; } = new();

        public StallInputs Inputs { get; set; }

        public WriteStallController Controller { get; }

        public StallAction Evaluate(out TimeSpan delay) => Controller.Evaluate(out delay);
    }

    [Theory]
    [InlineData(0, 0, StallState.Normal, 0)]
    [InlineData(7, 1, StallState.Normal, 0)]
    [InlineData(8, 0, StallState.Slowdown, 1)]
    [InlineData(11, 1, StallState.Slowdown, 1)]
    [InlineData(12, 0, StallState.Stopped, 2)]
    [InlineData(40, 0, StallState.Stopped, 2)]
    [InlineData(0, 2, StallState.Stopped, 2)]
    [InlineData(8, 2, StallState.Stopped, 2)]
    public void ThresholdsAreInclusive(int l0, int immutables, StallState state, int actionValue)
    {
        var action = (StallAction)actionValue;
        var harness = new Harness { Inputs = new StallInputs(l0, immutables, null) };

        Assert.Equal(action, harness.Evaluate(out TimeSpan delay));
        Assert.Equal(state, harness.Controller.State);
        Assert.Equal(action == StallAction.Delay ? TimeSpan.FromMilliseconds(1) : TimeSpan.Zero, delay);
    }

    [Fact]
    public void ThresholdsComeFromOptions()
    {
        StratumOptions custom = Options with
        {
            L0SlowdownTrigger = 3,
            L0StopTrigger = 5,
            MaxImmutableMemTables = 4,
            WriteSlowdown = TimeSpan.FromMilliseconds(7),
        };
        var harness = new Harness(custom) { Inputs = new StallInputs(3, 3, null) };

        Assert.Equal(StallAction.Delay, harness.Evaluate(out TimeSpan delay));
        Assert.Equal(TimeSpan.FromMilliseconds(7), delay);
        harness.Inputs = new StallInputs(5, 0, null);
        Assert.Equal(StallAction.Wait, harness.Evaluate(out _));
        harness.Inputs = new StallInputs(0, 0, null);
        harness.Evaluate(out _);
        harness.Inputs = new StallInputs(0, 4, null);
        Assert.Equal(StallAction.Wait, harness.Evaluate(out _));
        Assert.Equal(WriteStallController.ReasonMemTableLimit, harness.Events.Last.Reason);
    }

    [Fact]
    public void ZeroSlowdownProceedsButStillTransitions()
    {
        var harness = new Harness(Options with { WriteSlowdown = TimeSpan.Zero }) { Inputs = new StallInputs(9, 0, null) };

        Assert.Equal(StallAction.Proceed, harness.Evaluate(out TimeSpan delay));
        Assert.Equal(TimeSpan.Zero, delay);
        Assert.Equal(StallState.Slowdown, harness.Controller.State);
        Assert.Single(harness.Events.Items);
    }

    [Fact]
    public void FailureFailsWithoutChangingState()
    {
        var harness = new Harness { Inputs = new StallInputs(9, 0, null) };
        harness.Evaluate(out _);
        harness.Inputs = new StallInputs(0, 0, new InvalidOperationException("boom"));

        Assert.Equal(StallAction.Fail, harness.Evaluate(out TimeSpan delay));
        Assert.Equal(TimeSpan.Zero, delay);
        Assert.Equal(StallState.Slowdown, harness.Controller.State);
        Assert.Single(harness.Events.Items);
    }

    [Fact]
    public void TransitionsRaiseEventsOnlyOnChangeWithReasons()
    {
        var harness = new Harness();
        (int L0, int Imm)[] steps = [(0, 0), (8, 0), (9, 0), (12, 0), (12, 0), (8, 0), (0, 2), (0, 1), (0, 0)];
        foreach ((int l0, int imm) in steps)
        {
            harness.Inputs = new StallInputs(l0, imm, null);
            harness.Evaluate(out _);
        }

        Assert.Equal(
            [
                (StallState.Normal, StallState.Slowdown, WriteStallController.ReasonL0Slowdown),
                (StallState.Slowdown, StallState.Stopped, WriteStallController.ReasonL0Stop),
                (StallState.Stopped, StallState.Slowdown, WriteStallController.ReasonL0Slowdown),
                (StallState.Slowdown, StallState.Stopped, WriteStallController.ReasonMemTableLimit),
                (StallState.Stopped, StallState.Normal, WriteStallController.ReasonCleared),
            ],
            harness.Events.Items.Select(static e => (e.Previous, e.Current, e.Reason)).ToArray());
    }

    [Fact]
    public void DurationAndTransitionsAreRecordedWithoutDoubleCounting()
    {
        var clock = new StepClock();
        var sink = new RecordingSink();
        StallInputs inputs = default;
        using var metrics = new EngineMetrics("t", new NullMetricsSource());
        using var recorder = new Recorder(metrics.Meter);
        var controller = new WriteStallController(Options, () => inputs, sink, metrics, clock);

        inputs = new StallInputs(8, 0, null);
        controller.Evaluate(out _);
        clock.Advance(TimeSpan.FromSeconds(2));
        controller.Evaluate(out _);
        clock.Advance(TimeSpan.FromSeconds(1));
        inputs = new StallInputs(12, 0, null);
        controller.Evaluate(out _);
        clock.Advance(TimeSpan.FromSeconds(4));
        inputs = new StallInputs(0, 0, null);
        controller.Evaluate(out _);
        clock.Advance(TimeSpan.FromSeconds(100));
        controller.Close();
        controller.Close();

        Assert.Equal(7.0, recorder.Duration, 6);
        Assert.Equal(["l0-slowdown", "l0-stop", "cleared"], recorder.Reasons);
    }

    [Fact]
    public void CloseAccountsTheOpenInterval()
    {
        var clock = new StepClock();
        StallInputs inputs = new(13, 0, null);
        using var metrics = new EngineMetrics("t", new NullMetricsSource());
        using var recorder = new Recorder(metrics.Meter);
        var controller = new WriteStallController(Options, () => inputs, null, metrics, clock);

        controller.Evaluate(out _);
        clock.Advance(TimeSpan.FromSeconds(3));
        controller.Close();

        Assert.Equal(3.0, recorder.Duration, 6);
        Assert.Equal(StallState.Stopped, controller.State);
    }

    [Fact]
    public void CloseInNormalStateRecordsNothing()
    {
        var clock = new StepClock();
        using var metrics = new EngineMetrics("t", new NullMetricsSource());
        using var recorder = new Recorder(metrics.Meter);
        var controller = new WriteStallController(Options, () => default, null, metrics, clock);

        controller.Evaluate(out _);
        clock.Advance(TimeSpan.FromSeconds(3));
        controller.Close();

        Assert.Equal(0.0, recorder.Duration);
    }

    [Fact]
    public void ConstructorValidatesArguments()
    {
        Assert.Throws<ArgumentNullException>(() => new WriteStallController(null!, () => default, null, null, TimeProvider.System));
        Assert.Throws<ArgumentNullException>(() => new WriteStallController(Options, null!, null, null, TimeProvider.System));
        Assert.Throws<ArgumentNullException>(() => new WriteStallController(Options, () => default, null, null, null!));
    }

    [Fact]
    public async Task AdmitProceedsImmediatelyWhenNormal()
    {
        var harness = new Harness();
        var signal = new ChangeSignal();

        Assert.Equal(StallAction.Proceed, await harness.Controller.AdmitAsync(signal, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await harness.Controller.AdmitAsync(null!, CancellationToken.None));
    }

    [Fact]
    public async Task AdmitChargesOneDelayThroughTheClock()
    {
        var harness = new Harness { Inputs = new StallInputs(9, 0, null) };
        var signal = new ChangeSignal();

        ValueTask<StallAction> admission = harness.Controller.AdmitAsync(signal, CancellationToken.None);
        Assert.False(admission.IsCompleted);
        harness.Clock.Advance(TimeSpan.FromMilliseconds(1));

        Assert.Equal(StallAction.Proceed, await admission);
    }

    [Fact]
    public async Task AdmitReevaluatesAfterTheDelayAndHonorsStopAndFailure()
    {
        var harness = new Harness { Inputs = new StallInputs(9, 0, null) };
        var signal = new ChangeSignal();

        ValueTask<StallAction> failing = harness.Controller.AdmitAsync(signal, CancellationToken.None);
        await WaitForTimer(harness.Clock);
        harness.Inputs = new StallInputs(9, 0, new IOException("x"));
        harness.Clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(StallAction.Fail, await failing);

        harness.Inputs = new StallInputs(9, 0, null);
        ValueTask<StallAction> stopped = harness.Controller.AdmitAsync(signal, CancellationToken.None);
        await WaitForTimer(harness.Clock);
        harness.Inputs = new StallInputs(12, 0, null);
        harness.Clock.Advance(TimeSpan.FromMilliseconds(1));
        await Task.Delay(30, TestContext.Current.CancellationToken);
        Assert.False(stopped.IsCompleted);
        harness.Inputs = new StallInputs(9, 0, null);
        signal.Pulse();
        Assert.Equal(StallAction.Proceed, await stopped);
        Assert.Equal(0, harness.Clock.PendingTimers);
    }

    [Fact]
    public async Task AdmitReturnsFailWhenTheDatabaseFailed()
    {
        var harness = new Harness { Inputs = new StallInputs(0, 0, new IOException("x")) };

        Assert.Equal(StallAction.Fail, await harness.Controller.AdmitAsync(new ChangeSignal(), CancellationToken.None));
    }

    [Fact]
    public async Task AdmitBlocksUntilProgressAndNeverMissesAPulse()
    {
        var harness = new Harness { Inputs = new StallInputs(12, 0, null) };
        var signal = new ChangeSignal();

        ValueTask<StallAction> admission = harness.Controller.AdmitAsync(signal, CancellationToken.None);
        Assert.False(admission.IsCompleted);
        Assert.Equal(StallState.Stopped, harness.Controller.State);

        harness.Inputs = new StallInputs(11, 0, null);
        signal.Pulse();
        Assert.False(admission.IsCompleted);
        await WaitForTimer(harness.Clock);
        harness.Clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(StallAction.Proceed, await admission);
        Assert.Equal(StallState.Slowdown, harness.Controller.State);

        harness.Inputs = new StallInputs(12, 0, null);
        ValueTask<StallAction> second = harness.Controller.AdmitAsync(signal, CancellationToken.None);
        harness.Inputs = new StallInputs(0, 0, null);
        signal.Pulse();
        Assert.Equal(StallAction.Proceed, await second);
        Assert.Equal(StallState.Normal, harness.Controller.State);
    }

    [Fact]
    public async Task AdmitStaysStoppedDespitePulsesUntilTheFailureArrives()
    {
        var harness = new Harness { Inputs = new StallInputs(0, 2, null) };
        var signal = new ChangeSignal();

        ValueTask<StallAction> admission = harness.Controller.AdmitAsync(signal, CancellationToken.None);
        for (int index = 0; index < 5; index++)
        {
            signal.Pulse();
            Assert.False(admission.IsCompleted);
        }

        harness.Inputs = new StallInputs(0, 0, new IOException("x"));
        signal.Pulse();
        Assert.Equal(StallAction.Fail, await admission);
        Assert.Single(harness.Events.Items);
    }

    [Fact]
    public async Task CancellationWhileStoppedAndWhileDelayedThrows()
    {
        var harness = new Harness { Inputs = new StallInputs(12, 0, null) };
        var signal = new ChangeSignal();
        using var cts = new CancellationTokenSource();

        Task<StallAction> stopped = harness.Controller.AdmitAsync(signal, cts.Token).AsTask();
        Assert.False(stopped.IsCompleted);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stopped);

        harness.Inputs = new StallInputs(9, 0, null);
        using var delayed = new CancellationTokenSource();
        Task<StallAction> slow = harness.Controller.AdmitAsync(signal, delayed.Token).AsTask();
        delayed.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => slow);

        harness.Inputs = new StallInputs(12, 0, null);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await harness.Controller.AdmitAsync(signal, cts.Token));
    }

    [Fact]
    public async Task ConcurrentWritersAreReleasedByDeterministicProgress()
    {
        var clock = new StepClock();
        var signal = new ChangeSignal();
        int l0 = 12;
        var controller = new WriteStallController(
            Options with { WriteSlowdown = TimeSpan.Zero },
            () => new StallInputs(Volatile.Read(ref l0), 0, null),
            null,
            null,
            clock);
        var gate = new SemaphoreSlim(1, 1);
        int admitted = 0;

        Task[] writers = Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            await gate.WaitAsync();
            try
            {
                Assert.Equal(StallAction.Proceed, await controller.AdmitAsync(signal, CancellationToken.None));
                Interlocked.Increment(ref admitted);
            }
            finally
            {
                gate.Release();
            }
        })).ToArray();

        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Equal(0, Volatile.Read(ref admitted));
        for (int level = 12; level >= 0; level--)
        {
            Volatile.Write(ref l0, level);
            signal.Pulse();
        }

        await Task.WhenAll(writers).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal(8, admitted);

        // The state is the outcome of the latest evaluation. A writer woken by an early pulse may evaluate while the
        // level is still in the slowdown range (8 to 11), and all writers can be admitted before the level drops
        // further, so the state after the last writer is Slowdown or Normal depending on scheduling. The next
        // evaluation at the final level settles it.
        Assert.Equal(StallAction.Proceed, await controller.AdmitAsync(signal, CancellationToken.None));
        Assert.Equal(StallState.Normal, controller.State);
    }

    [Fact]
    public async Task StateReflectsTheLatestEvaluationNotTheCurrentInputs()
    {
        var harness = new Harness(Options with { WriteSlowdown = TimeSpan.Zero }) { Inputs = new StallInputs(12, 0, null) };
        var signal = new ChangeSignal();

        ValueTask<StallAction> admission = harness.Controller.AdmitAsync(signal, CancellationToken.None);
        Assert.False(admission.IsCompleted);

        // Progress into the slowdown range wakes the stopped admission; with no slowdown delay it proceeds there.
        harness.Inputs = new StallInputs(9, 0, null);
        signal.Pulse();
        Assert.Equal(StallAction.Proceed, await admission);
        Assert.Equal(StallState.Slowdown, harness.Controller.State);

        // Later progress changes nothing until something evaluates again.
        harness.Inputs = new StallInputs(0, 0, null);
        signal.Pulse();
        Assert.Equal(StallState.Slowdown, harness.Controller.State);
        Assert.Equal(StallAction.Proceed, await harness.Controller.AdmitAsync(signal, CancellationToken.None));
        Assert.Equal(StallState.Normal, harness.Controller.State);
    }

    private sealed class RecordingSink : IEngineEventSink
    {
        public List<StallEventData> Items { get; } = [];

        public StallEventData Last => Items[^1];

        public void Publish(EngineEventKind kind, JobEventData? job = null, StallEventData? stall = null, WalRollEventData? walRoll = null, ErrorEventData? error = null)
        {
            Assert.Equal(EngineEventKind.StallChanged, kind);
            Items.Add(stall!);
        }
    }

    private sealed class Recorder : IDisposable
    {
        private readonly MeterListener _listener = new();

        public Recorder(Meter meter)
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (ReferenceEquals(instrument.Meter, meter))
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<double>((instrument, value, _, _) =>
            {
                if (instrument.Name == "stratum.stall.duration")
                {
                    Duration += value;
                }
            });
            _listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
            {
                if (instrument.Name == "stratum.stall.transitions")
                {
                    foreach (KeyValuePair<string, object?> tag in tags)
                    {
                        if (tag.Key == EngineMetrics.ReasonTagName)
                        {
                            Reasons.Add((string)tag.Value!);
                        }
                    }
                }
            });
            _listener.Start();
        }

        public double Duration { get; private set; }

        public List<string> Reasons { get; } = [];

        public void Dispose() => _listener.Dispose();
    }
}
