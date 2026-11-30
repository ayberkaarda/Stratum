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
/// </remarks>
internal sealed class ChangeSignal
{
    private TaskCompletionSource _source = CreateSource();

    /// <summary>Gets the task that completes at the next <see cref="Pulse"/>.</summary>
    public Task Next => Volatile.Read(ref _source).Task;

    /// <summary>Completes the current <see cref="Next"/> task and starts a new one.</summary>
    public void Pulse() => Interlocked.Exchange(ref _source, CreateSource()).TrySetResult();

    private static TaskCompletionSource CreateSource() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
