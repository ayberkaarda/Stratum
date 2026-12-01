namespace Stratum.Engine.Version;

/// <summary>
/// A level-free wake-up signal for background progress: every <see cref="Pulse"/> completes the task that waiters
/// obtained before it.
/// </summary>
/// <remarks>
/// Waiters must read <see cref="Next"/> <em>before</em> testing their condition and await it only when the condition
/// does not hold, so a pulse between the test and the wait is never lost:
/// <code>
/// while (true) { Task next = signal.Next; if (Done()) break; await next.WaitAsync(ct); }
/// </code>
/// Continuations run asynchronously, never inline on the pulsing thread. All members are thread-safe and lock-free.
/// The task is created on first observation, so a pulse that nobody waits for (for example the publication of every
/// write group) allocates nothing.
/// </remarks>
internal sealed class ChangeSignal
{
    private TaskCompletionSource? _source;

    /// <summary>Gets the task that completes at the next <see cref="Pulse"/>.</summary>
    public Task Next
    {
        get
        {
            while (true)
            {
                if (Volatile.Read(ref _source) is { } current)
                {
                    return current.Task;
                }

                TaskCompletionSource created = CreateSource();
                if (Interlocked.CompareExchange(ref _source, created, null) is null)
                {
                    return created.Task;
                }
            }
        }
    }

    /// <summary>Completes the current <see cref="Next"/> task, if one was observed; later observers receive a new
    /// one.</summary>
    public void Pulse() => Interlocked.Exchange(ref _source, null)?.TrySetResult();

    private static TaskCompletionSource CreateSource() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
