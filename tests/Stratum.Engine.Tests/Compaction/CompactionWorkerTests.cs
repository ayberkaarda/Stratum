using Stratum.Engine.Compaction;
using Stratum.Engine.Diagnostics;
using Stratum.Engine.IO;
using Stratum.Engine.Version;

namespace Stratum.Engine.Tests.Compaction;

public sealed class CompactionWorkerTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static List<Entry> Range(string prefix, int count, ulong firstSequence, string value = "v")
    {
        var entries = new List<Entry>();
        for (int index = 0; index < count; index++)
        {
            entries.Add(Entry.Put($"{prefix}{index:D3}", firstSequence + (ulong)index, value + index));
        }

        return entries;
    }

    /// <summary>The newest entry per user key, without tombstones.</summary>
    private static List<Entry> Newest(IEnumerable<Entry> entries)
    {
        var sorted = new List<Entry>(entries);
        sorted.Sort(CompactionTestKit.CompareEntries);
        var newest = new List<Entry>();
        string? previous = null;
        foreach (Entry entry in sorted)
        {
            if (entry.Key != previous && entry.Type == Stratum.EntryType.Put)
            {
                newest.Add(entry);
            }

            previous = entry.Key;
        }

        return newest;
    }

    private static (int, FileMetadata)[] FourLevel0Files(CompactionTestKit kit, List<Entry> all)
    {
        var files = new List<(int, FileMetadata)>();
        for (int file = 0; file < 4; file++)
        {
            List<Entry> entries = Range("k", 20, 100 + (ulong)file * 20, $"f{file}-");
            all.AddRange(entries);
            files.Add((0, kit.BuildTable((ulong)file + 1, entries)));
        }

        List<Entry> base1 = Range("k", 20, 1, "base-");
        all.AddRange(base1);
        files.Add((1, kit.BuildTable(5, base1)));
        return [.. files];
    }

    [Fact]
    public async Task Automatic_level0_compaction_reports_events_and_metrics()
    {
        using var kit = new CompactionTestKit();
        var all = new List<Entry>();
        using var versions = new TestVersionCoordinator(kit, TestVersionCoordinator.Levels(FourLevel0Files(kit, all)));
        LsmVersion initial = versions.CurrentVersion;
        long inputBytes = initial.GetLevelBytes(0) + initial.GetLevelBytes(1);
        using var metrics = new EngineMetrics("test", new ZeroMetricsSource());
        var clock = new SteppingTimeProvider();
        var worker = new CompactionWorker(kit.Context(versions, metrics, timeProvider: clock));

        RecordedEvent end = await kit.Events.WaitAsync(EngineEventKind.CompactionEnd);
        await worker.DisposeAsync();

        RecordedEvent begin = kit.Events.Of(EngineEventKind.CompactionBegin)[0];
        Assert.Equal(1UL, begin.Job!.JobId);
        Assert.Equal(JobStatus.Running, begin.Job.Status);
        Assert.Equal(TimeSpan.Zero, begin.Job.Duration);
        Assert.Empty(begin.Job.Outputs);
        Assert.Equal(inputBytes, begin.Job.InputBytes);
        Assert.Equal(5, begin.Job.Inputs.Count);
        Assert.Equal(initial.GetFiles(0)[0].Describe(0), begin.Job.Inputs[0]);
        Assert.Equal(initial.GetFiles(1)[0].Describe(1), begin.Job.Inputs[4]);

        LsmVersion current = versions.CurrentVersion;
        Assert.Equal(JobStatus.Succeeded, end.Job!.Status);
        Assert.Equal(1UL, end.Job.JobId);
        Assert.Equal(begin.Job.Inputs, end.Job.Inputs);
        Assert.Equal(TimeSpan.FromSeconds(1), end.Job.Duration);
        Assert.Equal(current.GetFileCount(1), end.Job.Outputs.Count);
        Assert.Equal(current.GetFiles(1)[0].Describe(1), end.Job.Outputs[0]);
        Assert.Equal(current.GetLevelBytes(1), end.Job.OutputBytes);
        Assert.Equal(inputBytes, ZeroMetricsSource.Sample(metrics, "stratum.compaction.read.bytes"));
        Assert.Equal(end.Job.OutputBytes, ZeroMetricsSource.Sample(metrics, "stratum.compaction.write.bytes"));
        Assert.Equal(0, current.GetFileCount(0));
        Assert.Equal(Newest(all), kit.ReadLevel(current, 1));
        Assert.Equal(0, initial.ReferenceCount);
        Assert.True(current.TryGetCompactPointer(0, out _));
    }

    [Fact]
    public async Task Scheduled_automatic_work_rotates_and_stops_below_score_one()
    {
        using var kit = new CompactionTestKit();
        FileMetadata first = kit.BuildTable(1, Range("a", 10, 1));
        FileMetadata second = kit.BuildTable(2, Range("b", 10, 20));
        using var versions = new TestVersionCoordinator(kit, TestVersionCoordinator.Levels((1, first), (1, second)));
        StratumOptions options = kit.Options with { Level1Bytes = first.Size + second.Size - 1 };
        await using var worker = new CompactionWorker(kit.Context(versions, options: options));

        worker.ScheduleAutomatic();
        RecordedEvent end = await kit.Events.WaitAsync(EngineEventKind.CompactionEnd);
        await worker.DisposeAsync();

        Assert.Equal(JobStatus.Succeeded, end.Job!.Status);
        Assert.Single(versions.Edits);
        LsmVersion current = versions.CurrentVersion;
        Assert.True(current.ContainsFile(2, 1));
        Assert.True(current.ContainsFile(1, 2));
        Assert.True(current.TryGetCompactPointer(1, out ReadOnlySpan<byte> pointer));
        Assert.Equal(first.Largest.ToArray(), pointer.ToArray());
        Assert.Equal(first.Size, end.Job.OutputBytes);
    }

    [Fact]
    public async Task Manual_full_range_moves_all_data_to_level6()
    {
        using var kit = new CompactionTestKit();
        var all = new List<Entry>();
        List<Entry> newer = [Entry.Put("a", 50, "a50"), Entry.Delete("b", 51), Entry.Put("m", 52, "m52")];
        List<Entry> middle = [Entry.Put("b", 40, "b40"), Entry.Delete("c", 41), Entry.Put("x", 42, "x42")];
        List<Entry> level1 = [Entry.Put("a", 30, "a30"), Entry.Put("c", 31, "c31"), Entry.Put("d", 32, "d32")];
        List<Entry> level3 = [Entry.Put("c", 10, "c10"), Entry.Put("z", 11, "z11")];
        all.AddRange(newer);
        all.AddRange(middle);
        all.AddRange(level1);
        all.AddRange(level3);
        using var versions = new TestVersionCoordinator(kit, TestVersionCoordinator.Levels(
            (0, kit.BuildTable(1, middle)), (0, kit.BuildTable(2, newer)), (1, kit.BuildTable(3, level1)),
            (3, kit.BuildTable(4, level3))));
        await using var worker = new CompactionWorker(kit.Context(versions));

        await worker.CompactRangeAsync(null, null, Token);

        LsmVersion current = versions.CurrentVersion;
        for (int level = 0; level < LsmVersion.MaxLevel; level++)
        {
            Assert.Equal(0, current.GetFileCount(level));
        }

        Assert.Equal(Newest(all), kit.ReadLevel(current, 6));
        Assert.Equal(0, versions.PendingCount);
    }

    [Fact]
    public async Task Manual_partial_range_moves_only_intersecting_files()
    {
        using var kit = new CompactionTestKit();
        using var versions = new TestVersionCoordinator(kit, TestVersionCoordinator.Levels(
            (1, kit.BuildTable(1, Range("a", 3, 1))), (1, kit.BuildTable(2, Range("m", 3, 10))),
            (1, kit.BuildTable(3, Range("x", 3, 20)))));
        await using var worker = new CompactionWorker(kit.Context(versions));

        await worker.CompactRangeAsync(CompactionTestKit.Bytes("m"), CompactionTestKit.Bytes("n"), Token);

        LsmVersion current = versions.CurrentVersion;
        Assert.True(current.ContainsFile(1, 1));
        Assert.True(current.ContainsFile(6, 2));
        Assert.True(current.ContainsFile(1, 3));
        Assert.Equal(5, versions.Edits.Count);
        Assert.All(kit.Events.Of(EngineEventKind.CompactionEnd), e => Assert.Equal(JobStatus.Succeeded, e.Job!.Status));
    }

    [Fact]
    public async Task Empty_inverted_and_precanceled_ranges_do_no_work()
    {
        using var kit = new CompactionTestKit();
        using var versions = new TestVersionCoordinator(kit, TestVersionCoordinator.Levels((1, kit.BuildTable(1, Range("a", 3, 1)))));
        await using var worker = new CompactionWorker(kit.Context(versions));
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();

        await worker.CompactRangeAsync(null, [], Token);
        await worker.CompactRangeAsync(CompactionTestKit.Bytes("b"), CompactionTestKit.Bytes("a"), Token);
        await worker.CompactRangeAsync(CompactionTestKit.Bytes("a"), CompactionTestKit.Bytes("a"), Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker.CompactRangeAsync(null, null, canceled.Token));
        await worker.CompactRangeAsync(CompactionTestKit.Bytes("q"), null, Token);

        Assert.Empty(versions.Edits);
        Assert.Empty(kit.Events.Events);
    }

    [Fact]
    public async Task Cancellation_after_a_step_keeps_the_installed_edit()
    {
        using var kit = new CompactionTestKit();
        using var versions = new TestVersionCoordinator(kit, TestVersionCoordinator.Levels((1, kit.BuildTable(1, Range("a", 3, 1)))));
        using var cts = new CancellationTokenSource();
        kit.Events.OnPublish = recorded =>
        {
            if (recorded.Kind == EngineEventKind.CompactionEnd)
            {
                cts.Cancel();
            }
        };
        await using var worker = new CompactionWorker(kit.Context(versions));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker.CompactRangeAsync(null, null, cts.Token));

        Assert.Single(versions.Edits);
        Assert.True(versions.CurrentVersion.ContainsFile(2, 1));
    }

    [Fact]
    public async Task Cancellation_during_a_step_discards_the_uninstalled_output()
    {
        using var kit = new CompactionTestKit();
        using var versions = new TestVersionCoordinator(kit, TestVersionCoordinator.Levels(
            (1, kit.BuildTable(1, Range("a", 3, 10))), (2, kit.BuildTable(2, Range("a", 3, 1)))));
        using var cts = new CancellationTokenSource();
        var hooks = new HookFileSystem(kit.FileSystem)
        {
            Before = (operation, _) =>
            {
                if (operation == FileSystemOperation.SyncDirectory)
                {
                    cts.Cancel();
                }
            },
        };
        await using var worker = new CompactionWorker(kit.Context(versions, fileSystem: hooks));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker.CompactRangeAsync(null, null, cts.Token));

        RecordedEvent end = Assert.Single(kit.Events.Of(EngineEventKind.CompactionEnd));
        Assert.Equal(JobStatus.Canceled, end.Job!.Status);
        Assert.Empty(end.Job.Outputs);
        Assert.Empty(versions.Edits);
        Assert.Equal(0, versions.PendingCount);
        Assert.True(kit.FileSystem.FileExists(kit.PathOf(100)));
        Assert.Empty(kit.Failures);

        hooks.Before = null;
        await worker.CompactRangeAsync(null, null, Token);
        Assert.True(versions.CurrentVersion.ContainsFile(6, 101));
    }

    [Fact]
    public async Task Level0_work_preempts_queued_manual_steps()
    {
        using var kit = new CompactionTestKit();
        var all = new List<Entry>();
        var files = new List<(int, FileMetadata)>(FourLevel0Files(kit, all)) { (3, kit.BuildTable(9, Range("x", 3, 1))) };
        using var versions = new TestVersionCoordinator(kit, TestVersionCoordinator.Levels([.. files]));
        CompactionWorker worker;
        Task manual;
        lock (versions.MetadataLock)
        {
            worker = new CompactionWorker(kit.Context(versions));
            manual = worker.CompactRangeAsync(CompactionTestKit.Bytes("x"), CompactionTestKit.Bytes("y"), Token);
        }

        await manual;
        await worker.DisposeAsync();

        RecordedEvent[] begins = kit.Events.Of(EngineEventKind.CompactionBegin);
        Assert.Equal(0, begins[0].Job!.Inputs[0].Level);
        Assert.Equal(3, begins[1].Job!.Inputs[0].Level);
        Assert.True(versions.CurrentVersion.ContainsFile(6, 9));
    }

    [Fact]
    public async Task Write_failure_fails_the_job_reports_once_and_stops_the_worker()
    {
        using var kit = new CompactionTestKit();
        using var versions = new TestVersionCoordinator(kit, TestVersionCoordinator.Levels(
            (1, kit.BuildTable(1, Range("a", 3, 10))), (2, kit.BuildTable(2, Range("a", 3, 1)))));
        int failuresAtError = -1;
        kit.Events.OnPublish = recorded =>
        {
            if (recorded.Kind == EngineEventKind.BackgroundError)
            {
                failuresAtError = kit.Failures.Count;
            }
        };
        await using var worker = new CompactionWorker(kit.Context(versions));
        kit.FileSystem.InjectFault(FileSystemOperation.Write, pathPredicate: path => path.EndsWith(".sst", StringComparison.Ordinal));

        StratumException failure = await Assert.ThrowsAsync<StratumException>(() => worker.CompactRangeAsync(null, null, Token));

        Assert.Equal(StratumErrorCode.BackgroundFailure, failure.Code);
        Assert.IsType<IOException>(failure.InnerException);
        Assert.Equal([EngineEventKind.CompactionBegin, EngineEventKind.CompactionEnd, EngineEventKind.BackgroundError],
            Array.ConvertAll(kit.Events.Events, e => e.Kind));
        RecordedEvent end = kit.Events.Of(EngineEventKind.CompactionEnd)[0];
        Assert.Equal(JobStatus.Failed, end.Job!.Status);
        Assert.Empty(end.Job.Outputs);
        Assert.Equal(new ErrorEventData("compaction", "Io", "Injected storage failure."),
            kit.Events.Of(EngineEventKind.BackgroundError)[0].Error);
        Assert.Equal(0, failuresAtError);
        Assert.Same(failure.InnerException, Assert.Single(kit.Failures));
        Assert.Empty(versions.Edits);
        Assert.Equal(0, versions.PendingCount);

        StratumException again = await Assert.ThrowsAsync<StratumException>(() => worker.CompactRangeAsync(null, null, Token));
        Assert.Equal(StratumErrorCode.BackgroundFailure, again.Code);
        worker.ScheduleAutomatic();
        await worker.DisposeAsync();
        Assert.Single(kit.Events.Of(EngineEventKind.CompactionBegin));
    }

    [Fact]
    public async Task Corrupt_input_reports_a_corruption_error()
    {
        using var kit = new CompactionTestKit();
        FileMetadata good = kit.BuildTable(1, Range("a", 3, 10));
        using (IRandomAccessFile file = kit.FileSystem.CreateFile(kit.PathOf(2)))
        {
            file.Write(new byte[200], 0);
            file.FlushToDisk();
        }

        using var versions = new TestVersionCoordinator(kit, TestVersionCoordinator.Levels(
            (1, good), (2, Version.VersionTestKeys.File(2, "a000", "a002"))));
        await using var worker = new CompactionWorker(kit.Context(versions));

        StratumException failure = await Assert.ThrowsAsync<StratumException>(() => worker.CompactRangeAsync(null, null, Token));

        Assert.IsType<StratumCorruptionException>(failure.InnerException);
        ErrorEventData error = kit.Events.Of(EngineEventKind.BackgroundError)[0].Error!;
        Assert.Equal("compaction", error.Operation);
        Assert.Equal("Corruption", error.Code);
        Assert.Equal(((StratumCorruptionException)failure.InnerException).FileName, error.FileName);
    }

    [Fact]
    public async Task Failure_while_picking_is_a_background_failure()
    {
        using var kit = new CompactionTestKit();
        using var versions = new TestVersionCoordinator(kit, TestVersionCoordinator.Levels((1, kit.BuildTable(1, Range("a", 3, 1)))));
        await using var worker = new CompactionWorker(kit.Context(versions,
            oldestRetainedSequence: () => throw new InvalidOperationException("boom")));

        StratumException failure = await Assert.ThrowsAsync<StratumException>(() => worker.CompactRangeAsync(null, null, Token));

        Assert.IsType<InvalidOperationException>(failure.InnerException);
        Assert.Equal(new ErrorEventData("compaction", "BackgroundFailure", "boom"),
            Assert.Single(kit.Events.Of(EngineEventKind.BackgroundError)).Error);
        Assert.Single(kit.Failures);
        Assert.Equal(2, versions.CurrentVersion.ReferenceCount);
    }

    [Fact]
    public async Task Disposal_mid_job_cancels_it_and_fails_queued_requests()
    {
        using var kit = new CompactionTestKit();
        var all = new List<Entry>();
        using var versions = new TestVersionCoordinator(kit, TestVersionCoordinator.Levels(FourLevel0Files(kit, all)));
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
        var worker = new CompactionWorker(kit.Context(versions, fileSystem: hooks));
        await entered.Task.WaitAsync(Token);
        Task queued = worker.CompactRangeAsync(null, null, Token);

        ValueTask disposal = worker.DisposeAsync();
        gate.Set();
        await disposal;
        await worker.DisposeAsync();

        Assert.Equal(JobStatus.Canceled, Assert.Single(kit.Events.Of(EngineEventKind.CompactionEnd)).Job!.Status);
        StratumException failure = await Assert.ThrowsAsync<StratumException>(() => queued);
        Assert.Equal(StratumErrorCode.Disposed, failure.Code);
        StratumException late = await Assert.ThrowsAsync<StratumException>(() => worker.CompactRangeAsync(null, null, Token));
        Assert.Equal(StratumErrorCode.Disposed, late.Code);
        worker.ScheduleAutomatic();
        Assert.Empty(versions.Edits);
        Assert.Equal(0, versions.PendingCount);
        Assert.Empty(kit.Failures);
    }

    [Fact]
    public async Task Disposal_waits_for_an_installation_in_progress()
    {
        using var kit = new CompactionTestKit();
        var all = new List<Entry>();
        using var versions = new TestVersionCoordinator(kit, TestVersionCoordinator.Levels(FourLevel0Files(kit, all)));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var gate = new ManualResetEventSlim();
        versions.BeforeAppend = _ =>
        {
            entered.TrySetResult();
            gate.Wait(TestContext.Current.CancellationToken);
        };
        var worker = new CompactionWorker(kit.Context(versions));

        await entered.Task.WaitAsync(Token);
        ValueTask disposal = worker.DisposeAsync();
        Assert.False(disposal.IsCompleted);
        gate.Set();
        await disposal;

        Assert.Equal(JobStatus.Succeeded, Assert.Single(kit.Events.Of(EngineEventKind.CompactionEnd)).Job!.Status);
        Assert.Single(versions.Edits);
    }

    [Fact]
    public async Task Request_canceled_while_queued_completes_canceled()
    {
        using var kit = new CompactionTestKit();
        using var versions = new TestVersionCoordinator(kit, TestVersionCoordinator.Levels((1, kit.BuildTable(1, Range("a", 3, 1)))));
        using var cts = new CancellationTokenSource();
        CompactionWorker worker;
        Task request;
        lock (versions.MetadataLock)
        {
            worker = new CompactionWorker(kit.Context(versions));
            request = worker.CompactRangeAsync(null, null, cts.Token);
            cts.Cancel();
            Assert.False(request.IsCompleted);
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        await worker.DisposeAsync();

        Assert.Empty(versions.Edits);
        Assert.Empty(kit.Events.Events);
    }
}
