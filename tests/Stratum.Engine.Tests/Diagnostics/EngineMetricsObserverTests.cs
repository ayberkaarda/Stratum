using System.Diagnostics.Metrics;
using Stratum.Engine.Diagnostics;

namespace Stratum.Engine.Tests.Diagnostics;

public sealed class EngineMetricsObserverTests
{
    private sealed class HostileException : Exception
    {
        public override string Message => throw new InvalidOperationException("hostile message");
    }

    [Fact]
    public void ObserverExceptionWithAThrowingMessageIsStillIsolated()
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
        observer.SetMeasurementEventCallback<long>((_, _, _, _) => throw new HostileException());
        observer.Start();

        metrics.RecordFlush(5);

        Assert.Equal(1, metrics.ObserverFailures);
        Assert.Equal("HostileException", metrics.LastObserverError);
        Assert.Equal(5, metrics.Sample().Single(static s => s.Name == "stratum.flush.bytes").Value);
    }

    [Fact]
    public async Task BlockingObserverStallsOnlyTheRecordingThreadWhileItBlocks()
    {
        // Accepted limitation: measurement callbacks run on the recording thread, so a blocking observer delays that
        // thread (and nobody else) for as long as it blocks. State stays consistent once it returns.
        using var metrics = new EngineMetrics("x", new NullMetricsSource());
        using var release = new ManualResetEventSlim(false);
        using var entered = new ManualResetEventSlim(false);
        using var observer = new MeterListener();
        observer.InstrumentPublished = (instrument, listener) =>
        {
            if (ReferenceEquals(instrument.Meter, metrics.Meter) && instrument.Name == "stratum.flush.bytes")
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        observer.SetMeasurementEventCallback<long>((_, _, _, _) =>
        {
            entered.Set();
            release.Wait();
        });
        observer.Start();

        var recorder = Task.Run(() => metrics.RecordFlush(9), TestContext.Current.CancellationToken);
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        Assert.False(recorder.IsCompleted);

        metrics.RecordWalBytes(3);
        metrics.RecordCompaction(1, 2);
        Assert.Equal(9, metrics.Sample().Single(static s => s.Name == "stratum.flush.bytes").Value);

        release.Set();
        await recorder.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal(9, metrics.Sample().Single(static s => s.Name == "stratum.flush.bytes").Value);
        Assert.Equal(0, metrics.ObserverFailures);
    }

    [Fact]
    public void ThrowingObserversNeverReachTheRecorderAndTotalsStayExact()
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
        observer.SetMeasurementEventCallback<long>((_, _, _, _) => throw new InvalidOperationException("long observer"));
        observer.SetMeasurementEventCallback<double>((_, _, _, _) => throw new InvalidOperationException("double observer"));
        observer.Start();

        metrics.RecordWrite(0.1, 2, 30);
        metrics.RecordWalBytes(7);
        metrics.RecordFlush(11);
        metrics.RecordCompaction(5, 6);
        metrics.RecordRead(0.1, 3);
        metrics.RecordBloomCheck(BloomFilterKind.Key, useful: true);
        metrics.RecordIteratorMove(0.1, producedEntry: true);
        metrics.RecordStallDuration(1.5);
        metrics.RecordStallTransition("l0-stop");
        metrics.RecordEventsDropped(2);
        metrics.RecordBackgroundError();

        Assert.True(metrics.ObserverFailures >= 12);
        Assert.StartsWith("InvalidOperationException", metrics.LastObserverError);
        var totals = metrics.Sample().ToDictionary(static s => s.Name, static s => s.Value);
        Assert.Equal(11, totals["stratum.flush.bytes"]);
        Assert.Equal(2, totals["stratum.write.operations"]);
        Assert.Equal(30, totals["stratum.write.user.bytes"]);
        Assert.Equal(1.5, totals["stratum.stall.duration"]);
        Assert.Equal(1, totals["stratum.stall.transitions"]);
        Assert.Equal(2, totals["stratum.events.dropped"]);
        Assert.Equal(1, totals["stratum.background.errors"]);
        Assert.Equal(1, totals["stratum.bloom.useful"]);
        Assert.Equal(1, totals["stratum.read.operations"]);
    }
}
