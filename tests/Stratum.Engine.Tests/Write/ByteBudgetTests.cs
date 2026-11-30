using Stratum.Engine.Write;

namespace Stratum.Engine.Tests.Write;

public sealed class ByteBudgetTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void Arguments_are_validated()
    {
        Assert.Throws<ArgumentOutOfRangeException>("capacity", () => new ByteBudget(0));
        var budget = new ByteBudget(10);
        Assert.Throws<ArgumentOutOfRangeException>("bytes", () => { _ = budget.AcquireAsync(0, Token).AsTask(); });
        Assert.Throws<ArgumentOutOfRangeException>("bytes", () => budget.Release(0));
        Assert.Throws<ArgumentOutOfRangeException>("bytes", () => budget.Release(1));
        Assert.Equal(10, budget.Capacity);
    }

    [Fact]
    public async Task Grants_within_capacity_and_queues_beyond_it_in_order()
    {
        var budget = new ByteBudget(10);
        Assert.True(budget.AcquireAsync(6, Token).AsTask().IsCompletedSuccessfully);
        Assert.True(budget.AcquireAsync(4, Token).AsTask().IsCompletedSuccessfully);
        Assert.Equal(10, budget.InUse);

        Task first = budget.AcquireAsync(5, Token).AsTask();
        Task second = budget.AcquireAsync(1, Token).AsTask();
        Assert.Equal(2, budget.WaiterCount);
        Assert.False(first.IsCompleted);

        // The small second request fits after the first release but must not overtake the queue head.
        budget.Release(4);
        Assert.False(first.IsCompleted);
        Assert.False(second.IsCompleted);

        budget.Release(6);
        await first;
        await second;
        Assert.Equal(6, budget.InUse);
        Assert.Equal(0, budget.WaiterCount);
    }

    [Fact]
    public async Task Oversized_request_waits_for_exclusive_admission()
    {
        var budget = new ByteBudget(10);
        await budget.AcquireAsync(3, Token);
        Task oversized = budget.AcquireAsync(25, Token).AsTask();
        Task behind = budget.AcquireAsync(1, Token).AsTask();
        Assert.False(oversized.IsCompleted);

        budget.Release(3);
        await oversized;
        Assert.Equal(25, budget.InUse);
        Assert.False(behind.IsCompleted);

        budget.Release(25);
        await behind;
        Assert.Equal(1, budget.InUse);

        // With nothing in use an oversized request is granted at once.
        budget.Release(1);
        Assert.True(budget.AcquireAsync(11, Token).AsTask().IsCompletedSuccessfully);
    }

    [Fact]
    public async Task Cancellation_removes_a_waiter_and_lets_the_next_one_proceed()
    {
        var budget = new ByteBudget(10);
        await budget.AcquireAsync(8, Token);
        using var cancellation = new CancellationTokenSource();
        Task head = budget.AcquireAsync(5, cancellation.Token).AsTask();
        Task next = budget.AcquireAsync(2, Token).AsTask();
        Assert.False(next.IsCompleted);

        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => head);
        await next;
        Assert.Equal(10, budget.InUse);
        Assert.Equal(0, budget.WaiterCount);
    }

    [Fact]
    public async Task Cancellation_after_the_grant_has_no_effect()
    {
        var budget = new ByteBudget(4);
        await budget.AcquireAsync(4, Token);
        using var cancellation = new CancellationTokenSource();
        Task waiter = budget.AcquireAsync(4, cancellation.Token).AsTask();
        budget.Release(4);
        await waiter;
        await cancellation.CancelAsync();
        Assert.Equal(4, budget.InUse);
    }

    [Fact]
    public async Task Canceled_token_fails_without_queueing()
    {
        var budget = new ByteBudget(4);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => budget.AcquireAsync(1, cancellation.Token).AsTask());
        Assert.Equal(0, budget.InUse);
        Assert.Equal(0, budget.WaiterCount);
    }
}
