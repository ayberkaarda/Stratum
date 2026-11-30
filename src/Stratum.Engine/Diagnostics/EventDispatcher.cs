using System.Threading.Channels;

namespace Stratum.Engine.Diagnostics;

/// <summary>
/// Stamps engine events and delivers them to the configured listener on one background consumer, off every storage
/// path (ARCHITECTURE.md 13).
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Publish"/> takes a short private lock to assign the next identifier and enqueue in the same order, so
/// delivered events are strictly increasing in <see cref="EngineEvent.Id"/>. The queue is bounded and drops the oldest
/// event when full; dropped events keep their identifiers, so gaps are detectable. A slow or throwing listener never
/// blocks or fails a producer: exceptions are caught, counted as background errors and retained as
/// <see cref="LastListenerError"/>, and never become events themselves. Without a listener events are numbered and
/// discarded without being counted as dropped.
/// </para>
/// <para>The class is fully thread-safe.</para>
/// </remarks>
internal sealed class EventDispatcher : IEngineEventSink, IAsyncDisposable
{
    /// <summary>The longest time <see cref="DisposeAsync"/> waits for queued events to be delivered.</summary>
    public static readonly TimeSpan ShutdownDrain = TimeSpan.FromSeconds(5);

    private readonly IEngineEventListener? _listener;
    private readonly string _databaseLabel;
    private readonly Func<ulong> _currentVersionId;
    private readonly EngineMetrics? _metrics;
    private readonly TimeProvider _timeProvider;
    private readonly Channel<EngineEvent>? _channel;
    private readonly Task _consumer = Task.CompletedTask;
    private readonly Lock _gate = new();
    private ulong _lastId;
    private long _dropped;
    private long _unreportedDrops;
    private Task? _disposal;
    private string? _lastListenerError;
    private bool _disposed;
    private volatile bool _abandoned;

