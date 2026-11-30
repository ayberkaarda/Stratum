using Stratum.Engine.Version;

namespace Stratum.Engine.Compaction;

/// <summary>
/// The single compaction worker of a database (ARCHITECTURE.md 8.2 and 8.3): automatic leveled compaction and
/// progressive manual range compaction, one job at a time.
/// </summary>
/// <remarks>
/// <para>
/// Inputs, the version reference and the retention boundary are captured together under the coordinator's metadata
/// lock; the job runs outside every lock. Automatic level-0 work (score at least 1) preempts queued manual steps
/// between installations. After every installation the automatic picker runs again.
/// </para>
/// <para>
/// A job failure other than cancellation publishes <see cref="EngineEventKind.CompactionEnd"/> with
/// <see cref="JobStatus.Failed"/>, then <see cref="EngineEventKind.BackgroundError"/>, reports the failure through
/// <see cref="BackgroundJobContext.ReportFailure"/> and stops the worker (fail-stop). Disposal cancels a job that has
/// not reached its installation and waits for one that has. Lock order: metadata lock, then this worker's leaf gate.
/// </para>
/// </remarks>
internal sealed class CompactionWorker : IAsyncDisposable
{
    private readonly BackgroundJobContext _context;
    private readonly CompactionPicker _picker;
    private readonly ChangeSignal _wake = new();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly TaskCompletionSource _stopping = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _gate = new();
    private readonly Queue<ManualRequest> _manual = new();
    private readonly Task _loop;
    private Task? _disposal;
    private Exception? _failure;
    private bool _automatic;
    private bool _disposed;
    private long _lastJobId;

    /// <summary>Initializes the worker and starts its loop; the coordinator must already be started.</summary>
    /// <param name="context">The job context.</param>
    public CompactionWorker(BackgroundJobContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
        _picker = new CompactionPicker(context.Options, context.Comparer);
        _loop = Task.Run(RunAsync);
    }

    /// <summary>Gets the picker used by this worker.</summary>
    internal CompactionPicker Picker => _picker;

    /// <summary>Requests an automatic pick; coalescing and non-blocking. Ignored after a failure or disposal.</summary>
    public void ScheduleAutomatic()
    {
        lock (_gate)
        {
            if (_disposed || _failure is not null)
            {
                return;
            }

            _automatic = true;
        }

        _wake.Pulse();
    }

    /// <summary>Compacts every level from 0 to 5 over the half-open user-key range <c>[start, end)</c> toward
    /// level 6, refreshing the selection after each installation.</summary>
    /// <param name="start">The inclusive lower end, or <see langword="null"/> for unbounded.</param>
    /// <param name="end">The exclusive upper end, or <see langword="null"/> for unbounded.</param>
    /// <param name="ct">Stops scheduling further steps and discards an uninstalled output; installed edits
    /// stay.</param>
    /// <returns>A task that completes once level 5 to level 6 has been considered.</returns>
    /// <exception cref="StratumException"><see cref="StratumErrorCode.BackgroundFailure"/> after a background
    /// failure; <see cref="StratumErrorCode.Disposed"/> when the worker is disposed first.</exception>
    public Task CompactRangeAsync(byte[]? start, byte[]? end, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
        {
            return Task.FromCanceled(ct);
        }

        ManualRequest request;
        lock (_gate)
        {
            if (_disposed)
            {
                return Task.FromException(CreateDisposed());
            }

            if (_failure is not null)
            {
                return Task.FromException(CreateFailure(_failure));
            }

            if (end is { Length: 0 }
                || (start is { Length: > 0 } && end is not null && _context.Comparer.UserComparer.Compare(start, end) >= 0))
            {
                return Task.CompletedTask;
            }

            request = new ManualRequest(start, end, ct);
            request.Registration = ct.Register(static state => ((ChangeSignal)state!).Pulse(), _wake);
            _manual.Enqueue(request);
        }

        _wake.Pulse();
        return request.Completion.Task;
    }

