namespace Stratum.Engine.Tests;

[Collection(AllocationTestGroup.Name)]
public sealed class AllocationMeterTests
{
    [Fact]
    public void Measurement_uses_a_dedicated_thread_without_inherited_context()
    {
        var ambient = new AsyncLocal<string?> { Value = "test context" };
        Thread caller = Thread.CurrentThread;
        long allocated = AllocationMeter.MeasureSteadyState(_ =>
        {
            Assert.NotSame(caller, Thread.CurrentThread);
            Assert.False(Thread.CurrentThread.IsThreadPoolThread);
            Assert.Null(SynchronizationContext.Current);
            Assert.Null(ambient.Value);
        }, 1000);

        Assert.Equal(0, allocated);
        Assert.Equal("test context", ambient.Value);
    }

    [Fact]
    public void Preparation_and_warmup_are_excluded_and_the_smallest_pass_is_reported()
    {
        long allocated = AllocationMeter.MeasureSteadyState(pass =>
        {
            GC.KeepAlive(new byte[4096]);
            int size = pass == 4 ? 8 : 64;
            return _ => GC.KeepAlive(new byte[size]);
        }, 1000);

        Assert.Equal(32_000, allocated);
    }

    [Fact]
    public void Measurement_propagates_the_original_exception()
    {
        var failure = new InvalidOperationException("Measurement failed.");
        Assert.Same(failure, Assert.Throws<InvalidOperationException>(() =>
            AllocationMeter.MeasureSteadyState(_ => throw failure, 1)));
    }
}
