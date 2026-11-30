using System.Buffers;
using System.Text;
using Stratum.Engine.IO;
using static Stratum.Engine.Tests.Database.DatabaseTestKit;
using static Stratum.Engine.Tests.Database.LsmTestSupport;

namespace Stratum.Engine.Tests.Database;

public sealed class LsmLifecycleTests
{
    private const int KeySpace = 120;

    [Fact]
    public async Task Data_survives_reopen_through_many_rotations_flushes_compactions_and_manifest_rolls()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        var model = new SortedDictionary<string, string>(StringComparer.Ordinal);
        for (int round = 0; round < 3; round++)
        {
            await using StratumDb db = await StratumDb.OpenAsync(path, Small(), fileSystem, 2048, Token);
            AssertMatches(db, model, KeySpace);
            await ApplyWorkloadAsync(db, model, round, 250, KeySpace);
            AssertMatches(db, model, KeySpace);
            if (round % 2 == 1)
            {
                await db.FlushAsync(Token);
            }
        }

        await using StratumDb reopened = await StratumDb.OpenAsync(path, Small(), fileSystem, 2048, Token);
        AssertMatches(reopened, model, KeySpace);
        VersionDescription version = reopened.DescribeCurrentVersion();
        Assert.Contains(version.Files, file => file.Level > 0);
        Assert.Equal(version.LogNumber, version.LiveWalNumbers[0]);

