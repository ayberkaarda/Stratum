using Stratum.Engine.Compaction;
using Stratum.Engine.Diagnostics;
using Stratum.Engine.IO;
using Stratum.Engine.Read;
using Stratum.Engine.Version;

namespace Stratum.Engine.Tests.Compaction;

public sealed class FlushWorkerTests
{
    private static Entry[] Entries(string prefix, int count, ulong firstSequence)
    {
        var entries = new Entry[count];
        for (int index = 0; index < count; index++)
        {
            entries[index] = Entry.Put($"{prefix}{index:D4}", firstSequence + (ulong)index, new string('v', 40));
        }

        return entries;
    }

    [Fact]
    public async Task Flush_follows_the_durability_order()
    {
        using var kit = new CompactionTestKit();
        MemTableSegment immutable = CompactionTestKit.Segment(80, Entries("a", 20, 1));
        using var versions = new TestVersionCoordinator(kit, active: CompactionTestKit.Segment(90), immutables: [immutable]);
        kit.FileSystem.ClearBoundaries();
        await using var compaction = new CompactionWorker(kit.Context(versions));
        await using var flush = new FlushWorker(kit.Context(versions), compaction);

        RecordedEvent end = await kit.Events.WaitAsync(EngineEventKind.FlushEnd);

        Assert.Equal(JobStatus.Succeeded, end.Job!.Status);
        FileSystemBoundary[] boundaries = kit.FileSystem.Boundaries;
        string table = kit.PathOf(100);
        int create = Array.FindIndex(boundaries, b => b.Operation == FileSystemOperation.Create && b.Path == table);
        int tableFlush = Array.FindIndex(boundaries, b => b.Operation == FileSystemOperation.Flush && b.Path == table
            && b.Timing == FaultTiming.After);
        int directorySync = Array.FindIndex(boundaries, b => b.Operation == FileSystemOperation.SyncDirectory
            && b.Timing == FaultTiming.After);
        int manifestWrite = Array.FindIndex(boundaries, b => b.Operation == FileSystemOperation.Write
            && b.Path.EndsWith(TestVersionCoordinator.ManifestName, StringComparison.Ordinal));
        int manifestFlush = Array.FindIndex(boundaries, b => b.Operation == FileSystemOperation.Flush
            && b.Path.EndsWith(TestVersionCoordinator.ManifestName, StringComparison.Ordinal) && b.Timing == FaultTiming.After);
        Assert.True(create >= 0 && create < tableFlush && tableFlush < directorySync && directorySync < manifestWrite
            && manifestWrite < manifestFlush, string.Join(Environment.NewLine, boundaries));

        CoordinatorOperation[] operations = versions.Operations;
        Assert.Equal(["allocate", "append", "sync", "publish", "release"], Array.ConvertAll(operations, op => op.Name));
        Assert.True(operations[0].Boundary <= create);
        Assert.True(operations[1].Boundary > directorySync);
        Assert.Equal(100UL, operations[^1].Number);
        Assert.Equal(0, versions.PendingCount);

        lock (versions.MetadataLock)
        {
            Assert.True(versions.CurrentView.Immutables.IsEmpty);
            Assert.True(versions.CurrentVersion.ContainsFile(0, 100));
        }

        Assert.Equal(90UL, versions.LogNumber);
        Assert.Equal(Entries("a", 20, 1), kit.ReadTable(100));
    }

    [Fact]
    public async Task Immutables_are_flushed_oldest_first()
    {
        using var kit = new CompactionTestKit();
        MemTableSegment older = CompactionTestKit.Segment(80, Entries("a", 5, 1));
        MemTableSegment newer = CompactionTestKit.Segment(85, Entries("b", 5, 10));
        using var versions = new TestVersionCoordinator(kit, active: CompactionTestKit.Segment(90), immutables: [newer, older]);
        await using var compaction = new CompactionWorker(kit.Context(versions));
        await using var flush = new FlushWorker(kit.Context(versions), compaction);

        await kit.Events.WaitAsync(EngineEventKind.FlushEnd, 2);

        Assert.Equal(2, versions.Edits.Count);
        Assert.Equal(85UL, versions.Edits[0].LogNumber);
        Assert.Equal(90UL, versions.Edits[1].LogNumber);
        Assert.Equal(Entries("a", 5, 1), kit.ReadTable(100));
        Assert.Equal(Entries("b", 5, 10), kit.ReadTable(101));
        Assert.Equal(100UL, Assert.Single(versions.Edits[0].NewFiles).File.Number);
        RecordedEvent[] ends = kit.Events.Of(EngineEventKind.FlushEnd);
        Assert.True(ends[0].Job!.JobId < ends[1].Job!.JobId);
    }

