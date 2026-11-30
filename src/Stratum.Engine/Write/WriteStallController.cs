using Stratum.Engine.Diagnostics;
using Stratum.Engine.Version;

namespace Stratum.Engine.Write;

/// <summary>
/// Write backpressure (ARCHITECTURE.md 10): classifies the pressure as Normal, Slowdown or Stopped, raises the
/// transition events and metrics, and tells the writer loop what to do with the next request.
/// </summary>
/// <remarks>
/// <see cref="Evaluate"/> and <see cref="Close"/> belong to the single writer loop; <see cref="State"/> may be read
/// from any thread. The controller never waits itself: on <see cref="StallAction.Wait"/> the caller reads the change
/// signal before evaluating again, so no wake-up is lost.
/// </remarks>
internal sealed class WriteStallController
{
    /// <summary>The reason of a transition into the slowdown state.</summary>
    public const string ReasonL0Slowdown = "l0-slowdown";

    /// <summary>The reason of a transition into the stopped state because of level-0 files.</summary>
    public const string ReasonL0Stop = "l0-stop";

    /// <summary>The reason of a transition into the stopped state because of immutable MemTables.</summary>
    public const string ReasonMemTableLimit = "memtable-limit";

    /// <summary>The reason of a transition back to the normal state.</summary>
    public const string ReasonCleared = "cleared";

    private readonly int _slowdownTrigger;
    private readonly int _stopTrigger;
    private readonly int _maxImmutable;
    private readonly TimeSpan _slowdown;
    private readonly Func<StallInputs> _sample;
    private readonly IEngineEventSink? _events;
    private readonly EngineMetrics? _metrics;
    private readonly TimeProvider _timeProvider;
    private int _state;
    private long _enteredAt;
    private bool _closed;

    /// <summary>Creates a controller in the normal state.</summary>
    /// <param name="options">The thresholds and the slowdown delay.</param>
    /// <param name="sample">Reads the current pressure; called once per evaluation on the writer loop.</param>
    /// <param name="events">The event sink, or <see langword="null"/>.</param>
    /// <param name="metrics">The metrics, or <see langword="null"/>.</param>
    /// <param name="timeProvider">The clock for stall durations.</param>
    /// <exception cref="ArgumentNullException">A required argument is <see langword="null"/>.</exception>
    public WriteStallController(
        StratumOptions options,
        Func<StallInputs> sample,
        IEngineEventSink? events,
        EngineMetrics? metrics,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(sample);
        ArgumentNullException.ThrowIfNull(timeProvider);
        _slowdownTrigger = options.L0SlowdownTrigger;
        _stopTrigger = options.L0StopTrigger;
        _maxImmutable = options.MaxImmutableMemTables;
        _slowdown = options.WriteSlowdown;
        _sample = sample;
        _events = events;
        _metrics = metrics;
        _timeProvider = timeProvider;
    }

    /// <summary>Gets the current state.</summary>
    public StallState State => (StallState)Volatile.Read(ref _state);

    /// <summary>Samples the pressure, applies any state transition and decides the next step.</summary>
    /// <param name="delay">The delay to apply once for <see cref="StallAction.Delay"/>, otherwise zero.</param>
    /// <returns>The action for the next user request.</returns>
    public StallAction Evaluate(out TimeSpan delay)
    {
        delay = TimeSpan.Zero;
        StallInputs inputs = _sample();
        if (inputs.Failure is not null)
        {
            return StallAction.Fail;
        }

        string reason;
        StallState target;
        if (inputs.ImmutableMemTableCount >= _maxImmutable)
        {
            target = StallState.Stopped;
            reason = ReasonMemTableLimit;
        }
        else if (inputs.L0FileCount >= _stopTrigger)
        {
            target = StallState.Stopped;
            reason = ReasonL0Stop;
        }
        else if (inputs.L0FileCount >= _slowdownTrigger)
        {
            target = StallState.Slowdown;
            reason = ReasonL0Slowdown;
        }
        else
        {
            target = StallState.Normal;
            reason = ReasonCleared;
        }

        StallState current = State;
        if (target != current)
        {
            Transition(current, target, reason);
        }

        switch (target)
        {
            case StallState.Stopped:
                return StallAction.Wait;
            case StallState.Slowdown when _slowdown > TimeSpan.Zero:
                delay = _slowdown;
                return StallAction.Delay;
            default:
                return StallAction.Proceed;
        }
    }

    /// <summary>
    /// Admits one user request: evaluates, charges the slowdown delay once, and while stopped waits for
    /// <paramref name="changed"/> and evaluates again.
    /// </summary>
    /// <param name="changed">The signal pulsed after every publication, installation and fault.</param>
    /// <param name="ct">Cancels a wait or delay.</param>
    /// <returns><see cref="StallAction.Proceed"/> once the request may be applied, or <see cref="StallAction.Fail"/>.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was canceled.</exception>
    public async ValueTask<StallAction> AdmitAsync(ChangeSignal changed, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(changed);
        bool delayed = false;
        while (true)
        {
            Task next = changed.Next;
            StallAction action = Evaluate(out TimeSpan delay);
            switch (action)
            {
                case StallAction.Wait:
                    await next.WaitAsync(ct).ConfigureAwait(false);
                    break;
                case StallAction.Delay when delayed:
                    return StallAction.Proceed;
                case StallAction.Delay:
                    await Task.Delay(delay, _timeProvider, ct).ConfigureAwait(false);
                    delayed = true;
                    break;
                default:
                    return action;
            }
        }
    }

    /// <summary>Accounts the duration of a still-open slowdown or stop interval; idempotent.</summary>
    public void Close()
    {
        if (_closed)
        {
            return;
        }

        _closed = true;
        AccountLeaving(State);
    }

    private void Transition(StallState previous, StallState next, string reason)
    {
        AccountLeaving(previous);
        Volatile.Write(ref _state, (int)next);
        _enteredAt = _timeProvider.GetTimestamp();
        _metrics?.RecordStallTransition(reason);
        _events?.Publish(EngineEventKind.StallChanged, stall: new StallEventData(previous, next, reason));
    }

    private void AccountLeaving(StallState leaving)
    {
        if (leaving != StallState.Normal)
        {
            _metrics?.RecordStallDuration(_timeProvider.GetElapsedTime(_enteredAt).TotalSeconds);
        }
    }
}