        // Every file in the directory is referenced once background work settles: the collector removed obsolete
        // tables, logs and manifests.
        await WaitForQuiescenceAsync(reopened);
        await WaitUntilAsync(() =>
        {
            VersionDescription settled = reopened.DescribeCurrentVersion();
            return settled.Files.Count == FilesOfKind(fileSystem, path, DatabaseFileKind.Table).Count
                && settled.LiveWalNumbers.Count == FilesOfKind(fileSystem, path, DatabaseFileKind.Log).Count
                && FilesOfKind(fileSystem, path, DatabaseFileKind.Manifest).Count == 1;
        }, "only referenced tables, logs and the current manifest remain");
        Assert.Empty(FilesOfKind(fileSystem, path, DatabaseFileKind.Temporary));
    }

    [Fact]
    public async Task Rotation_raises_wal_rolled_and_flush_installs_level_zero_tables()
    {
        var listener = new RecordingListener();
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        StratumOptions options = Small(listener) with { L0CompactionTrigger = 1000, L0SlowdownTrigger = 1001, L0StopTrigger = 1002 };
        var model = new SortedDictionary<string, string>(StringComparer.Ordinal);
        await using (StratumDb db = await OpenAsync(fileSystem, path, options))
        {
            await ApplyWorkloadAsync(db, model, 7, 400, KeySpace);
            await WaitUntilAsync(() => db.GetStats().ImmutableCount == 0, "every sealed MemTable is flushed");
            VersionDescription version = db.DescribeCurrentVersion();
            Assert.NotEmpty(version.Files);
            Assert.All(version.Files, file => Assert.Equal(0, file.Level));
            Assert.Equal([version.LogNumber], version.LiveWalNumbers);
            AssertMatches(db, model, KeySpace);
        }

        EngineEvent[] rolls = listener.OfKind(EngineEventKind.WalRolled);
        Assert.NotEmpty(rolls);
        foreach (EngineEvent roll in rolls)
        {
            Assert.True(roll.WalRoll!.CurrentNumber > roll.WalRoll.PreviousNumber);
        }

        EngineEvent[] ends = listener.OfKind(EngineEventKind.FlushEnd);
        Assert.Equal(rolls.Length, ends.Length);
        Assert.All(ends, end => Assert.Equal(JobStatus.Succeeded, end.Job!.Status));
        Assert.Equal(listener.OfKind(EngineEventKind.FlushBegin).Length, ends.Length);
        Assert.Empty(listener.OfKind(EngineEventKind.BackgroundError));
    }

    [Fact]
    public async Task Flush_barrier_installs_prior_writes_and_concurrent_barriers_coalesce()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        StratumDb db = await OpenAsync(fileSystem, path, new StratumOptions { SyncMode = SyncMode.None });
        await using var crashed = new CrashedDatabase(db);

        // A barrier over an empty MemTable installs nothing.
        await db.FlushAsync(Token);
        Assert.Empty(db.DescribeCurrentVersion().Files);

        await PutAsync(db, "a", "1");
        await PutAsync(db, "b", "2");
        Task[] barriers = [db.FlushAsync(Token).AsTask(), db.FlushAsync(Token).AsTask(), db.FlushAsync(Token).AsTask()];
        await Task.WhenAll(barriers);

        VersionDescription version = db.DescribeCurrentVersion();
        FileDescription table = Assert.Single(version.Files);
        Assert.Equal((0, 1UL, 2UL), (table.Level, table.SmallestSequence, table.LargestSequence));
        Assert.Equal([version.LogNumber], version.LiveWalNumbers);
        await WaitUntilAsync(() => !fileSystem.FileExists(LogPath(path, 1)), "the flushed log is collected");

        // Installed data no longer depends on any log: a crash keeps it.
        fileSystem.Crash();
        await crashed.DisposeAsync();
        await using StratumDb reopened = await OpenAsync(fileSystem, path);
        Assert.Equal("1", Get(reopened, "a"));
        Assert.Equal("2", Get(reopened, "b"));
        Assert.Equal(2UL, reopened.VisibleSequence);
    }

    [Fact]
    public async Task Barrier_cancellation_cancels_only_the_wait()
    {
        using var gated = new GatedFileSystem(new InMemoryFileSystem(), path => path.EndsWith(".sst", StringComparison.Ordinal));
        string path = NewPath();
        await using StratumDb db = await OpenAsync(gated, path);
        await PutAsync(db, "a", "1");
        gated.Close();
        using var cancellation = new CancellationTokenSource();
        Task barrier = db.FlushAsync(cancellation.Token).AsTask();
        await gated.WaitForBlockedWriteAsync();
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => barrier);
        gated.Open();

        await db.FlushAsync(Token);
        Assert.Single(db.DescribeCurrentVersion().Files);
        Assert.Equal("1", Get(db, "a"));
    }

    [Fact]
    public async Task Compact_range_moves_every_table_to_the_last_level()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        var model = new SortedDictionary<string, string>(StringComparer.Ordinal);
        await using StratumDb db = await OpenAsync(fileSystem, path, Small());
        await ApplyWorkloadAsync(db, model, 3, 250, KeySpace);

        await db.CompactRangeAsync(null, null, Token);
        VersionDescription version = db.DescribeCurrentVersion();
        Assert.NotEmpty(version.Files);
        Assert.All(version.Files, file => Assert.Equal(6, file.Level));
        AssertMatches(db, model, KeySpace);

        // An empty or inverted range has nothing to do.
        await db.CompactRangeAsync(Bytes("b"), Bytes("a"), Token);
        await db.CompactRangeAsync(Bytes(Key(10)), Bytes(Key(20)), Token);
        AssertMatches(db, model, KeySpace);
    }

    [Fact]
    public async Task Snapshots_and_iterators_keep_their_view_across_flush_and_compaction()
    {
        var fileSystem = new InMemoryFileSystem();
        await using StratumDb db = await OpenAsync(fileSystem, NewPath(), Small());
        await PutAsync(db, "k", "old");
        await PutAsync(db, "gone", "here");
        Snapshot snapshot = db.AcquireSnapshot();
        Assert.Equal(2UL, snapshot.Sequence);
        Assert.False(snapshot.IsDisposed);
        StratumIterator pinned = db.CreateIterator(new ReadOptions { Snapshot = snapshot });
        await PutAsync(db, "k", "new");
        await db.DeleteAsync(Bytes("gone"), null, Token);

        await db.CompactRangeAsync(null, null, Token);
        Assert.All(db.DescribeCurrentVersion().Files, file => Assert.Equal(6, file.Level));

        var options = new ReadOptions { Snapshot = snapshot };
        Assert.Equal("old", Read(db, "k", options));
        Assert.Equal("here", Read(db, "gone", options));
        Assert.Equal("new", Get(db, "k"));
        Assert.Null(Get(db, "gone"));
        Assert.Equal(["gone", "k"], Keys(db, options));
        Assert.Equal(["k"], Keys(db));

        EngineStats stats = db.GetStats();
        Assert.Equal(1, stats.SnapshotCount);
        Assert.Equal(2UL, stats.OldestRetainedSequence);

        // The iterator owns its own retention and survives the snapshot.
        snapshot.Dispose();
        snapshot.Dispose();
        Assert.True(snapshot.IsDisposed);
        Assert.Throws<ObjectDisposedException>(() => Read(db, "k", options));
        Assert.Throws<ObjectDisposedException>(() => db.CreateIterator(options));
        pinned.SeekToFirst();
        Assert.Equal("gone", Encoding.UTF8.GetString(pinned.Key));
        Assert.Equal(2UL, pinned.SnapshotSequence);
        Assert.Equal(2UL, db.GetStats().OldestRetainedSequence);
        pinned.Dispose();

        stats = db.GetStats();
        Assert.Equal(0, stats.SnapshotCount);
        Assert.Null(stats.OldestRetainedSequence);
        await db.CompactRangeAsync(null, null, Token);
        Assert.Equal("new", Get(db, "k"));
    }

    [Fact]
    public async Task Foreign_snapshots_are_rejected()
    {
        await using StratumDb first = await OpenAsync(new InMemoryFileSystem(), NewPath());
        await using StratumDb second = await OpenAsync(new InMemoryFileSystem(), NewPath());
        using Snapshot foreign = second.AcquireSnapshot();
        var options = new ReadOptions { Snapshot = foreign };
        Assert.Throws<ArgumentException>(() => Read(first, "k", options));
        Assert.Throws<ArgumentException>(() => first.CreateIterator(options));
    }

    [Fact]
    public async Task Disposal_invalidates_outstanding_snapshots_and_iterators()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        StratumDb db = await OpenAsync(fileSystem, path, Small());
        var model = new SortedDictionary<string, string>(StringComparer.Ordinal);
        await ApplyWorkloadAsync(db, model, 11, 150, KeySpace);
        var snapshots = new List<Snapshot>();
        for (int index = 0; index < 70; index++)
        {
            Snapshot snapshot = db.AcquireSnapshot();
            if (index % 2 == 0)
            {
                snapshot.Dispose();
            }

            snapshots.Add(snapshot);
        }

        StratumIterator iterator = db.CreateIterator();
        iterator.SeekToFirst();
        StratumIterator onSnapshot = db.CreateIterator(new ReadOptions { Snapshot = snapshots[^1] });

        await db.DisposeAsync();
        Assert.All(snapshots, snapshot => Assert.True(snapshot.IsDisposed));
        Assert.Throws<ObjectDisposedException>(() => iterator.Next());
        Assert.Throws<ObjectDisposedException>(() => onSnapshot.SeekToFirst());
        iterator.Dispose();
        onSnapshot.Dispose();
        Assert.Equal(StratumErrorCode.Disposed, Assert.Throws<StratumException>(() => db.AcquireSnapshot()).Code);
        Assert.Equal(StratumErrorCode.Disposed, Assert.Throws<StratumException>(() => db.GetStats()).Code);
        Assert.Equal(StratumErrorCode.Disposed,
            Assert.Throws<StratumException>(() => db.DescribeCurrentVersion()).Code);
        Assert.Equal(StratumErrorCode.Disposed, (await Assert.ThrowsAsync<StratumException>(
            () => db.CompactRangeAsync(null, null, Token).AsTask())).Code);

        await using StratumDb reopened = await OpenAsync(fileSystem, path, Small());
        AssertMatches(reopened, model, KeySpace);
    }

    [Fact]
    public async Task Read_only_open_of_a_crashed_multi_segment_layout_writes_nothing()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        StratumOptions options = Small() with { SyncMode = SyncMode.Always };
        var model = new SortedDictionary<string, string>(StringComparer.Ordinal);
        StratumDb db = await OpenAsync(fileSystem, path, options);
        await using (var crashed = new CrashedDatabase(db))
        {
            await ApplyWorkloadAsync(db, model, 5, 200, KeySpace);
            fileSystem.Crash();
        }

        string[] before = fileSystem.ListFiles(path);
        fileSystem.ClearBoundaries();
        await using (StratumDb readOnly = await OpenAsync(fileSystem, path, options with { ReadOnly = true }))
        {
            AssertMatches(readOnly, model, KeySpace);
            Assert.Null(readOnly.Writer);
            Assert.Equal(StratumErrorCode.ReadOnly, (await Assert.ThrowsAsync<StratumException>(
                () => readOnly.CompactRangeAsync(null, null, Token).AsTask())).Code);
            using Snapshot snapshot = readOnly.AcquireSnapshot();
            AssertMatches(readOnly, model, KeySpace, new ReadOptions { Snapshot = snapshot });
        }

        Assert.DoesNotContain(fileSystem.Boundaries, boundary => boundary.Operation is FileSystemOperation.Write
            or FileSystemOperation.Create or FileSystemOperation.Delete or FileSystemOperation.Rename
            or FileSystemOperation.Truncate or FileSystemOperation.Flush or FileSystemOperation.SyncDirectory);
        Assert.Equal(before, fileSystem.ListFiles(path));

        await using StratumDb writable = await OpenAsync(fileSystem, path, options);
        AssertMatches(writable, model, KeySpace);
    }

    [Fact]
    public async Task Identity_mismatches_fail_open()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        await using (StratumDb db = await OpenAsync(fileSystem, path,
            new StratumOptions { PrefixExtractor = new TwoBytePrefixExtractor() }))
        {
            await PutAsync(db, "ab", "1");
        }

        StratumException comparer = await Assert.ThrowsAsync<StratumException>(() => OpenAsync(fileSystem, path,
            new StratumOptions { Comparer = new RenamedComparer() }).AsTask());
        Assert.Equal(StratumErrorCode.IdentityMismatch, comparer.Code);
        StratumException extractor = await Assert.ThrowsAsync<StratumException>(() => OpenAsync(fileSystem, path,
            new StratumOptions { PrefixExtractor = new OneBytePrefixExtractor() }).AsTask());
        Assert.Equal(StratumErrorCode.IdentityMismatch, extractor.Code);

        // Without a configured extractor the recorded one stays sticky.
        await using (StratumDb db = await OpenAsync(fileSystem, path))
        {
            Assert.Equal("1", Get(db, "ab"));
        }

        await Assert.ThrowsAsync<StratumException>(() => OpenAsync(fileSystem, path,
            new StratumOptions { PrefixExtractor = new OneBytePrefixExtractor() }).AsTask());
    }

    [Fact]
    public async Task Missing_referenced_table_fails_open_with_its_name()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        string table;
        await using (StratumDb db = await OpenAsync(fileSystem, path))
        {
            await PutAsync(db, "a", "1");
            await db.FlushAsync(Token);
            table = DatabaseFileNames.Table((long)Assert.Single(db.DescribeCurrentVersion().Files).Number);
        }

        fileSystem.DeleteFile(Path.Combine(path, table));
        StratumCorruptionException corruption = await Assert.ThrowsAsync<StratumCorruptionException>(
            () => OpenAsync(fileSystem, path).AsTask());
        Assert.Equal(table, corruption.FileName);
        await Assert.ThrowsAsync<StratumCorruptionException>(
            () => OpenAsync(fileSystem, path, new StratumOptions { ReadOnly = true }).AsTask());
    }

    [Fact]
    public async Task Oversized_last_segment_is_flushed_during_recovery_and_a_fresh_segment_is_created()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        SeedManifest(fileSystem, path, 1, highestNumber: 3);
        WriteLog(fileSystem, path, 1, Record(1, ("a", "1")), Record(2, ("b", "2")));
        WriteLog(fileSystem, path, 2);
        WriteLog(fileSystem, path, 3, Record(3, ("c", new string('c', 3000))), Record(4, ("a", null)));

        await using (StratumDb db = await OpenAsync(fileSystem, path, new StratumOptions { MemTableBytes = 2048 }))
        {
            VersionDescription version = db.DescribeCurrentVersion();
            Assert.Equal(2, version.Files.Count);
            Assert.All(version.Files, file => Assert.Equal(0, file.Level));
            Assert.True(version.LogNumber > 3);
            Assert.Equal([version.LogNumber], version.LiveWalNumbers);
            Assert.Equal([DatabaseFileNames.Log((long)version.LogNumber)], FilesOfKind(fileSystem, path, DatabaseFileKind.Log));
            Assert.Equal(4UL, db.VisibleSequence);
            Assert.Null(Get(db, "a"));
            Assert.Equal("2", Get(db, "b"));
            await PutAsync(db, "d", "4");
        }

        await using StratumDb reopened = await OpenAsync(fileSystem, path);
        Assert.Equal(5UL, reopened.VisibleSequence);
        Assert.Equal(["b", "c", "d"], Keys(reopened));
    }

    [Fact]
    public async Task Writable_recovery_flushes_earlier_segments_and_keeps_the_last_active()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        SeedManifest(fileSystem, path, 2, highestNumber: 4);
        WriteLog(fileSystem, path, 1, Record(1, ("stale", "x")));
        WriteLog(fileSystem, path, 2, Record(5, ("a", "1")));
        WriteLog(fileSystem, path, 3, Record(6, ("b", "2")), Record(7, ("a", "3")));
        long[] last = WriteLog(fileSystem, path, 4, Record(8, ("c", "4")));

        // Read-only first: every live segment gets its own MemTable and nothing is written.
        fileSystem.CreateFile(Path.Combine(path, "LOCK")).Dispose();
        fileSystem.ClearBoundaries();
        await using (StratumDb readOnly = await OpenAsync(fileSystem, path, new StratumOptions { ReadOnly = true }))
        {
            VersionDescription version = readOnly.DescribeCurrentVersion();
            Assert.Equal([2UL, 3UL, 4UL], version.LiveWalNumbers);
            Assert.Empty(version.Files);
            Assert.Equal(2, readOnly.GetStats().ImmutableCount);
            Assert.Equal(["a", "b", "c"], Keys(readOnly));
            Assert.Equal("3", Get(readOnly, "a"));
            Assert.Null(Get(readOnly, "stale"));
            Assert.Equal(8UL, readOnly.VisibleSequence);
        }

        Assert.DoesNotContain(fileSystem.Boundaries, boundary => boundary.Operation is FileSystemOperation.Write
            or FileSystemOperation.Create or FileSystemOperation.Delete or FileSystemOperation.Flush);

        await using (StratumDb db = await OpenAsync(fileSystem, path))
        {
            VersionDescription version = db.DescribeCurrentVersion();
            Assert.Equal(2, version.Files.Count);
            Assert.Equal(4UL, version.LogNumber);
            Assert.Equal([4UL], version.LiveWalNumbers);
            Assert.Equal(["000004.log"], FilesOfKind(fileSystem, path, DatabaseFileKind.Log));
            Assert.Equal(last[^1], ReadFile(fileSystem, LogPath(path, 4)).Length);
            Assert.Equal(0, db.GetStats().ImmutableCount);
            await PutAsync(db, "d", "5");
        }

        await using StratumDb reopened = await OpenAsync(fileSystem, path);
        Assert.Equal(["a", "b", "c", "d"], Keys(reopened));
        Assert.Equal(9UL, reopened.VisibleSequence);
    }

    private static string? Read(StratumDb db, string key, ReadOptions options)
    {
        var destination = new ArrayBufferWriter<byte>();
        return db.TryGet(Bytes(key), destination, options) ? Encoding.UTF8.GetString(destination.WrittenSpan) : null;
    }
}
