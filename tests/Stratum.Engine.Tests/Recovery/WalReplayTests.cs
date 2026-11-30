using Stratum.Engine.IO;
using Stratum.Engine.Recovery;
using static Stratum.Engine.Tests.Database.DatabaseTestKit;

namespace Stratum.Engine.Tests.Recovery;

public sealed class WalReplayTests
{
    private static readonly FileSystemOperation[] MutatingOperations =
    [
        FileSystemOperation.CreateDirectory, FileSystemOperation.Create, FileSystemOperation.Write,
        FileSystemOperation.Truncate, FileSystemOperation.Flush, FileSystemOperation.Rename,
        FileSystemOperation.Delete, FileSystemOperation.SyncDirectory,
    ];

    [Fact]
    public async Task Reopen_replays_every_segment_in_order()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        await using (StratumDb db = await OpenAsync(fileSystem, path))
        {
            await PutAsync(db, "a", "1");
            await PutAsync(db, "b", "1");
        }

        await using (StratumDb db = await OpenAsync(fileSystem, path))
        {
            Assert.Empty(db.RecoveryFindings);
            Assert.Equal(2UL, db.VisibleSequence);
            await PutAsync(db, "a", "2");
            await db.DeleteAsync(Bytes("b"), null, Token);
        }

        await using StratumDb reopened = await OpenAsync(fileSystem, path);
        Assert.Equal(4UL, reopened.VisibleSequence);
        Assert.Equal("2", Get(reopened, "a"));
        Assert.Null(Get(reopened, "b"));
        // The last segment stays active across reopens; every writable open installs a fresh manifest and the
        // replaced ones are collected.
        Assert.Equal([1UL], reopened.DescribeCurrentVersion().LiveWalNumbers);
        Assert.Equal(["000001.log"], FilesOfKind(fileSystem, path, DatabaseFileKind.Log));
        Assert.Equal(["MANIFEST-000006"], FilesOfKind(fileSystem, path, DatabaseFileKind.Manifest));
        Assert.Empty(reopened.RecoveryFindings);
    }

    [Fact]
    public async Task Torn_tail_of_the_last_segment_is_truncated_and_reported()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        SeedManifest(fileSystem, path, 1);
        long[] offsets = WriteLog(fileSystem, path, 1,
            Record(1, ("a", "1")), Record(2, ("b", "2")), Record(3, ("c", new string('c', 300))));
        string log = LogPath(path, 1);
        long tornLength = offsets[3] - 5;
        Truncate(fileSystem, log, tornLength);

        await using (StratumDb db = await OpenAsync(fileSystem, path))
        {
            WalRecoveryFinding finding = Assert.Single(db.RecoveryFindings);
            Assert.Equal("000001.log", finding.FileName);
            Assert.Equal(offsets[2], finding.Offset);
            Assert.Equal(tornLength - offsets[2], finding.DiscardedBytes);
            Assert.True(finding.Truncated);
            Assert.False(string.IsNullOrEmpty(finding.Reason));
            Assert.Equal(2UL, db.VisibleSequence);
            Assert.Equal("2", Get(db, "b"));
            Assert.Null(Get(db, "c"));
            Assert.Equal(offsets[2], ReadFile(fileSystem, log).Length);
            Assert.Equal([1UL], db.DescribeCurrentVersion().LiveWalNumbers);

            await PutAsync(db, "c", "new");
        }

        await using StratumDb reopened = await OpenAsync(fileSystem, path);
        Assert.Empty(reopened.RecoveryFindings);
        Assert.Equal("new", Get(reopened, "c"));
        Assert.Equal(3UL, reopened.VisibleSequence);
    }

    [Fact]
    public async Task Last_segment_defect_discards_later_complete_records()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        SeedManifest(fileSystem, path, 1);
        long[] offsets = WriteLog(fileSystem, path, 1, Record(1, ("a", "1")), Record(2, ("b", "2")), Record(3, ("c", "3")));
        string log = LogPath(path, 1);
        Overwrite(fileSystem, log, offsets[1] + 7 + 13, [0xFF]);

        await using StratumDb db = await OpenAsync(fileSystem, path, new StratumOptions { ParanoidChecks = false });
        WalRecoveryFinding finding = Assert.Single(db.RecoveryFindings);
        Assert.Equal(offsets[1], finding.Offset);
        Assert.Equal(offsets[3] - offsets[1], finding.DiscardedBytes);
        Assert.Equal(["a"], Keys(db));
    }

    [Fact]
    public async Task Read_only_open_applies_the_same_cutoff_without_touching_files()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        await using (StratumDb created = await OpenAsync(fileSystem, path))
        {
            await PutAsync(created, "seed", "0");
        }

        long[] offsets = WriteLog(fileSystem, path, 5, Record(2, ("a", "1")), Record(3, ("b", "2")));
        string log = LogPath(path, 5);
        Truncate(fileSystem, log, offsets[2] - 1);
        byte[] before = ReadFile(fileSystem, log);
        string[] filesBefore = fileSystem.ListFiles(path);
        fileSystem.ClearBoundaries();

        await using (StratumDb db = await OpenAsync(fileSystem, path, new StratumOptions { ReadOnly = true }))
        {
            WalRecoveryFinding finding = Assert.Single(db.RecoveryFindings);
            Assert.Equal(new WalRecoveryFinding("000005.log", offsets[1], offsets[2] - 1 - offsets[1], finding.Reason, false),
                finding);
            Assert.Equal(2UL, db.VisibleSequence);
            Assert.Equal("0", Get(db, "seed"));
            Assert.Equal("1", Get(db, "a"));
            Assert.Null(Get(db, "b"));

            await AssertReadOnlyAsync(() => PutAsync(db, "x", "1").AsTask());
            await AssertReadOnlyAsync(() => db.DeleteAsync(Bytes("x"), null, Token).AsTask());
            using var batch = new WriteBatch();
            await AssertReadOnlyAsync(() => db.WriteAsync(batch, null, Token).AsTask());
            batch.Put(Bytes("x"), Bytes("1"));
            await AssertReadOnlyAsync(() => db.WriteAsync(batch, null, Token).AsTask());
            await AssertReadOnlyAsync(() => db.FlushAsync(Token).AsTask());
        }

        Assert.DoesNotContain(fileSystem.Boundaries, boundary => Array.IndexOf(MutatingOperations, boundary.Operation) >= 0);
        Assert.Equal(before, ReadFile(fileSystem, log));
        Assert.Equal(filesBefore, fileSystem.ListFiles(path));
    }

    [Fact]
    public async Task Earlier_segment_damage_fails_open_with_paranoid_checks_and_is_salvaged_without()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();

        SeedManifest(fileSystem, path, 1, highestNumber: 2);
        // The damaged record spans two blocks, so the reader resynchronizes at the next block and finds record 3.
        long[] offsets = WriteLog(fileSystem, path, 1,
            Record(1, ("a", "1")), Record(2, ("b", new string('b', 40000))), Record(3, ("c", "3")));
        WriteLog(fileSystem, path, 2, Record(4, ("d", "4")));
        Overwrite(fileSystem, LogPath(path, 1), offsets[1] + 7 + 13, [0xFF]);
        fileSystem.CreateFile(Path.Combine(path, "LOCK")).Dispose();
        string[] filesBefore = fileSystem.ListFiles(path);

        StratumCorruptionException corruption = await Assert.ThrowsAsync<StratumCorruptionException>(
            () => OpenAsync(fileSystem, path).AsTask());
        Assert.Equal("000001.log", corruption.FileName);
        Assert.Equal(offsets[1], corruption.Offset);
        Assert.Equal(filesBefore, fileSystem.ListFiles(path));

        await using StratumDb db = await OpenAsync(fileSystem, path, new StratumOptions { ParanoidChecks = false });
        WalRecoveryFinding finding = Assert.Single(db.RecoveryFindings);
        Assert.Equal(("000001.log", offsets[1], offsets[2] - offsets[1], false),
            (finding.FileName, finding.Offset, finding.DiscardedBytes, finding.Truncated));
        Assert.Equal(["a", "c", "d"], Keys(db));
        Assert.Equal(4UL, db.VisibleSequence);
    }

    [Fact]
    public async Task Salvage_merges_adjacent_damage_and_reports_a_range_ending_at_end_of_file()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        byte[] zeroCount = new byte[12];
        zeroCount[0] = 9;
        SeedManifest(fileSystem, path, 1, highestNumber: 2);
        long[] offsets = WriteLog(fileSystem, path, 1,
            Record(1, ("a", "1")), zeroCount, zeroCount, Record(2, ("d", "4")), Record(3, ("e", new string('e', 40000))));
        WriteLog(fileSystem, path, 2, Record(4, ("f", "6")));
        Overwrite(fileSystem, LogPath(path, 1), offsets[4] + 7 + 13, [0xFF]);

        await using StratumDb db = await OpenAsync(fileSystem, path, new StratumOptions { ParanoidChecks = false });
        Assert.Equal(2, db.RecoveryFindings.Count);
        Assert.Equal((offsets[1], offsets[3] - offsets[1]), (db.RecoveryFindings[0].Offset, db.RecoveryFindings[0].DiscardedBytes));
        Assert.Equal((offsets[4], offsets[5] - offsets[4]), (db.RecoveryFindings[1].Offset, db.RecoveryFindings[1].DiscardedBytes));
        Assert.Equal(["a", "d", "f"], Keys(db));
        Assert.Equal(4UL, db.VisibleSequence);
    }

    [Fact]
    public async Task Earlier_sequence_order_violation_fails_open_or_is_skipped()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        SeedManifest(fileSystem, path, 1, highestNumber: 2);
        long[] offsets = WriteLog(fileSystem, path, 1,
            Record(1, ("a", "1")), Record(1, ("b", "2")), Record(2, ("c", "3")), Record(2, ("d", "4")));

        WriteLog(fileSystem, path, 2, Record(3, ("e", "5")));

        StratumCorruptionException corruption = await Assert.ThrowsAsync<StratumCorruptionException>(
            () => OpenAsync(fileSystem, path).AsTask());
        Assert.Equal(("000001.log", offsets[1]), (corruption.FileName, corruption.Offset));
        Assert.Contains("sequence", corruption.Message, StringComparison.Ordinal);

        await using StratumDb db = await OpenAsync(fileSystem, path, new StratumOptions { ParanoidChecks = false });
        Assert.Equal(2, db.RecoveryFindings.Count);
        Assert.Equal((offsets[1], offsets[2] - offsets[1], false),
            (db.RecoveryFindings[0].Offset, db.RecoveryFindings[0].DiscardedBytes, db.RecoveryFindings[0].Truncated));
        Assert.Equal((offsets[3], offsets[4] - offsets[3], false),
            (db.RecoveryFindings[1].Offset, db.RecoveryFindings[1].DiscardedBytes, db.RecoveryFindings[1].Truncated));
        Assert.Equal(["a", "c", "e"], Keys(db));
        Assert.Equal(3UL, db.VisibleSequence);
        // The salvaged earlier segment was flushed to a table; LogNumber moved past it, so it was collected.
        VersionDescription version = db.DescribeCurrentVersion();
        Assert.Equal(2UL, version.LogNumber);
        Assert.Single(version.Files);
        Assert.False(fileSystem.FileExists(LogPath(path, 1)));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task Last_segment_sequence_regression_stops_at_the_record(bool paranoid, bool writable)
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        SeedManifest(fileSystem, path, 1);
        long[] offsets = WriteLog(fileSystem, path, 1,
            Record(1, ("a", "1")), Record(1, ("b", "2")), Record(2, ("c", "3")));
        fileSystem.CreateFile(Path.Combine(path, "LOCK")).Dispose();

        await using StratumDb db = await OpenAsync(fileSystem, path,
            new StratumOptions { ParanoidChecks = paranoid, ReadOnly = !writable });
        WalRecoveryFinding finding = Assert.Single(db.RecoveryFindings);
        Assert.Equal((offsets[1], offsets[3] - offsets[1], writable),
            (finding.Offset, finding.DiscardedBytes, finding.Truncated));
        Assert.Contains("sequence", finding.Reason, StringComparison.Ordinal);
        Assert.Equal(["a"], Keys(db));
        Assert.Equal(1UL, db.VisibleSequence);
        Assert.Equal(writable ? offsets[1] : offsets[3], ReadFile(fileSystem, LogPath(path, 1)).Length);
    }
    [Fact]
    public async Task Payload_validation_defect_is_treated_as_a_record_defect()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        byte[] zeroCount = new byte[12];
        zeroCount[0] = 9;
        SeedManifest(fileSystem, path, 1, highestNumber: 2);
        long[] earlier = WriteLog(fileSystem, path, 1, Record(1, ("a", "1")), zeroCount, Record(2, ("b", "2")));
        long[] last = WriteLog(fileSystem, path, 2, Record(3, ("c", "3")), zeroCount, Record(4, ("d", "4")));

        StratumCorruptionException corruption = await Assert.ThrowsAsync<StratumCorruptionException>(
            () => OpenAsync(fileSystem, path).AsTask());
        Assert.Equal(("000001.log", earlier[1]), (corruption.FileName, corruption.Offset));
        Assert.Contains("zero entries", corruption.Message, StringComparison.Ordinal);

        await using StratumDb db = await OpenAsync(fileSystem, path, new StratumOptions { ParanoidChecks = false });
        Assert.Equal(2, db.RecoveryFindings.Count);
        Assert.Equal(("000001.log", earlier[1], earlier[2] - earlier[1], false),
            (db.RecoveryFindings[0].FileName, db.RecoveryFindings[0].Offset, db.RecoveryFindings[0].DiscardedBytes,
                db.RecoveryFindings[0].Truncated));
        Assert.Equal(("000002.log", last[1], last[3] - last[1], true),
            (db.RecoveryFindings[1].FileName, db.RecoveryFindings[1].Offset, db.RecoveryFindings[1].DiscardedBytes,
                db.RecoveryFindings[1].Truncated));
        Assert.Contains("zero entries", db.RecoveryFindings[1].Reason, StringComparison.Ordinal);
        Assert.Equal(["a", "b", "c"], Keys(db));
        Assert.Equal(3UL, db.VisibleSequence);
    }

    [Theory]
    [InlineData("000002.sst")]
    [InlineData("000003.log")]
    public async Task Missing_current_beside_data_is_corruption_and_nothing_is_touched(string name)
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        WriteLog(fileSystem, path, 1);
        WriteLog(fileSystem, path, name, Record(1, ("a", "1")));
        fileSystem.CreateFile(Path.Combine(path, "MANIFEST-000004")).Dispose();
        fileSystem.CreateFile(Path.Combine(path, "LOCK")).Dispose();
        string[] before = fileSystem.ListFiles(path);

        StratumCorruptionException corruption = await Assert.ThrowsAsync<StratumCorruptionException>(
            () => OpenAsync(fileSystem, path).AsTask());
        Assert.Equal("CURRENT", corruption.FileName);
        Assert.Contains(name, corruption.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<StratumCorruptionException>(
            () => OpenAsync(fileSystem, path, new StratumOptions { ReadOnly = true }).AsTask());
        Assert.Equal(before, fileSystem.ListFiles(path));
    }

    [Fact]
    public async Task Interrupted_creation_is_cleaned_up_and_initialized_only_when_creation_is_allowed()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        WriteLog(fileSystem, path, 6);
        WriteLog(fileSystem, path, "MANIFEST-000004", Record(1, ("a", "1")));
        fileSystem.CreateFile(Path.Combine(path, "000005.dbtmp")).Dispose();
        fileSystem.CreateFile(Path.Combine(path, "LOCK")).Dispose();
        string[] before = fileSystem.ListFiles(path);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => OpenAsync(fileSystem, path, new StratumOptions { CreateIfMissing = false }).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => OpenAsync(fileSystem, path, new StratumOptions { ReadOnly = true }).AsTask());
        Assert.Equal(before, fileSystem.ListFiles(path));
        fileSystem.CreateFile(Path.Combine(path, "notes.txt")).Dispose();
        before = fileSystem.ListFiles(path);

        // An unrelated file is outside the interrupted-creation whitelist: corruption, and nothing is touched.
        StratumCorruptionException corruption = await Assert.ThrowsAsync<StratumCorruptionException>(
            () => OpenAsync(fileSystem, path).AsTask());
        Assert.Equal("CURRENT", corruption.FileName);
        Assert.Contains("notes.txt", corruption.Message, StringComparison.Ordinal);
        Assert.Equal(before, fileSystem.ListFiles(path));
        fileSystem.DeleteFile(Path.Combine(path, "notes.txt"));

        await using (StratumDb db = await OpenAsync(fileSystem, path))
        {
            // Staging files are removed and their numbers are never reused.
            VersionDescription version = db.DescribeCurrentVersion();
            Assert.Equal(7UL, version.LogNumber);
            Assert.Equal(8UL, version.ManifestNumber);
            Assert.Equal(["000007.log"], FilesOfKind(fileSystem, path, DatabaseFileKind.Log));
            Assert.Equal(["MANIFEST-000008"], FilesOfKind(fileSystem, path, DatabaseFileKind.Manifest));
            Assert.Empty(FilesOfKind(fileSystem, path, DatabaseFileKind.Temporary));
            await PutAsync(db, "k", "v");
        }

        await using StratumDb reopened = await OpenAsync(fileSystem, path);
        Assert.Equal("v", Get(reopened, "k"));
    }

    [Fact]
    public async Task Unrecognized_files_are_ignored_and_kept()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        SeedManifest(fileSystem, path, 7);
        WriteLog(fileSystem, path, 7, Record(1, ("a", "1")));
        fileSystem.CreateFile(Path.Combine(path, "notes.txt")).Dispose();
        fileSystem.CreateFile(Path.Combine(path, "12.log")).Dispose();

        await using (StratumDb db = await OpenAsync(fileSystem, path))
        {
            Assert.Equal("1", Get(db, "a"));
        }

        Assert.True(fileSystem.FileExists(Path.Combine(path, "notes.txt")));
        Assert.True(fileSystem.FileExists(Path.Combine(path, "12.log")));
        Assert.Equal(["000007.log"], FilesOfKind(fileSystem, path, DatabaseFileKind.Log));
    }

    [Fact]
    public async Task Segments_keep_their_directory_names_and_duplicate_numbers_fail_open()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        SeedManifest(fileSystem, path, 1);
        long[] offsets = WriteLog(fileSystem, path, "0000001.log", Record(1, ("a", "1")), Record(2, ("b", "2")));
        Truncate(fileSystem, Path.Combine(path, "0000001.log"), offsets[2] - 1);

        await using (StratumDb db = await OpenAsync(fileSystem, path))
        {
            WalRecoveryFinding finding = Assert.Single(db.RecoveryFindings);
            Assert.Equal(("0000001.log", offsets[1], true), (finding.FileName, finding.Offset, finding.Truncated));
            Assert.Equal("1", Get(db, "a"));
            Assert.Equal(["0000001.log"], FilesOfKind(fileSystem, path, DatabaseFileKind.Log));
        }

        WriteLog(fileSystem, path, 1, Record(3, ("c", "3")));
        StratumCorruptionException corruption = await Assert.ThrowsAsync<StratumCorruptionException>(
            () => OpenAsync(fileSystem, path).AsTask());
        Assert.True(corruption.FileName is "000001.log" or "0000001.log");
        Assert.Contains("share one file number", corruption.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Read_only_open_does_not_need_a_free_file_number()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        SeedManifest(fileSystem, path, 1);
        WriteLog(fileSystem, path, long.MaxValue, Record(1, ("a", "1")));
        fileSystem.CreateFile(Path.Combine(path, "LOCK")).Dispose();

        await using (StratumDb db = await OpenAsync(fileSystem, path, new StratumOptions { ReadOnly = true }))
        {
            Assert.Equal("1", Get(db, "a"));
            Assert.Equal(1UL, db.VisibleSequence);
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => OpenAsync(fileSystem, path).AsTask());
        await using StratumDb again = await OpenAsync(fileSystem, path, new StratumOptions { ReadOnly = true });
        Assert.Equal("1", Get(again, "a"));
    }

    private static async Task AssertReadOnlyAsync(Func<Task> action)
    {
        StratumException exception = await Assert.ThrowsAsync<StratumException>(action);
        Assert.Equal(StratumErrorCode.ReadOnly, exception.Code);
    }
}
