using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

namespace Stratum.Engine.Tests;

/// <summary>Measures steady-state managed allocation of a loop body on a dedicated thread.</summary>
/// <remarks>
/// <para>
/// A loop measured on its first execution can observe one-time runtime work on the measuring thread: compilation of
/// callees and of the loop itself, type loading and static initializers. Warm-up passes run the identical loop method
/// first, on the same dedicated thread, so measured passes execute only code that is already compiled and
/// initialized, and no work scheduled by the test framework shares the thread.
/// </para>
/// <para>
/// <see cref="GC.GetAllocatedBytesForCurrentThread"/> also counts the unused rest of the thread's allocation context
/// when the runtime retires that context on its own, for example during a collection triggered by another thread.
/// Under the parallel test load this was observed as a constant few kilobytes (always less than one 8 KiB allocation
/// quantum) in about one of a hundred identical passes, with or without a collection. Every pass performs identical,
/// deterministic work on identically prepared state, so an allocation by the code under test recurs in every pass,
/// whereas that accounting artifact does not. The result is therefore the smallest allocation over up to
/// <see cref="MaxMeasuredPasses"/> measured passes, which is zero exactly when the measured code path allocates
/// nothing.
/// </para>
/// </remarks>
internal static class AllocationMeter
{
    private const int MaxMeasuredPasses = 20;

    /// <summary>Measures a loop over shared state.</summary>
    internal static long MeasureSteadyState(Action<int> body, int iterations, int warmupPasses = 3) =>
        MeasureSteadyState(_ => body, iterations, warmupPasses);

    /// <summary>Measures a loop whose state is rebuilt, outside the measurement, before every pass.</summary>
    /// <param name="prepare">Builds the state of a pass and returns its loop body.</param>
    /// <param name="iterations">The number of body invocations per pass.</param>
    /// <param name="warmupPasses">The number of unmeasured passes.</param>
    /// <returns>The smallest number of bytes allocated by a measured pass.</returns>
    internal static long MeasureSteadyState(Func<int, Action<int>> prepare, int iterations, int warmupPasses = 3)
    {
        long allocated = long.MaxValue;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                int pass = 0;
                for (; pass < warmupPasses; pass++)
                {
                    Run(prepare(pass), iterations);
                }

                for (int measured = 0; measured < MaxMeasuredPasses && allocated != 0; measured++, pass++)
                {
                    allocated = Math.Min(allocated, Run(prepare(pass), iterations));
                }
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        })
        {
            IsBackground = true,
            Name = "allocation-meter",
        };

        // Do not inherit test execution context, including AsyncLocal callbacks and framework scheduling state.
        // A dedicated thread never services thread-pool work or timers; the isolated collection excludes listeners
        // installed by other tests, whose synchronous instrument callbacks would otherwise run inside the loop.
        thread.UnsafeStart();
        Assert.True(thread.Join(TimeSpan.FromMinutes(2)), "The measured loop did not finish.");
        if (failure is not null)
        {
            ExceptionDispatchInfo.Throw(failure);
        }

        return allocated;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long Run(Action<int> body, int iterations)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < iterations; index++)
        {
            body(index);
        }

        return GC.GetAllocatedBytesForCurrentThread() - before;
    }
}
