using System.Threading.Tasks.Sources;

namespace Stratum.Engine.Write;

/// <summary>
/// An allocation-free auto-reset signal with a single waiter: the writer loop waits on it when both of its channels
/// are empty, and every producer sets it after enqueueing work.
/// </summary>
/// <remarks>
/// Signals coalesce: any number of <see cref="Set"/> calls before or during a wait end that one wait, and a signal
/// that arrives while nobody waits ends the next wait at once. The waiter must check for work after a wait ends and
/// before it waits again, so no signal is lost. The waiter's continuation is queued, never run inline on the setting
/// thread. Only one wait may be outstanding at a time.
/// </remarks>
internal sealed class WakeSignal : IValueTaskSource
{
    private const int Idle = 0;
    private const int Signaled = 1;
    private const int Waiting = 2;

    private ManualResetValueTaskSourceCore<bool> _core;
    private int _state;

    /// <summary>Initializes a new, unsignaled instance.</summary>
    public WakeSignal() => _core.RunContinuationsAsynchronously = true;

    /// <summary>Waits until the next signal; consumes a pending signal at once.</summary>
    /// <returns>A task that completes at the signal; awaited exactly once.</returns>
    public ValueTask WaitAsync()
    {
        if (Interlocked.CompareExchange(ref _state, Idle, Signaled) == Signaled)
        {
            return ValueTask.CompletedTask;
        }

        // No setter touches the core while the state is not Waiting, so it can be reset here.
        _core.Reset();
        if (Interlocked.CompareExchange(ref _state, Waiting, Idle) != Idle)
        {
            // A signal arrived between the two steps: consume it.
            Volatile.Write(ref _state, Idle);
            return ValueTask.CompletedTask;
        }

        return new ValueTask(this, _core.Version);
    }

    /// <summary>Signals the waiter, or the next wait when nobody waits.</summary>
    public void Set()
    {
        while (true)
        {
            int state = Volatile.Read(ref _state);
            if (state == Signaled)
            {
                return;
            }

            if (state == Idle)
            {
                if (Interlocked.CompareExchange(ref _state, Signaled, Idle) == Idle)
                {
                    return;
                }

                continue;
            }

            if (Interlocked.CompareExchange(ref _state, Idle, Waiting) == Waiting)
            {
                _core.SetResult(true);
                return;
            }
        }
    }

    /// <inheritdoc/>
    public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

    /// <inheritdoc/>
    public void OnCompleted(
        Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
        _core.OnCompleted(continuation, state, token, flags);

    /// <inheritdoc/>
    public void GetResult(short token) => _core.GetResult(token);
}
