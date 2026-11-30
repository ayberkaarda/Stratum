using System.Globalization;
using Stratum.Engine.IO;
using Stratum.Engine.Primitives;
using Stratum.Engine.Tests.Database;
using Stratum.Engine.Write;
using static Stratum.Engine.Tests.Database.DatabaseTestKit;

namespace Stratum.Engine.Tests.Write;

public sealed class WriteQueueTests
{
    [Fact]
    public async Task Group_commit_keeps_sequences_contiguous_batches_whole_and_groups_within_the_limit()
    {
        const int GroupLimit = 2048;
        using var gated = new GatedFileSystem(new InMemoryFileSystem());
        string path = NewPath();
        var options = new StratumOptions { GroupCommitBytes = GroupLimit, SyncMode = SyncMode.None };
        StratumDb db = await OpenAsync(gated, path, options);
        var batches = new Dictionary<string, List<string>>();

        gated.Close();
        Task first = PutAsync(db, "seed/00", "0").AsTask();
        await gated.WaitForBlockedWriteAsync();

        var queued = new List<Task>();
        for (int index = 0; index < 40; index++)
        {
            int operations = index == 20 ? 30 : 3;
            int valueLength = index == 20 ? 100 : 40;
            queued.Add(WriteBatchAsync(db, batches, "q" + index.ToString("D2", CultureInfo.InvariantCulture), operations,
                valueLength));
        }

        gated.Open();
        await first;
        await Task.WhenAll(queued);

        var writers = new Task[4];
        for (int writer = 0; writer < writers.Length; writer++)
        {
            string prefix = "w" + writer.ToString(CultureInfo.InvariantCulture);
            writers[writer] = Task.Run(async () =>
            {
                for (int index = 0; index < 25; index++)
                {
                    await WriteBatchAsync(db, batches, prefix + "-" + index.ToString("D2", CultureInfo.InvariantCulture),
                        2, 20);
                }
            }, Token);
        }

        await Task.WhenAll(writers);
        ulong visible = db.VisibleSequence;
        await db.DisposeAsync();

        List<byte[]> records = ReadRecords(gated.Inner, LogPath(path, 1));
        ulong expectedFirst = 1;
        bool sawSharedGroup = false;
        var seen = new Dictionary<string, int>();
        foreach (byte[] record in records)
        {
            WriteBatchFormat.ReadHeader(record, out ulong firstSequence, out uint count);
            Assert.Equal(expectedFirst, firstSequence);
            expectedFirst += count;
            List<(EntryType Type, string Key, string Value)> entries = Entries(record);
            Assert.Equal((int)count, entries.Count);

            var owners = new List<string>();
            foreach ((EntryType _, string key, string _) in entries)
            {
                string owner = key[..key.IndexOf('/', StringComparison.Ordinal)];
                if (owners.Count == 0 || owners[^1] != owner)
                {
                    Assert.DoesNotContain(owner, owners);
                    owners.Add(owner);
                }

                // Entries of one batch stay in insertion order and are never split across records.
                int position = seen.GetValueOrDefault(owner);
                Assert.Equal(owner + "/" + position.ToString("D2", CultureInfo.InvariantCulture), key);
                seen[owner] = position + 1;
            }

            foreach (string owner in owners)
            {
                Assert.Equal(seen[owner], owner == "seed" ? 1 : batches[owner].Count);
            }

            sawSharedGroup |= owners.Count > 1;
            Assert.True(record.Length <= GroupLimit || owners.Count == 1, "Only a single batch may exceed the limit.");
        }

        Assert.True(sawSharedGroup, "Queued batches were expected to share a group.");
        Assert.Contains(records, record => record.Length > GroupLimit);
        Assert.Equal(visible, expectedFirst - 1);
        Assert.Equal(batches.Count + 1, seen.Count);

        await using StratumDb reopened = await OpenAsync(gated.Inner, path, options);
        Assert.Equal(visible, reopened.VisibleSequence);
        foreach ((string owner, List<string> values) in batches)
        {
            for (int index = 0; index < values.Count; index++)
            {
                Assert.Equal(values[index], Get(reopened, owner + "/" + index.ToString("D2", CultureInfo.InvariantCulture)));
            }
        }
    }

