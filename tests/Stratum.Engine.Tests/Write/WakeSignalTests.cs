using System.Threading.Tasks.Sources;
using Stratum.Engine.Write;

namespace Stratum.Engine.Tests.Write;

public sealed class WakeSignalTests
{
    [Fact]
    public async Task A_signal_before_the_wait_ends_it_at_once_and_signals_coalesce()
    {
        var signal = new WakeSignal();
        signal.Set();
        signal.Set();

        ValueTask first = signal.WaitAsync();
        Assert.True(first.IsCompleted);
        await first;

        ValueTask second = signal.WaitAsync();
        Assert.False(second.IsCompleted);
        signal.Set();
        await second.AsTask().WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        ValueTask third = signal.WaitAsync();
        Assert.False(third.IsCompleted);
        signal.Set();
        await third.AsTask().WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task A_waiter_that_checks_before_waiting_never_misses_work()
    {
        const int Items = 20_000;
        var signal = new WakeSignal();
        int produced = 0;
        int consumed = 0;
        var consumer = Task.Run(async () =>
        {
            while (Volatile.Read(ref consumed) < Items)
            {
                int available = Volatile.Read(ref produced);
                if (available > consumed)
                {
                    Volatile.Write(ref consumed, available);
                    continue;
                }

                await signal.WaitAsync();
            }
        }, TestContext.Current.CancellationToken);

        var producers = new Task[4];
        for (int index = 0; index < producers.Length; index++)
        {
            producers[index] = Task.Run(() =>
            {
                for (int item = 0; item < Items / producers.Length; item++)
                {
                    Interlocked.Increment(ref produced);
                    signal.Set();
                }
            }, TestContext.Current.CancellationToken);
        }

        await Task.WhenAll(producers);
        await consumer.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Assert.Equal(Items, Volatile.Read(ref consumed));
    }

    [Fact]
    public async Task A_pooled_request_blocks_an_early_result_call_until_completion_and_is_reused()
    {
        var pool = new WriteRequestPool(1);
        WriteRequest request = pool.Rent(new byte[16], 16, 1, SyncMode.None, 0);
        short token = request.Version;
        Assert.Equal(ValueTaskSourceStatus.Pending, request.GetStatus(token));
        var blocked = new Thread(() => request.GetResult(token)) { IsBackground = true };
        blocked.Start();
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.True(blocked.IsAlive);

        Assert.True(request.TryMarkFinished());
        request.Complete(null);
        await Task.Run(() => Assert.True(blocked.Join(TimeSpan.FromSeconds(10))), TestContext.Current.CancellationToken);

        WriteRequest reused = pool.Rent(new byte[8], 8, 1, SyncMode.Always, 0);
        Assert.Same(request, reused);
        Assert.NotEqual(token, reused.Version);
        Assert.Equal(SyncMode.Always, reused.Mode);
        Assert.True(reused.TryMarkFinished());
        reused.Complete(new InvalidOperationException("failed"));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await reused.Task);
    }
}