    [Fact]
    public async Task Empty_immutable_installs_an_edit_without_a_table()
    {
        using var kit = new CompactionTestKit();
        using var versions = new TestVersionCoordinator(kit, active: CompactionTestKit.Segment(90),
            immutables: [CompactionTestKit.Segment(80)]);
        kit.FileSystem.ClearBoundaries();
        await using var compaction = new CompactionWorker(kit.Context(versions));
        await using var flush = new FlushWorker(kit.Context(versions), compaction);

        RecordedEvent end = await kit.Events.WaitAsync(EngineEventKind.FlushEnd);

        Assert.Equal(JobStatus.Succeeded, end.Job!.Status);
        Assert.Empty(end.Job.Outputs);
        Assert.Equal(0, end.Job.OutputBytes);
        Assert.Empty(Assert.Single(versions.Edits).NewFiles);
        Assert.Equal(90UL, versions.LogNumber);
        Assert.DoesNotContain(kit.FileSystem.Boundaries, b => b.Operation == FileSystemOperation.Create);
        Assert.Equal(0, versions.PendingCount);
    }

    [Fact]
    public async Task Schedule_picks_up_a_rotated_memtable()
    {
        using var kit = new CompactionTestKit();
        MemTableSegment active = CompactionTestKit.Segment(90, Entries("c", 3, 1));
        using var versions = new TestVersionCoordinator(kit, active: active);
        await using var compaction = new CompactionWorker(kit.Context(versions));
        await using var flush = new FlushWorker(kit.Context(versions), compaction);

        versions.Rotate(CompactionTestKit.Segment(95));
        flush.Schedule();
        await kit.Events.WaitAsync(EngineEventKind.FlushEnd);

        Assert.Equal(95UL, versions.LogNumber);
        Assert.Equal(Entries("c", 3, 1), kit.ReadTable(100));
    }

    [Fact]
    public async Task Flush_events_metrics_and_job_ids()
    {
        using var kit = new CompactionTestKit();
        MemTableSegment immutable = CompactionTestKit.Segment(80, Entries("a", 10, 1));
        long memoryBytes = immutable.Table.ApproximateMemoryUsage;
        using var versions = new TestVersionCoordinator(kit, active: CompactionTestKit.Segment(90), immutables: [immutable]);
        using var metrics = new EngineMetrics("test", new ZeroMetricsSource());
        var clock = new SteppingTimeProvider();
        await using var compaction = new CompactionWorker(kit.Context(versions, metrics, timeProvider: clock));
        await using var flush = new FlushWorker(kit.Context(versions, metrics, timeProvider: clock), compaction);

        RecordedEvent end = await kit.Events.WaitAsync(EngineEventKind.FlushEnd);

        RecordedEvent begin = kit.Events.Events[0];
        Assert.Equal(EngineEventKind.FlushBegin, begin.Kind);
        Assert.Equal(1UL, begin.Job!.JobId);
        Assert.Equal(JobStatus.Running, begin.Job.Status);
        Assert.Equal(memoryBytes, begin.Job.InputBytes);
        Assert.Equal(0, begin.Job.OutputBytes);
        Assert.Equal(TimeSpan.Zero, begin.Job.Duration);
        Assert.Empty(begin.Job.Inputs);
        Assert.Empty(begin.Job.Outputs);
        FileMetadata table = versions.CurrentVersion.GetFiles(0)[0];
        Assert.Equal(1UL, end.Job!.JobId);
        Assert.Equal(memoryBytes, end.Job.InputBytes);
        Assert.Equal(table.Size, end.Job.OutputBytes);
        Assert.Equal(TimeSpan.FromSeconds(1), end.Job.Duration);
        Assert.Empty(end.Job.Inputs);
        FileDescription output = Assert.Single(end.Job.Outputs);
        Assert.Equal(table.Describe(0), output);
        Assert.Equal(table.Size, ZeroMetricsSource.Sample(metrics, "stratum.flush.bytes"));
        Assert.Equal(2UL, compaction.NextJobId());
    }