    [Fact]
    public async Task Queue_capacity_blocks_admission_and_cancellation_is_honored_only_before_admission()
    {
        using var gated = new GatedFileSystem(new InMemoryFileSystem());
        string path = NewPath();
        StratumDb db = await OpenAsync(gated, path, new StratumOptions { WriteQueueCapacity = 2 });

        gated.Close();
        Task blocked = PutAsync(db, "a", "1").AsTask();
        await gated.WaitForBlockedWriteAsync();

        using var admittedCancellation = new CancellationTokenSource();
        Task admitted = db.PutAsync(Bytes("b"), Bytes("2"), null, admittedCancellation.Token).AsTask();
        Task waiting = PutAsync(db, "c", "3").AsTask();
        using var waitingCancellation = new CancellationTokenSource();
        Task canceled = db.PutAsync(Bytes("d"), Bytes("4"), null, waitingCancellation.Token).AsTask();

        await admittedCancellation.CancelAsync();
        await waitingCancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled);
        Assert.False(waiting.IsCompleted);
        Assert.False(admitted.IsCompleted);

        gated.Open();
        await Task.WhenAll(blocked, admitted, waiting);
        Assert.Equal("1", Get(db, "a"));
        Assert.Equal("2", Get(db, "b"));
        Assert.Equal("3", Get(db, "c"));
        Assert.Null(Get(db, "d"));
        Assert.Equal(3UL, db.VisibleSequence);

