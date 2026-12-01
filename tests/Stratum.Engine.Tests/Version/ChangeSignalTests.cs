using Stratum.Engine.Version;

namespace Stratum.Engine.Tests.Version;

public sealed class ChangeSignalTests
{
    [Fact]
    public async Task PulseCompletesOnlyTheTasksObtainedBeforeIt()
    {
        var signal = new ChangeSignal();
        Task first = signal.Next;
        Assert.Same(first, signal.Next);
        Assert.False(first.IsCompleted);

        signal.Pulse();

        await first.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Task second = signal.Next;
        Assert.NotSame(first, second);
        Assert.False(second.IsCompleted);
    }

    [Fact]
    public async Task PulseWithoutAnObserverDoesNotCompleteALaterTask()
    {
        var signal = new ChangeSignal();
        signal.Pulse();
        signal.Pulse();

        Task next = signal.Next;
        Assert.False(next.IsCompleted);
        Assert.Same(next, signal.Next);

        signal.Pulse();
        await next.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.False(signal.Next.IsCompleted);
    }

    [Fact]
    public async Task WaiterLoopObservesAPulseRacingWithItsCheck()
    {
        var signal = new ChangeSignal();
        int state = 0;
        var waiter = Task.Run(async () =>
        {
            while (true)
            {
                Task next = signal.Next;
                if (Volatile.Read(ref state) == 100)
                {
                    return;
                }

                await next.ConfigureAwait(false);
            }
        }, TestContext.Current.CancellationToken);

        for (int step = 0; step < 100; step++)
        {
            Interlocked.Increment(ref state);
            signal.Pulse();
        }

        await waiter.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }
}
