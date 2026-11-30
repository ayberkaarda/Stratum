namespace Stratum.Engine.Tests.Primitives;

/// <summary>
/// Runs a single writer against concurrent readers in lock-stepped stages so that reads provably overlap
/// in-progress publication.
/// </summary>
/// <remarks>
/// Every stage has three phases separated by a barrier:
/// (1) each reader takes an observation of the previous stage end before the writer may begin the stage;
/// (2) the writer publishes up to the partial point and may not continue until every reader has observed
/// exactly that partial state, i.e. while the stage is still in progress;
/// (3) the writer completes the stage while readers keep reading until they observe its end.
/// A failing reader cancels the run and its exception is rethrown by <see cref="RunAsync"/>.
/// </remarks>
internal static class StagedPublication
{
    private static readonly TimeSpan PhaseTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Runs the stages.</summary>
    /// <param name="readerCount">The number of reader threads.</param>
    /// <param name="stages">Strictly increasing partial and end points; each partial lies strictly inside its stage.</param>
    /// <param name="publishThrough">Writer action that publishes every element up to and including the given point.</param>
    /// <param name="observe">Reader function that validates the visible state and returns the published point.</param>
    /// <returns>A task that completes when the writer and every reader have finished all stages.</returns>
    public static async Task RunAsync(
        int readerCount,
        IReadOnlyList<(int Partial, int End)> stages,
        Action<int> publishThrough,
        Func<int> observe)
    {
        using var cancellation = new CancellationTokenSource();
        using var barrier = new Barrier(readerCount + 1);

        var readers = new Task[readerCount];
        for (int reader = 0; reader < readers.Length; reader++)
        {
            readers[reader] = Task.Factory.StartNew(
                () => Read(stages, observe, barrier, cancellation),
                cancellation.Token,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
        }

        foreach ((int partial, int end) in stages)
        {
            await ArriveAsWriterAsync(barrier, readers, $"before stage {end}", cancellation.Token);
            publishThrough(partial);
            await ArriveAsWriterAsync(barrier, readers, $"at partial point {partial}", cancellation.Token);
            publishThrough(end);
            await ArriveAsWriterAsync(barrier, readers, $"at stage end {end}", cancellation.Token);
        }

        await Task.WhenAll(readers);
    }

    private static void Read(
        IReadOnlyList<(int Partial, int End)> stages,
        Func<int> observe,
        Barrier barrier,
        CancellationTokenSource cancellation)
    {
        try
        {
            int previousEnd = 0;
            foreach ((int partial, int end) in stages)
            {
                Expect(observe(), previousEnd, "before the stage began");
                ArriveAsReader(barrier, end, cancellation.Token);

                Expect(ReadUntil(partial, observe, cancellation.Token), partial, "while the stage was in progress");
                ArriveAsReader(barrier, end, cancellation.Token);

                Expect(ReadUntil(end, observe, cancellation.Token), end, "at the stage end");
                ArriveAsReader(barrier, end, cancellation.Token);
                previousEnd = end;
            }
        }
        catch (Exception)
        {
            cancellation.Cancel();
            throw;
        }
    }

    private static int ReadUntil(int target, Func<int> observe, CancellationToken token)
    {
        int seen;
        do
        {
            token.ThrowIfCancellationRequested();
            seen = observe();
        }
        while (seen < target);

        return seen;
    }

    private static void Expect(int seen, int expected, string phase)
    {
        if (seen != expected)
        {
            throw new InvalidOperationException($"Observed {seen} instead of {expected} {phase}.");
        }
    }

    private static void ArriveAsReader(Barrier barrier, int stageEnd, CancellationToken token)
    {
        if (!barrier.SignalAndWait(PhaseTimeout, token))
        {
            throw new TimeoutException($"The writer stalled in stage {stageEnd}.");
        }
    }

    private static async Task ArriveAsWriterAsync(Barrier barrier, Task[] readers, string phase, CancellationToken token)
    {
        try
        {
            if (!barrier.SignalAndWait(PhaseTimeout, token))
            {
                throw new TimeoutException($"Readers did not arrive {phase}.");
            }
        }
        catch (OperationCanceledException)
        {
            // A reader failed and cancelled the run; surface its exception.
            await Task.WhenAll(readers);
            throw;
        }
    }
}
