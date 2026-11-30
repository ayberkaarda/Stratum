using Stratum.Engine.Read;
using Stratum.Engine.SSTable;
using Stratum.Engine.Version;

namespace Stratum.Engine.Compaction;

/// <summary>
/// The single flush worker of a database (ARCHITECTURE.md 8.1): writes the oldest immutable MemTable as a level-0
/// table and installs it, strictly first in, first out, one flush at a time.
/// </summary>
/// <remarks>
/// Each flush reserves a pending output number, writes and syncs the table and its directory entry, installs one edit
/// through <see cref="IVersionCoordinator.LogAndApply"/> (which removes the MemTable from the published view), then
/// releases the pending number and schedules automatic compaction. A failure other than cancellation publishes
/// <see cref="EngineEventKind.FlushEnd"/> with <see cref="JobStatus.Failed"/> and
/// <see cref="EngineEventKind.BackgroundError"/>, reports it and stops the worker; the WAL stays authoritative.
/// </remarks>
internal sealed class FlushWorker : IAsyncDisposable
{
    private readonly BackgroundJobContext _context;
    private readonly CompactionWorker _compaction;
    private readonly ChangeSignal _wake = new();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly TaskCompletionSource _stopping = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _gate = new();
    private readonly Task _loop;
    private Task? _disposal;

    /// <summary>Initializes the worker and starts its loop; the coordinator must already be started.</summary>
    /// <param name="context">The job context.</param>
    /// <param name="compaction">The compaction worker that is scheduled after every flush and issues job
    /// identifiers.</param>
    public FlushWorker(BackgroundJobContext context, CompactionWorker compaction)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(compaction);
        _context = context;
        _compaction = compaction;
        _loop = Task.Run(RunAsync);
    }

    /// <summary>Signals that an immutable MemTable may be pending; coalescing and non-blocking.</summary>
    public void Schedule() => _wake.Pulse();

    /// <summary>Stops the worker: cancels a flush before its installation and waits for an installation in
    /// progress. Idempotent.</summary>
    /// <returns>A task that completes when the loop has stopped.</returns>
    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _disposal ??= DisposeCoreAsync();
            return new ValueTask(_disposal);
        }
    }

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
            MemTableSegment? segment;
            try
            {
                lock (_context.Versions.MetadataLock)
                {
                    if (_context.Versions.Failure is not null)
                    {
                        return;
                    }

                    ReadOnlySpan<MemTableSegment> immutables = _context.Versions.CurrentView.Immutables;
                    segment = immutables.IsEmpty ? null : immutables[^1];
                }
            }
            catch (Exception error)
            {
                ReportFailure(error);
                return;
            }

            if (segment is null)
            {
                await Task.WhenAny(wake, _stopping.Task).ConfigureAwait(false);
            }
            else if (!Flush(segment))
            {
                return;
            }
        }
    }

    private bool Flush(MemTableSegment segment)
    {
        ulong jobId = _compaction.NextJobId();
        long started = _context.TimeProvider.GetTimestamp();
        long inputBytes = segment.Table.ApproximateMemoryUsage;
        CancellationToken ct = _shutdown.Token;
        _context.Events.Publish(EngineEventKind.FlushBegin,
            job: new JobEventData(jobId, JobStatus.Running, [], [], inputBytes, 0, TimeSpan.Zero));
        ulong number = 0;
        try
        {
            number = _context.Versions.AllocatePendingFileNumber();
            FileMetadata? table = FlushJob.WriteLevel0Table(_context.FileSystem, _context.Directory, number,
                segment.Table, TableBuilderOptions.From(_context.Options, _context.TimeProvider.GetUtcNow()), ct);
            var edit = new VersionEdit();
            var outputs = new List<FileDescription>(1);
            long outputBytes = 0;
            if (table is not null)
            {
                edit.AddNewFile(0, table);
                outputs.Add(table.Describe(0));
                outputBytes = table.Size;
            }

            ct.ThrowIfCancellationRequested();
            _context.Versions.LogAndApply(edit, segment);
            _context.Versions.ReleasePendingFileNumber(number);
            number = 0;
            _context.Metrics?.RecordFlush(outputBytes);
            _context.Events.Publish(EngineEventKind.FlushEnd, job: new JobEventData(jobId, JobStatus.Succeeded, [],
                outputs, inputBytes, outputBytes, _context.TimeProvider.GetElapsedTime(started)));
            _compaction.ScheduleAutomatic();
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Release(number);
            _context.Events.Publish(EngineEventKind.FlushEnd, job: new JobEventData(jobId, JobStatus.Canceled, [], [],
                inputBytes, 0, _context.TimeProvider.GetElapsedTime(started)));
            return false;
        }
        catch (Exception error)
        {
            Release(number);
            _context.Events.Publish(EngineEventKind.FlushEnd, job: new JobEventData(jobId, JobStatus.Failed, [], [],
                inputBytes, 0, _context.TimeProvider.GetElapsedTime(started)));
            ReportFailure(error);
            return false;
        }
    }

    private void Release(ulong number)
    {
        if (number != 0)
        {
            _context.Versions.ReleasePendingFileNumber(number);
        }
    }

    private void ReportFailure(Exception error)
    {
        _context.Events.Publish(EngineEventKind.BackgroundError, error: JobEvents.Error(JobEvents.FlushOperation, error));
        _context.ReportFailure(error);
    }
}