        using var preCanceled = new CancellationTokenSource();
        await preCanceled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => db.PutAsync(Bytes("e"), Bytes("5"), null, preCanceled.Token).AsTask());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => db.FlushAsync(preCanceled.Token).AsTask());
        await db.DisposeAsync();
    }

    [Fact]
    public async Task Byte_budget_blocks_and_resumes_and_oversized_requests_get_exclusive_admission()
    {
        using var gated = new GatedFileSystem(new InMemoryFileSystem());
        string path = NewPath();
        StratumDb db = await OpenAsync(gated, path, new StratumOptions { WriteQueueBytes = 256, GroupCommitBytes = 256 });
        string value = new('v', 100);

        gated.Close();
        Task blocked = PutAsync(db, "a", value).AsTask();
        await gated.WaitForBlockedWriteAsync();

        Task fits = PutAsync(db, "b", value).AsTask();
        using var cancellation = new CancellationTokenSource();
        Task canceled = db.PutAsync(Bytes("c"), Bytes(value), null, cancellation.Token).AsTask();
        Task waiting = PutAsync(db, "d", value).AsTask();
        Task oversized = PutAsync(db, "e", new string('x', 1000)).AsTask();

        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled);
        Assert.False(waiting.IsCompleted);
        Assert.False(oversized.IsCompleted);

        gated.Open();
        await Task.WhenAll(blocked, fits, waiting, oversized);
        Assert.Equal(value, Get(db, "d"));
        Assert.Equal(1000, Get(db, "e")!.Length);
        Assert.Null(Get(db, "c"));
        await db.DisposeAsync();
    }

    [Fact]
    public async Task Batch_mutated_while_waiting_for_admission_is_rejected()
    {
        using var gated = new GatedFileSystem(new InMemoryFileSystem());
        string path = NewPath();
        StratumDb db = await OpenAsync(gated, path, new StratumOptions { WriteQueueCapacity = 1 });

        gated.Close();
        Task blocked = PutAsync(db, "a", "1").AsTask();
        await gated.WaitForBlockedWriteAsync();

        using var batch = new WriteBatch();
        batch.Put(Bytes("b"), Bytes("2"));
        Task write = db.WriteAsync(batch, null, Token).AsTask();
        batch.Put(Bytes("c"), Bytes("3"));
        gated.Open();
        await blocked;
        await Assert.ThrowsAsync<InvalidOperationException>(() => write);
        Assert.Null(Get(db, "b"));

        // The rejected request released its permit.
        await PutAsync(db, "f", "6");
        Assert.Equal(2UL, db.VisibleSequence);
        await db.DisposeAsync();
    }

    [Fact]
    public async Task Always_acknowledgement_follows_the_flush_of_its_record()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        StratumDb db = await OpenAsync(fileSystem, path, new StratumOptions { SyncMode = SyncMode.None });
        await using var crashed = new CrashedDatabase(db);
        string log = LogPath(path, 1);
        fileSystem.ClearBoundaries();

        await PutAsync(db, "k", "durable", SyncMode.Always);

        FileSystemBoundary[] boundaries = fileSystem.Boundaries;
        int lastWrite = Array.FindLastIndex(boundaries, boundary => boundary.Operation == FileSystemOperation.Write
            && boundary.Timing == FaultTiming.After && boundary.Path == log);
        int lastFlush = Array.FindLastIndex(boundaries, boundary => boundary.Operation == FileSystemOperation.Flush
            && boundary.Timing == FaultTiming.After && boundary.Path == log);
        Assert.True(lastWrite >= 0);
        Assert.True(lastFlush > lastWrite, "The acknowledgement must follow the flush of the appended record.");

        fileSystem.Crash();
        await crashed.DisposeAsync();
        await using StratumDb reopened = await OpenAsync(fileSystem, path);
        Assert.Equal("durable", Get(reopened, "k"));
    }

    [Fact]
    public async Task None_requests_no_sync_and_a_crash_loses_the_unsynced_suffix()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        StratumDb db = await OpenAsync(fileSystem, path,
            new StratumOptions { SyncMode = SyncMode.None, SyncInterval = TimeSpan.FromMilliseconds(5) });
        await using var crashed = new CrashedDatabase(db);
        fileSystem.ClearBoundaries();

        await PutAsync(db, "k", "volatile");
        Assert.Equal("volatile", Get(db, "k"));
        await Task.Delay(150, Token);

        Assert.False(HasBoundary(fileSystem, FileSystemOperation.Flush, LogPath(path, 1)));
        fileSystem.Crash();
        await crashed.DisposeAsync();
        await using StratumDb reopened = await OpenAsync(fileSystem, path);
        Assert.Null(Get(reopened, "k"));
        Assert.Equal(0UL, reopened.VisibleSequence);
    }

    [Fact]
    public async Task Interval_writes_are_synced_by_the_timer()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        StratumDb db = await OpenAsync(fileSystem, path, new StratumOptions { SyncInterval = TimeSpan.FromMilliseconds(5) });
        await using var crashed = new CrashedDatabase(db);
        fileSystem.ClearBoundaries();

        await PutAsync(db, "k", "soon");
        await WaitUntilAsync(() => HasBoundary(fileSystem, FileSystemOperation.Flush, LogPath(path, 1)),
            "the interval timer flushes the log");

        fileSystem.Crash();
        await crashed.DisposeAsync();
        await using StratumDb reopened = await OpenAsync(fileSystem, path);
        Assert.Equal("soon", Get(reopened, "k"));
    }

    [Fact]
    public async Task Flush_barrier_makes_prior_writes_durable()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        StratumDb db = await OpenAsync(fileSystem, path, new StratumOptions { SyncMode = SyncMode.None });
        await using var crashed = new CrashedDatabase(db);
        await PutAsync(db, "a", "1");
        using (var batch = new WriteBatch())
        {
            batch.Put(Bytes("b"), Bytes("2")).Delete(Bytes("a"));
            await db.WriteAsync(batch, null, Token);
        }

        fileSystem.ClearBoundaries();
        await db.FlushAsync(Token);
        Assert.True(HasBoundary(fileSystem, FileSystemOperation.Flush, LogPath(path, 1)));

        // A second barrier with nothing new appended needs no further flush of any log, the fresh active one included.
        fileSystem.ClearBoundaries();
        await db.FlushAsync(Token);
        Assert.DoesNotContain(fileSystem.Boundaries, boundary => boundary.Operation == FileSystemOperation.Flush
            && IsLog(boundary.Path));

        fileSystem.Crash();
        await crashed.DisposeAsync();
        await using StratumDb reopened = await OpenAsync(fileSystem, path);
        Assert.Null(Get(reopened, "a"));
        Assert.Equal("2", Get(reopened, "b"));
        Assert.Equal(3UL, reopened.VisibleSequence);
    }

    [Fact]
    public async Task Mixed_group_uses_the_strongest_mode()
    {
        using var gated = new GatedFileSystem(new InMemoryFileSystem());
        string path = NewPath();
        StratumDb db = await OpenAsync(gated, path, new StratumOptions { SyncMode = SyncMode.None });
        await using var crashed = new CrashedDatabase(db);

        gated.Close();
        Task blocked = PutAsync(db, "a", "1").AsTask();
        await gated.WaitForBlockedWriteAsync();
        Task none = PutAsync(db, "b", "2").AsTask();
        Task always = PutAsync(db, "c", "3", SyncMode.Always).AsTask();
        gated.Open();
        await Task.WhenAll(blocked, none, always);

        gated.Inner.Crash();
        await crashed.DisposeAsync();
        await using StratumDb reopened = await OpenAsync(gated.Inner, path);
        Assert.Equal("2", Get(reopened, "b"));
        Assert.Equal("3", Get(reopened, "c"));
    }

    [Fact]
    public async Task Write_fault_fail_stops_without_partial_visibility()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        StratumDb db = await OpenAsync(fileSystem, path);
        await PutAsync(db, "a", "1");
        fileSystem.InjectFault(FileSystemOperation.Write, pathPredicate: IsLog);

        using var batch = new WriteBatch();
        batch.Put(Bytes("b"), Bytes("2")).Put(Bytes("c"), Bytes("3"));
        StratumException failure = await Assert.ThrowsAsync<StratumException>(() => db.WriteAsync(batch, null, Token).AsTask());
        Assert.Equal(StratumErrorCode.Io, failure.Code);
        Assert.IsType<IOException>(failure.InnerException);
        Assert.Equal(1UL, db.VisibleSequence);
        Assert.Null(Get(db, "b"));
        Assert.Equal(["a"], Keys(db));

        StratumException later = await Assert.ThrowsAsync<StratumException>(() => PutAsync(db, "d", "4").AsTask());
        Assert.Equal(StratumErrorCode.BackgroundFailure, later.Code);
        Assert.Same(failure.InnerException, later.InnerException);
        using (var empty = new WriteBatch())
        {
            StratumException emptyBatch = await Assert.ThrowsAsync<StratumException>(
                () => db.WriteAsync(empty, null, Token).AsTask());
            Assert.Equal(StratumErrorCode.BackgroundFailure, emptyBatch.Code);
            Assert.Same(failure.InnerException, emptyBatch.InnerException);
        }

        StratumException flush = await Assert.ThrowsAsync<StratumException>(() => db.FlushAsync(Token).AsTask());
        Assert.Equal(StratumErrorCode.BackgroundFailure, flush.Code);
        Assert.Equal("1", Get(db, "a"));

        await db.DisposeAsync();
    }

    [Fact]
    public async Task Flush_fault_on_an_always_write_fail_stops()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        StratumDb db = await OpenAsync(fileSystem, path);
        fileSystem.InjectFault(FileSystemOperation.Flush, pathPredicate: IsLog);

        StratumException failure = await Assert.ThrowsAsync<StratumException>(
            () => PutAsync(db, "a", "1", SyncMode.Always).AsTask());
        Assert.Equal(StratumErrorCode.Io, failure.Code);
        Assert.Equal(0UL, db.VisibleSequence);
        Assert.Null(Get(db, "a"));

        StratumException later = await Assert.ThrowsAsync<StratumException>(() => db.DeleteAsync(Bytes("a"), null, Token).AsTask());
        Assert.Equal(StratumErrorCode.BackgroundFailure, later.Code);
        await db.DisposeAsync();
    }

    [Fact]
    public async Task Flush_fault_on_a_barrier_fails_it_with_io()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        StratumDb db = await OpenAsync(fileSystem, path, new StratumOptions { SyncMode = SyncMode.None });
        await PutAsync(db, "a", "1");
        fileSystem.InjectFault(FileSystemOperation.Flush, pathPredicate: IsLog);

        StratumException failure = await Assert.ThrowsAsync<StratumException>(() => db.FlushAsync(Token).AsTask());
        Assert.Equal(StratumErrorCode.Io, failure.Code);
        StratumException later = await Assert.ThrowsAsync<StratumException>(() => PutAsync(db, "b", "2").AsTask());
        Assert.Equal(StratumErrorCode.BackgroundFailure, later.Code);
        await db.DisposeAsync();
    }

    [Fact]
    public async Task Timer_sync_fault_fail_stops_later_writes()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        StratumDb db = await OpenAsync(fileSystem, path, new StratumOptions { SyncInterval = TimeSpan.FromMilliseconds(5) });
        fileSystem.InjectFault(FileSystemOperation.Flush, pathPredicate: IsLog);

        await PutAsync(db, "a", "1");
        Assert.Equal("1", Get(db, "a"));
        StratumException? failure = null;
        DateTime deadline = DateTime.UtcNow.AddSeconds(20);
        while (failure is null)
        {
            Assert.True(DateTime.UtcNow < deadline, "The timer sync failure was expected to stop the write path.");
            try
            {
                await PutAsync(db, "probe", "x", SyncMode.None);
                await Task.Delay(5, Token);
            }
            catch (StratumException exception)
            {
                failure = exception;
            }
        }

        Assert.Equal(StratumErrorCode.BackgroundFailure, failure!.Code);
        Assert.IsType<IOException>(failure.InnerException);
        await db.DisposeAsync();
    }

    [Fact]
    public async Task Failed_final_sync_is_reported_by_dispose_after_releasing_everything()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        StratumDb db = await OpenAsync(fileSystem, path, new StratumOptions { SyncMode = SyncMode.None });
        await PutAsync(db, "a", "1");
        fileSystem.InjectFault(FileSystemOperation.Flush, pathPredicate: IsLog);

        StratumException failure = await Assert.ThrowsAsync<StratumException>(() => db.DisposeAsync().AsTask());
        Assert.Equal(StratumErrorCode.Io, failure.Code);

        await using StratumDb reopened = await OpenAsync(fileSystem, path);
        Assert.Equal("1", Get(reopened, "a"));
    }

    [Fact]
    public async Task Sequence_exhaustion_rejects_writes_without_wrapping()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        SeedManifest(fileSystem, path, 1);
        WriteLog(fileSystem, path, 1, Record(InternalKey.MaxSequence - 1, ("high", "1")));

        StratumDb db = await OpenAsync(fileSystem, path);
        Assert.Equal(InternalKey.MaxSequence - 1, db.VisibleSequence);

        using (var batch = new WriteBatch())
        {
            batch.Put(Bytes("x"), Bytes("1")).Put(Bytes("y"), Bytes("2"));
            StratumException rejected = await Assert.ThrowsAsync<StratumException>(
                () => db.WriteAsync(batch, null, Token).AsTask());
            Assert.Equal(StratumErrorCode.SequenceExhausted, rejected.Code);
        }

        await PutAsync(db, "last", "2");
        Assert.Equal(InternalKey.MaxSequence, db.VisibleSequence);
        StratumException exhausted = await Assert.ThrowsAsync<StratumException>(() => PutAsync(db, "more", "3").AsTask());
        Assert.Equal(StratumErrorCode.SequenceExhausted, exhausted.Code);
        Assert.Equal("2", Get(db, "last"));
        await db.DisposeAsync();

        await using StratumDb reopened = await OpenAsync(fileSystem, path);
        Assert.Equal(InternalKey.MaxSequence, reopened.VisibleSequence);
        Assert.Equal("1", Get(reopened, "high"));
        Assert.Equal("2", Get(reopened, "last"));
        Assert.Null(Get(reopened, "x"));
    }

    [Fact]
    public async Task Group_formation_stops_before_a_request_that_would_exhaust_the_sequence_space()
    {
        var fileSystem = new InMemoryFileSystem();
        using var gated = new GatedFileSystem(fileSystem);
        string path = NewPath();
        SeedManifest(fileSystem, path, 1);
        WriteLog(fileSystem, path, 1, Record(InternalKey.MaxSequence - 3, ("high", "1")));
        StratumDb db = await OpenAsync(gated, path);

        gated.Close();
        Task blocked = PutAsync(db, "a", "1").AsTask();
        await gated.WaitForBlockedWriteAsync();
        Task fits = PutAsync(db, "b", "2").AsTask();
        using var batch = new WriteBatch();
        batch.Put(Bytes("c"), Bytes("3")).Put(Bytes("d"), Bytes("4"));
        Task tooLarge = db.WriteAsync(batch, null, Token).AsTask();
        Task flush = db.FlushAsync(Token).AsTask();
        gated.Open();

        await Task.WhenAll(blocked, fits, flush);
        StratumException rejected = await Assert.ThrowsAsync<StratumException>(() => tooLarge);
        Assert.Equal(StratumErrorCode.SequenceExhausted, rejected.Code);
        Assert.Equal(InternalKey.MaxSequence - 1, db.VisibleSequence);
        await db.DisposeAsync();
    }

    [Fact]
    public async Task Dispose_drains_accepted_writes_and_rejects_new_ones()
    {
        using var gated = new GatedFileSystem(new InMemoryFileSystem());
        string path = NewPath();
        StratumDb db = await OpenAsync(gated, path, new StratumOptions { SyncMode = SyncMode.None });

        gated.Close();
        Task blocked = PutAsync(db, "a", "1").AsTask();
        await gated.WaitForBlockedWriteAsync();
        Task queued = PutAsync(db, "b", "2").AsTask();
        Task disposing = db.DisposeAsync().AsTask();

        StratumException rejected = await Assert.ThrowsAsync<StratumException>(() => PutAsync(db, "c", "3").AsTask());
        Assert.Equal(StratumErrorCode.Disposed, rejected.Code);
        gated.Open();
        await Task.WhenAll(blocked, queued, disposing);

        gated.Inner.Crash();
        await using StratumDb reopened = await OpenAsync(gated.Inner, path);
        Assert.Equal("1", Get(reopened, "a"));
        Assert.Equal("2", Get(reopened, "b"));
    }

    [Fact]
    public async Task Group_applied_after_a_timer_sync_failure_is_not_published()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        StratumDb db = await OpenAsync(fileSystem, path, new StratumOptions { SyncInterval = TimeSpan.FromMilliseconds(5) });
        using var applying = new SemaphoreSlim(0);
        using var resume = new ManualResetEventSlim();
        WriteQueue writer = db.Writer!;
        writer.StageHook = stage =>
        {
            if (stage == WriteQueueStage.Apply)
            {
                applying.Release();
                resume.Wait();
            }
        };
        fileSystem.InjectFault(FileSystemOperation.Flush, pathPredicate: IsLog);

        try
        {
            Task put = PutAsync(db, "a", "1").AsTask();
            await applying.WaitAsync(Token);
            await WaitUntilAsync(() => writer.Failure is not null, "the interval timer sync fails");
            resume.Set();

            StratumException failure = await Assert.ThrowsAsync<StratumException>(() => put);
            Assert.Equal(StratumErrorCode.BackgroundFailure, failure.Code);
            Assert.IsType<IOException>(failure.InnerException);
            Assert.Equal(0UL, db.VisibleSequence);
            Assert.Null(Get(db, "a"));
            Assert.Empty(Keys(db));
        }
        finally
        {
            resume.Set();
            await db.DisposeAsync();
        }
    }

    [Fact]
    public async Task Failure_after_dequeuing_a_joining_request_completes_it_and_releases_its_permits()
    {
        using var gated = new GatedFileSystem(new InMemoryFileSystem());
        string path = NewPath();
        StratumDb db = await OpenAsync(gated, path, new StratumOptions { SyncMode = SyncMode.None, WriteQueueCapacity = 4 });
        WriteQueue writer = db.Writer!;
        int joins = 0;
        writer.StageHook = stage =>
        {
            if (stage == WriteQueueStage.JoinGroup && Interlocked.Increment(ref joins) == 1)
            {
                throw new InsufficientMemoryException("Injected failure after dequeue.");
            }
        };

        gated.Close();
        try
        {
            Task blocked = PutAsync(db, "a", "1").AsTask();
            await gated.WaitForBlockedWriteAsync();
            Task leader = PutAsync(db, "b", "2").AsTask();
            Task joining = PutAsync(db, "c", "3").AsTask();
            Task behind = PutAsync(db, "d", "4").AsTask();
            Assert.Equal(0, writer.FreeRequestPermits);
            gated.Open();

            await blocked;
            foreach (Task task in new[] { leader, joining, behind })
            {
                StratumException failure = await Assert.ThrowsAsync<StratumException>(() => task);
                Assert.Equal(StratumErrorCode.BackgroundFailure, failure.Code);
                Assert.IsType<InsufficientMemoryException>(failure.InnerException);
            }

            await WaitUntilAsync(() => writer.FreeRequestPermits == 4 && writer.AdmittedBytes == 0,
                "every request returns its permits");
            Assert.Equal(1UL, db.VisibleSequence);
            Assert.Equal(["a"], Keys(db));
        }
        finally
        {
            gated.Open();
            await db.DisposeAsync();
        }
    }

    [Fact]
    public async Task Allocation_failure_while_composing_a_group_completes_every_caller()
    {
        using var gated = new GatedFileSystem(new InMemoryFileSystem());
        string path = NewPath();
        StratumDb db = await OpenAsync(gated, path, new StratumOptions { SyncMode = SyncMode.None });
        int composed = 0;
        db.Writer!.StageHook = stage =>
        {
            if (stage == WriteQueueStage.ComposeGroup && Interlocked.Increment(ref composed) == 2)
            {
                throw new InsufficientMemoryException("Injected allocation failure.");
            }
        };

        gated.Close();
        try
        {
            Task blocked = PutAsync(db, "a", "1").AsTask();
            await gated.WaitForBlockedWriteAsync();
            var queued = new List<Task>();
            for (int index = 0; index < 5; index++)
            {
                queued.Add(PutAsync(db, "q" + index.ToString(CultureInfo.InvariantCulture), "v").AsTask());
            }

            using var batch = new WriteBatch();
            batch.Put(Bytes("b1"), Bytes("1")).Put(Bytes("b2"), Bytes("2"));
            queued.Add(db.WriteAsync(batch, null, Token).AsTask());
            queued.Add(PutAsync(db, "z", new string('z', 3000)).AsTask());
            gated.Open();

            await blocked;
            foreach (Task task in queued)
            {
                StratumException failure = await Assert.ThrowsAsync<StratumException>(() => task);
                Assert.Equal(StratumErrorCode.BackgroundFailure, failure.Code);
                Assert.IsType<InsufficientMemoryException>(failure.InnerException);
            }

            StratumException later = await Assert.ThrowsAsync<StratumException>(() => PutAsync(db, "later", "1").AsTask());
            Assert.Equal(StratumErrorCode.BackgroundFailure, later.Code);
            Assert.Equal(1UL, db.VisibleSequence);
            Assert.Equal(["a"], Keys(db));
        }
        finally
        {
            gated.Open();
            await db.DisposeAsync();
        }
    }

    [Fact]
    public async Task Cancellation_is_honored_until_the_channel_accepts_the_request()
    {
        using var gated = new GatedFileSystem(new InMemoryFileSystem());
        string path = NewPath();
        StratumDb db = await OpenAsync(gated, path, new StratumOptions { WriteQueueCapacity = 2 });

        gated.Close();
        Task blocked = PutAsync(db, "a", "1").AsTask();
        await gated.WaitForBlockedWriteAsync();
        // Barriers use the control path and take no admission capacity; the queued write takes the last permit.
        Task queued = PutAsync(db, "x", "0").AsTask();
        Task firstFlush = db.FlushAsync(Token).AsTask();
        Task secondFlush = db.FlushAsync(Token).AsTask();
        using var cancellation = new CancellationTokenSource();
        Task canceled = db.PutAsync(Bytes("b"), Bytes("2"), null, cancellation.Token).AsTask();
        Assert.False(canceled.IsCompleted);

        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled);
        gated.Open();
        await Task.WhenAll(blocked, queued, firstFlush, secondFlush);
        Assert.Null(Get(db, "b"));
        Assert.Equal("0", Get(db, "x"));

        // The canceled request returned both of its permits.
        await PutAsync(db, "c", "3");
        await PutAsync(db, "d", "4");
        Assert.Equal(4UL, db.VisibleSequence);
        await db.DisposeAsync();
    }

    private static bool IsLog(string path) => path.EndsWith(".log", StringComparison.Ordinal);

    private static async Task WriteBatchAsync(
        StratumDb db, Dictionary<string, List<string>> batches, string owner, int operations, int valueLength)
    {
        var values = new List<string>();
        using var batch = new WriteBatch();
        for (int index = 0; index < operations; index++)
        {
            string value = new((char)('a' + (index % 26)), valueLength);
            values.Add(value);
            batch.Put(Bytes(owner + "/" + index.ToString("D2", CultureInfo.InvariantCulture)), Bytes(value));
        }

        lock (batches)
        {
            batches.Add(owner, values);
        }

        await db.WriteAsync(batch, null, Token);
    }
}