    /// <summary>Stops the worker: cancels a job before its installation, waits for an installation in progress and
    /// fails outstanding manual requests. Idempotent.</summary>
    /// <returns>A task that completes when the loop has stopped.</returns>
    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _disposed = true;
            _disposal ??= DisposeCoreAsync();
            return new ValueTask(_disposal);
        }
    }

    /// <summary>Reserves the next job identifier, shared by flush and compaction jobs of this database.</summary>
    /// <returns>An increasing identifier starting at 1.</returns>
    internal ulong NextJobId() => (ulong)Interlocked.Increment(ref _lastJobId);

    private async Task DisposeCoreAsync()
    {
        await _shutdown.CancelAsync().ConfigureAwait(false);
        _stopping.TrySetResult();
        await _loop.ConfigureAwait(false);
        _shutdown.Dispose();
    }

    private async Task RunAsync()
    {
        while (!_shutdown.IsCancellationRequested)
        {
            Task wake = _wake.Next;
            Step step = Pick();
            if (step.Stop)
            {
                break;
            }

            if (step.Plan is null)
            {
                await Task.WhenAny(wake, _stopping.Task).ConfigureAwait(false);
                continue;
            }

            Run(step);
        }

        FailOutstanding();
    }

    private Step Pick()
    {
        try
        {
            lock (_context.Versions.MetadataLock)
            {
                Exception? coordinatorFailure = _context.Versions.Failure;
                if (coordinatorFailure is not null)
                {
                    lock (_gate)
                    {
                        _failure ??= coordinatorFailure;
                    }

                    return new Step(null, null, null, 0, Stop: true);
                }

                LsmVersion current = _context.Versions.CurrentVersion;
                CompactionPlan? plan = null;
                ManualRequest? manual = null;
                lock (_gate)
                {
                    if (_failure is not null)
                    {
                        return new Step(null, null, null, 0, Stop: true);
                    }

                    if (_picker.GetScore(current, 0) >= 1)
                    {
                        plan = _picker.PickAutomatic(current);
                    }

                    while (plan is null && _manual.TryPeek(out ManualRequest? request))
                    {
                        if (request.Token.IsCancellationRequested)
                        {
                            _manual.Dequeue();
                            request.Complete(canceled: true);
                        }
                        else if (request.Level >= LsmVersion.MaxLevel)
                        {
                            _manual.Dequeue();
                            request.Complete(canceled: false);
                        }
                        else
                        {
                            plan = _picker.PickRange(current, request.Level, request.Start, request.End);
                            if (plan is null)
                            {
                                request.Level++;
                            }
                            else
                            {
                                manual = request;
                            }
                        }
                    }

                    if (plan is null && _automatic)
                    {
                        plan = _picker.PickAutomatic(current);
                        _automatic = plan is not null;
                    }
                }

                if (plan is null)
                {
                    return new Step(null, null, null, 0, Stop: false);
                }

                current.Acquire();
                try
                {
                    return new Step(current, plan, manual, _context.OldestRetainedSequence(), Stop: false);
                }
                catch
                {
                    current.Release();
                    throw;
                }
            }
        }
        catch (Exception error)
        {
            Fail(error);
            return new Step(null, null, null, 0, Stop: true);
        }
    }

    private void Run(Step step)
    {
        CompactionPlan plan = step.Plan!;
        LsmVersion version = step.Version!;
        ulong jobId = NextJobId();
        long started = _context.TimeProvider.GetTimestamp();
        var inputs = new List<FileDescription>(plan.Inputs.Count + plan.NextLevelInputs.Count);
        long inputBytes = JobEvents.Describe(plan.Inputs, plan.Level, inputs)
            + JobEvents.Describe(plan.NextLevelInputs, plan.OutputLevel, inputs);
        _context.Events.Publish(EngineEventKind.CompactionBegin,
            job: new JobEventData(jobId, JobStatus.Running, inputs, [], inputBytes, 0, TimeSpan.Zero));
        CancellationTokenSource? linked = step.Manual is null
            ? null
            : CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token, step.Manual.Token);
        CancellationToken ct = linked?.Token ?? _shutdown.Token;
        try
        {
            IReadOnlyList<FileMetadata> outputs = CompactionJob.Execute(
                _context, version, plan, step.Boundary, _picker.MaxGrandparentOverlapBytes, ct);
            var described = new List<FileDescription>(outputs.Count);
            long outputBytes = JobEvents.Describe(outputs, plan.OutputLevel, described);
            if (!plan.IsTrivialMove)
            {
                _context.Metrics?.RecordCompaction(inputBytes, outputBytes);
            }

            _context.Events.Publish(EngineEventKind.CompactionEnd, job: new JobEventData(jobId, JobStatus.Succeeded,
                inputs, described, inputBytes, outputBytes, _context.TimeProvider.GetElapsedTime(started)));
            lock (_gate)
            {
                _automatic = true;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _context.Events.Publish(EngineEventKind.CompactionEnd, job: new JobEventData(jobId, JobStatus.Canceled,
                inputs, [], inputBytes, 0, _context.TimeProvider.GetElapsedTime(started)));
        }
        catch (Exception error)
        {
            _context.Events.Publish(EngineEventKind.CompactionEnd, job: new JobEventData(jobId, JobStatus.Failed,
                inputs, [], inputBytes, 0, _context.TimeProvider.GetElapsedTime(started)));
            Fail(error);
        }
        finally
        {
            linked?.Dispose();
            version.Release();
        }
    }

    private void Fail(Exception error)
    {
        _context.Events.Publish(EngineEventKind.BackgroundError,
            error: JobEvents.Error(JobEvents.CompactionOperation, error));
        lock (_gate)
        {
            _failure ??= error;
        }

        _context.ReportFailure(error);
    }

    private void FailOutstanding()
    {
        ManualRequest[] outstanding;
        Exception? failure;
        lock (_gate)
        {
            outstanding = [.. _manual];
            _manual.Clear();
            failure = _failure;
        }

        foreach (ManualRequest request in outstanding)
        {
            if (failure is not null)
            {
                request.Fail(CreateFailure(failure));
            }
            else if (request.Token.IsCancellationRequested)
            {
                request.Complete(canceled: true);
            }
            else
            {
                request.Fail(CreateDisposed());
            }
        }
    }

    private static StratumException CreateFailure(Exception failure) =>
        new(StratumErrorCode.BackgroundFailure, "Background compaction stopped after a failure.", failure);

    private static StratumException CreateDisposed() =>
        new(StratumErrorCode.Disposed, "The compaction worker is shutting down or disposed.");

    private readonly record struct Step(
        LsmVersion? Version, CompactionPlan? Plan, ManualRequest? Manual, ulong Boundary, bool Stop);

    /// <summary>One queued manual range compaction and its progress through the levels.</summary>
    private sealed class ManualRequest(byte[]? start, byte[]? end, CancellationToken token)
    {
        public byte[] Start { get; } = start ?? [];

        public byte[] End { get; } = end ?? [];

        public CancellationToken Token { get; } = token;

        public int Level { get; set; }

        public CancellationTokenRegistration Registration { get; set; }

        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Complete(bool canceled)
        {
            if (canceled ? Completion.TrySetCanceled(Token) : Completion.TrySetResult())
            {
                Registration.Dispose();
            }
        }

        public void Fail(Exception error)
        {
            if (Completion.TrySetException(error))
            {
                Registration.Dispose();
            }
        }
    }
}