    [Fact]
    public async Task Flush_schedules_automatic_compaction_with_shared_job_ids()
    {
        using var kit = new CompactionTestKit(new StratumOptions
        {
            Compression = BlockCompression.None,
            L0CompactionTrigger = 2,
            L0SlowdownTrigger = 3,
            L0StopTrigger = 4,
        });
        using var versions = new TestVersionCoordinator(kit, active: CompactionTestKit.Segment(90),
            immutables: [CompactionTestKit.Segment(85, Entries("a", 3, 10)), CompactionTestKit.Segment(80, Entries("a", 3, 1))]);
        await using var compaction = new CompactionWorker(kit.Context(versions));
        await using var flush = new FlushWorker(kit.Context(versions), compaction);

        RecordedEvent end = await kit.Events.WaitAsync(EngineEventKind.CompactionEnd);

        Assert.Equal(JobStatus.Succeeded, end.Job!.Status);
        Assert.Equal(3UL, end.Job.JobId);
        Assert.Equal(0, versions.CurrentVersion.GetFileCount(0));
        Assert.Equal(Entries("a", 3, 10), kit.ReadLevel(versions.CurrentVersion, 1));
    }

    [Fact]
    public async Task Table_write_failure_fails_the_flush_and_stops_the_worker()
    {
        using var kit = new CompactionTestKit();
        MemTableSegment immutable = CompactionTestKit.Segment(80, Entries("a", 10, 1));
        using var versions = new TestVersionCoordinator(kit, active: CompactionTestKit.Segment(90), immutables: [immutable]);
        int failuresAtError = -1;
        kit.Events.OnPublish = recorded =>
        {
            if (recorded.Kind == EngineEventKind.BackgroundError)
            {
                failuresAtError = kit.Failures.Count;
            }
        };
        kit.FileSystem.InjectFault(FileSystemOperation.Write, pathPredicate: path => path.EndsWith(".sst", StringComparison.Ordinal));
        await using var compaction = new CompactionWorker(kit.Context(versions));
        await using var flush = new FlushWorker(kit.Context(versions), compaction);

        RecordedEvent error = await kit.Events.WaitAsync(EngineEventKind.BackgroundError);
        await flush.DisposeAsync();

        Assert.Equal([EngineEventKind.FlushBegin, EngineEventKind.FlushEnd, EngineEventKind.BackgroundError],
            Array.ConvertAll(kit.Events.Events, e => e.Kind));
        RecordedEvent end = kit.Events.Of(EngineEventKind.FlushEnd)[0];
        Assert.Equal(JobStatus.Failed, end.Job!.Status);
        Assert.Empty(end.Job.Outputs);
        Assert.Equal(new ErrorEventData("flush", "Io", "Injected storage failure."), error.Error);
        Assert.Equal(0, failuresAtError);
        Assert.IsType<IOException>(Assert.Single(kit.Failures));
        Assert.Empty(versions.Edits);
        Assert.Equal(0, versions.PendingCount);
        lock (versions.MetadataLock)
        {
            Assert.Same(immutable, versions.CurrentView.Immutables[0]);
        }

        flush.Schedule();
        Assert.Single(kit.Events.Of(EngineEventKind.FlushBegin));
    }

