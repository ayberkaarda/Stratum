using Stratum.Engine.Diagnostics;

namespace Stratum.Engine.Tests.Diagnostics;

public sealed class LogicalBytesEstimatorTests
{
    [Fact]
    public void IsInvalidUntilTheFirstScan()
    {
        var estimator = new LogicalBytesEstimator(new StepClock());
        estimator.ObservePut(3, 4);

        Assert.False(estimator.TryGetEstimate(out long bytes, out DateTimeOffset at));
        Assert.Equal(0, bytes);
        Assert.Equal(default, at);
    }

    [Fact]
    public void EstimateIsScanPlusPutsMinusDeletedKeys()
    {
        var clock = new StepClock();
        var estimator = new LogicalBytesEstimator(clock);
        clock.Advance(TimeSpan.FromSeconds(5));
        DateTimeOffset scanTime = clock.GetUtcNow();
        estimator.CompleteScan(1_000);
        clock.Advance(TimeSpan.FromSeconds(5));
        estimator.ObservePut(10, 90);
        estimator.ObservePut(5, 5);
        estimator.ObserveDelete(8);

        Assert.True(estimator.TryGetEstimate(out long bytes, out DateTimeOffset at));
        Assert.Equal(1_000 + 100 + 10 - 8, bytes);
        Assert.Equal(scanTime, at);
    }

    [Fact]
    public void NewScanResetsChangesAndEstimateIsClampedAtZero()
    {
        var estimator = new LogicalBytesEstimator(new StepClock());
        estimator.CompleteScan(10);
        estimator.ObservePut(1, 1);
        estimator.CompleteScan(50);
        Assert.True(estimator.TryGetEstimate(out long bytes, out _));
        Assert.Equal(50, bytes);

        estimator.ObserveDelete(100);
        Assert.True(estimator.TryGetEstimate(out bytes, out _));
        Assert.Equal(0, bytes);
        estimator.CompleteScan(-5);
        Assert.True(estimator.TryGetEstimate(out bytes, out _));
        Assert.Equal(0, bytes);
    }

    [Fact]
    public void ConstructorRejectsNullClock() =>
        Assert.Throws<ArgumentNullException>(() => new LogicalBytesEstimator(null!));

    [Fact]
    public async Task ConcurrentObservationsAreExact()
    {
        var estimator = new LogicalBytesEstimator(new StepClock());
        estimator.CompleteScan(0);
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            for (int index = 0; index < 5_000; index++)
            {
                estimator.ObservePut(2, 3);
                estimator.ObserveDelete(1);
            }
        })));

        Assert.True(estimator.TryGetEstimate(out long bytes, out _));
        Assert.Equal(4 * 5_000 * 4, bytes);
    }
}