    /// <summary>Creates a dispatcher and starts its consumer when a listener is configured.</summary>
    /// <param name="listener">The listener, or <see langword="null"/> to number and discard events.</param>
    /// <param name="capacity">The queue capacity, at least one.</param>
    /// <param name="databaseLabel">The label stamped on every event.</param>
    /// <param name="currentVersionId">Reads the published version identifier at publication time.</param>
    /// <param name="metrics">The metrics that count drops and background errors, or <see langword="null"/>.</param>
    /// <param name="timeProvider">The clock for timestamps and the shutdown deadline.</param>
    /// <exception cref="ArgumentNullException">A required argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="capacity"/> is below one.</exception>
    public EventDispatcher(
        IEngineEventListener? listener,
        int capacity,
        string databaseLabel,
        Func<ulong> currentVersionId,
        EngineMetrics? metrics,
        TimeProvider timeProvider)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        ArgumentNullException.ThrowIfNull(databaseLabel);
        ArgumentNullException.ThrowIfNull(currentVersionId);
        ArgumentNullException.ThrowIfNull(timeProvider);
        _listener = listener;
        _databaseLabel = databaseLabel;
        _currentVersionId = currentVersionId;
        _metrics = metrics;
        _timeProvider = timeProvider;
        if (listener is not null)
        {
            _channel = Channel.CreateBounded<EngineEvent>(
                new BoundedChannelOptions(capacity)
                {
                    FullMode = BoundedChannelFullMode.DropOldest,
                    SingleReader = false,
                    SingleWriter = false,
                    AllowSynchronousContinuations = false,
                },
                _ => CountDropped(1));
            _consumer = Task.Run(ConsumeAsync);
        }
    }

    /// <summary>Gets the identifier of the most recently published event; zero before the first.</summary>
    public ulong LastEventId
    {
        get
        {
            lock (_gate)
            {
                return _lastId;
            }
        }
    }

    /// <summary>Gets the number of events dropped by the bounded queue or discarded at shutdown.</summary>
    public long DroppedCount => Interlocked.Read(ref _dropped);

    /// <summary>Gets the most recent listener failure as <c>Type: Message</c>, or <see langword="null"/>.</summary>
    public string? LastListenerError => Volatile.Read(ref _lastListenerError);

    /// <inheritdoc />
    public void Publish(
        EngineEventKind kind,
        JobEventData? job = null,
        StallEventData? stall = null,
        WalRollEventData? walRoll = null,
        ErrorEventData? error = null)
    {
        Validate(kind, job, stall, walRoll, error);
        bool accepted = false;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _lastId++;
            accepted = true;
            if (_channel is not null)
            {
                var value = new EngineEvent(
                    _lastId,
                    _timeProvider.GetUtcNow(),
                    _databaseLabel,
                    _currentVersionId(),
                    kind,
                    job,
                    stall,
                    walRoll,
                    error);
                _channel.Writer.TryWrite(value);
            }
        }

        // Metric observers run outside the gate: they can neither stall other producers nor re-enter Publish while
        // an identifier is being assigned.
        if (accepted && kind == EngineEventKind.BackgroundError)
        {
            _metrics?.RecordBackgroundError();
        }

        ReportDrops();
    }

    /// <summary>Stops accepting events, delivers queued events for at most <see cref="ShutdownDrain"/> and discards
    /// the rest. Idempotent: every caller, including concurrent ones, awaits the same drain. Listener failures never
    /// escape.</summary>
    /// <returns>A task that completes when the drain has finished or timed out.</returns>
    public ValueTask DisposeAsync()
    {
        Task disposal;
        lock (_gate)
        {
            if (_disposal is null)
            {
                _disposed = true;
                _disposal = DrainAsync();
            }

            disposal = _disposal;
        }

        return new ValueTask(disposal);
    }

    private async Task DrainAsync()
    {
        if (_channel is null)
        {
            return;
        }

        _channel.Writer.TryComplete();
        try
        {
            await _consumer.WaitAsync(ShutdownDrain, _timeProvider).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _abandoned = true;
            DiscardQueued();
        }

        ReportDrops();
    }

    private static void Validate(
        EngineEventKind kind,
        JobEventData? job,
        StallEventData? stall,
        WalRollEventData? walRoll,
        ErrorEventData? error)
    {
        bool valid = kind switch
        {
            EngineEventKind.FlushBegin or EngineEventKind.FlushEnd
                or EngineEventKind.CompactionBegin or EngineEventKind.CompactionEnd
                => job is not null && stall is null && walRoll is null && error is null,
            EngineEventKind.StallChanged => stall is not null && job is null && walRoll is null && error is null,
            EngineEventKind.WalRolled => walRoll is not null && job is null && stall is null && error is null,
            EngineEventKind.BackgroundError => error is not null && job is null && stall is null && walRoll is null,
            _ => false,
        };
        if (!valid)
        {
            throw new ArgumentException($"The payloads do not match the event kind {kind}.", nameof(kind));
        }
    }

    private async Task ConsumeAsync()
    {
        ChannelReader<EngineEvent> reader = _channel!.Reader;
        while (await reader.WaitToReadAsync().ConfigureAwait(false))
        {
            while (reader.TryRead(out EngineEvent? value))
            {
                if (_abandoned)
                {
                    CountDropped(1);
                    ReportDrops();
                    continue;
                }

                try
                {
                    _listener!.OnEvent(value);
                }
                catch (Exception exception)
                {
                    _metrics?.RecordBackgroundError();
                    Volatile.Write(ref _lastListenerError, $"{exception.GetType().Name}: {exception.Message}");
                }
            }
        }
    }

    private void DiscardQueued()
    {
        while (_channel!.Reader.TryRead(out _))
        {
            CountDropped(1);
        }

    }

    private void CountDropped(long count)
    {
        Interlocked.Add(ref _dropped, count);
        Interlocked.Add(ref _unreportedDrops, count);
    }

    private void ReportDrops()
    {
        long count = Interlocked.Exchange(ref _unreportedDrops, 0);
        if (count > 0)
        {
            _metrics?.RecordEventsDropped(count);
        }
    }
}