    [Fact]
    public async Task Manifest_failure_faults_the_coordinator_and_both_workers_stop()
    {
        using var kit = new CompactionTestKit();
        using var versions = new TestVersionCoordinator(kit, active: CompactionTestKit.Segment(90),
            immutables: [CompactionTestKit.Segment(80, Entries("a", 10, 1))]);
        kit.FileSystem.InjectFault(FileSystemOperation.Flush,
            pathPredicate: path => path.EndsWith(TestVersionCoordinator.ManifestName, StringComparison.Ordinal));
        await using var compaction = new CompactionWorker(kit.Context(versions));
        await using var flush = new FlushWorker(kit.Context(versions), compaction);

        RecordedEvent error = await kit.Events.WaitAsync(EngineEventKind.BackgroundError);

        Assert.Equal("flush", error.Error!.Operation);
        Assert.NotNull(versions.Failure);
        Assert.Equal(0, versions.PendingCount);
        compaction.ScheduleAutomatic();
        StratumException failure = await Assert.ThrowsAsync<StratumException>(
            () => compaction.CompactRangeAsync(null, null, TestContext.Current.CancellationToken));
        Assert.Equal(StratumErrorCode.BackgroundFailure, failure.Code);
        Assert.Same(versions.Failure, failure.InnerException);
    }

    [Fact]
    public async Task Disposal_before_installation_cancels_the_flush()
    {
        using var kit = new CompactionTestKit();
        using var versions = new TestVersionCoordinator(kit, active: CompactionTestKit.Segment(90),
            immutables: [CompactionTestKit.Segment(80, Entries("a", 50, 1))]);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var gate = new ManualResetEventSlim();
        var hooks = new HookFileSystem(kit.FileSystem)
        {
            Before = (operation, path) =>
            {
                if (operation == FileSystemOperation.Write && path.EndsWith(".sst", StringComparison.Ordinal)
                    && entered.TrySetResult())
                {
                    gate.Wait(TestContext.Current.CancellationToken);
                }
            },
        };
        await using var compaction = new CompactionWorker(kit.Context(versions, fileSystem: hooks));
        var flush = new FlushWorker(kit.Context(versions, fileSystem: hooks), compaction);

        await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        ValueTask disposal = flush.DisposeAsync();
        gate.Set();
        await disposal;
        await flush.DisposeAsync();

        RecordedEvent end = Assert.Single(kit.Events.Of(EngineEventKind.FlushEnd));
        Assert.Equal(JobStatus.Canceled, end.Job!.Status);
        Assert.Empty(end.Job.Outputs);
        Assert.Empty(kit.Events.Of(EngineEventKind.BackgroundError));
        Assert.Empty(kit.Failures);
        Assert.Empty(versions.Edits);
        Assert.Equal(0, versions.PendingCount);
        Assert.True(kit.FileSystem.FileExists(kit.PathOf(100)));
    }

    [Fact]
    public async Task Disposal_waits_for_an_installation_in_progress()
    {
        using var kit = new CompactionTestKit();
        using var versions = new TestVersionCoordinator(kit, active: CompactionTestKit.Segment(90),
            immutables: [CompactionTestKit.Segment(80, Entries("a", 5, 1))]);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var gate = new ManualResetEventSlim();
        versions.BeforeAppend = _ =>
        {
            entered.TrySetResult();
            gate.Wait(TestContext.Current.CancellationToken);
        };
        await using var compaction = new CompactionWorker(kit.Context(versions));
        var flush = new FlushWorker(kit.Context(versions), compaction);

        await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        ValueTask disposal = flush.DisposeAsync();
        Assert.False(disposal.IsCompleted);
        gate.Set();
        await disposal;

        Assert.Equal(JobStatus.Succeeded, Assert.Single(kit.Events.Of(EngineEventKind.FlushEnd)).Job!.Status);
        Assert.Single(versions.Edits);
        Assert.Equal(0, versions.PendingCount);
    }

    [Fact]
    public async Task Constructor_validates_arguments()
    {
        using var kit = new CompactionTestKit();
        Assert.Throws<ArgumentNullException>(() => new CompactionWorker(null!));
        using var versions = new TestVersionCoordinator(kit);
        await using var compaction = new CompactionWorker(kit.Context(versions));
        Assert.Throws<ArgumentNullException>(() => new FlushWorker(null!, compaction));
        Assert.Throws<ArgumentNullException>(() => new FlushWorker(kit.Context(versions), null!));
    }
}
