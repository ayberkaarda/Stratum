using Stratum.Engine.IO;
using Stratum.Engine.Primitives;
using Stratum.Engine.SSTable;
using Stratum.Engine.Tests.Database;
using Stratum.Engine.Version;
using Stratum.Engine.Wal;
using static Stratum.Engine.Tests.Database.DatabaseTestKit;
using static Stratum.Engine.Tests.Database.LsmTestSupport;
using static Stratum.Engine.Tests.Recovery.VerificationTestKit;

namespace Stratum.Engine.Tests.Recovery;

public sealed class OfflineVerificationTests
{
    private static ValueTask<VerifyReport> VerifyAsync(IFileSystem fileSystem, string path, StratumOptions? options = null,
        CancellationToken? ct = null) =>
        StratumDb.VerifyAsync(path, options ?? Quiet(), fileSystem, ct ?? Token);

    [Fact]
    public async Task Healthy_database_after_many_flushes_and_compactions_verifies_clean_without_changing_a_byte()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        var model = new SortedDictionary<string, string>();
        await using (StratumDb db = await StratumDb.OpenAsync(path, Small(), fileSystem, manifestRollBytes: 2048, Token))
        {
            for (int round = 0; round < 6; round++)
            {
                await ApplyWorkloadAsync(db, model, round, 150, 120);
                await db.FlushAsync(Token);
            }

            await db.CompactRangeAsync(null, null, Token);
            await ApplyWorkloadAsync(db, model, 99, 40, 120);
        }

        SortedDictionary<string, byte[]> before = Snapshot(fileSystem, path);
        VerifyReport report = await VerifyAsync(fileSystem, path, Small());
        Assert.True(report.IsValid && report.Complete, Describe(report.Findings));
        Assert.Empty(report.Findings);
        Assert.Equal(0, report.DiscardedWalBytes);

        List<(int Level, FileMetadata File)> tables = LiveTables(fileSystem, path);
        Assert.Contains(tables, table => table.Level > 0);
        ulong logNumber;
        using (var versions = VersionSet.Recover(fileSystem, path, Small()))
        {
            logNumber = versions.LogNumber;
        }

        List<string> logs = FilesOfKind(fileSystem, path, DatabaseFileKind.Log).FindAll(name =>
            DatabaseFileNames.TryParse(name, out _, out long number) && (ulong)number >= logNumber);
        Assert.Equal(1 + 1 + tables.Count + logs.Count, report.FilesChecked);
        long bytes = before["CURRENT"].Length + ReadFile(fileSystem, ManifestPath(fileSystem, path)).Length;
        foreach ((_, FileMetadata file) in tables)
        {
            bytes += file.Size;
        }

        foreach (string log in logs)
        {
            bytes += before[log].Length;
        }

        Assert.Equal(bytes, report.BytesChecked);
        AssertUnchanged(before, fileSystem, path);
        await using StratumDb reopened = await OpenAsync(fileSystem, path, Small());
        AssertMatches(reopened, model, 120);
    }

    [Fact]
    public async Task Flipped_byte_in_a_data_block_is_reported_at_that_block()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        await CreateAsync(fileSystem, path);
        string table = TablePath(fileSystem, path);
        (IReadOnlyList<BlockDescription> blocks, _) = await DescribeAsync(fileSystem, table);
        BlockDescription data = Block(blocks, BlockKind.Data);
        FlipByte(fileSystem, table, (long)data.Handle.Offset + 3);
        SortedDictionary<string, byte[]> before = Snapshot(fileSystem, path);

        VerifyReport report = await VerifyAsync(fileSystem, path);
        Assert.False(report.IsValid);
        Assert.True(report.Complete);
        InspectionFinding finding = Single(report, "block-checksum-mismatch");
        Assert.Equal((Path.GetFileName(table), (long)data.Handle.Offset, (long)data.Handle.Size + 5),
            (finding.FileName, finding.Offset, finding.Length));
        AssertUnchanged(before, fileSystem, path);
    }

    [Theory]
    [InlineData(BlockKind.Index)]
    [InlineData(BlockKind.Metaindex)]
    [InlineData(BlockKind.Properties)]
    [InlineData(BlockKind.KeyFilter)]
    public async Task Flipped_byte_in_a_metadata_block_is_reported_at_that_block(BlockKind kind)
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        await CreateAsync(fileSystem, path);
        string table = TablePath(fileSystem, path);
        (IReadOnlyList<BlockDescription> blocks, _) = await DescribeAsync(fileSystem, table);
        BlockDescription block = Block(blocks, kind);
        FlipByte(fileSystem, table, (long)block.Handle.Offset + 1);

        VerifyReport report = await VerifyAsync(fileSystem, path);
        Assert.False(report.IsValid);
        InspectionFinding finding = Single(report, "block-checksum-mismatch");
        Assert.Equal((Path.GetFileName(table), (long)block.Handle.Offset, (long)block.Handle.Size + 5),
            (finding.FileName, finding.Offset, finding.Length));
    }

    [Fact]
    public async Task Damaged_footer_and_truncated_table_are_reported_at_the_footer()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        await CreateAsync(fileSystem, path);
        string first = TablePath(fileSystem, path, 0);
        string second = TablePath(fileSystem, path, 1);
        long firstLength = ReadFile(fileSystem, first).Length;
        long secondLength = ReadFile(fileSystem, second).Length;
        FlipByte(fileSystem, first, firstLength - 2);
        Truncate(fileSystem, second, secondLength - 10);

        VerifyReport report = await VerifyAsync(fileSystem, path);
        Assert.False(report.IsValid);
        Assert.Contains(report.Findings, finding => finding is
        {
            Code: "block-structure-invalid", Length: 52,
        } && finding.FileName == Path.GetFileName(first) && finding.Offset == firstLength - 52);
        Assert.Contains(report.Findings, finding => finding.Code == "block-structure-invalid"
            && finding.FileName == Path.GetFileName(second) && finding.Offset == secondLength - 10 - 52);
        InspectionFinding size = Single(report, "table-metadata-mismatch");
        Assert.Equal((Path.GetFileName(second), secondLength - 10), (size.FileName, size.Length));
    }

    [Fact]
    public async Task Missing_referenced_table_is_reported()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        await CreateAsync(fileSystem, path);
        string table = TablePath(fileSystem, path);
        fileSystem.DeleteFile(table);

        VerifyReport report = await VerifyAsync(fileSystem, path);
        Assert.False(report.IsValid);
        Assert.Equal(Path.GetFileName(table), Single(report, "missing-file").FileName);
    }

    [Fact]
    public async Task Flipped_byte_in_an_earlier_wal_segment_is_an_error_at_its_record()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        SeedManifest(fileSystem, path, logNumber: 1, highestNumber: 3);
        long[] offsets = WriteLog(fileSystem, path, 1, Record(1, ("a", "1")), Record(2, ("b", "2")), Record(3, ("c", "3")));
        WriteLog(fileSystem, path, 2, Record(4, ("d", "4")));
        FlipByte(fileSystem, LogPath(path, 1), offsets[1] + 9);

        VerifyReport report = await VerifyAsync(fileSystem, path);
        Assert.False(report.IsValid);
        InspectionFinding finding = Single(report, "log-checksum-mismatch");
        // A header defect resumes at the next physical block, so the rest of this block is skipped with it.
        Assert.Equal((FindingSeverity.Error, "000001.log", offsets[1], offsets[3] - offsets[1]),
            (finding.Severity, finding.FileName, finding.Offset, finding.Length));
        Assert.Equal(FindingSeverity.Warning, Single(report, "lock-missing").Severity);
        Assert.Equal(0, report.DiscardedWalBytes);
    }

    [Fact]
    public async Task Wal_framing_payload_and_sequence_defects_have_their_codes()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        SeedManifest(fileSystem, path, logNumber: 1, highestNumber: 4);
        byte[] invalid = Record(3, ("x", "1"));
        invalid[8] = 0;
        invalid[9] = 0;
        invalid[10] = 0;
        invalid[11] = 0;
        long[] first = WriteLog(fileSystem, path, 1, Record(1, ("a", "1")), invalid, Record(2, ("b", "2")),
            Record(2, ("c", "3")));
        long[] second = WriteLog(fileSystem, path, 2, Record(2, ("d", "4")), Record(5, ("e", "5")));
        WriteLog(fileSystem, path, 3, Record(9, ("f", "6")));
        // A Middle fragment type where a Full fragment is expected: a framing defect with a valid checksum.
        byte[] segment = ReadFile(fileSystem, LogPath(path, 3));
        segment[6] = 3;
        FixedWidth.WriteUInt32(segment, Checksum.Compute((byte)LogFragmentType.Middle, segment.AsSpan(7, segment.Length - 7)));
        Overwrite(fileSystem, LogPath(path, 3), 0, segment);
        WriteLog(fileSystem, path, 4, Record(20, ("g", "7")));

        VerifyReport report = await VerifyAsync(fileSystem, path);
        Assert.False(report.IsValid);
        InspectionFinding batch = Single(report, "wal-batch-invalid");
        Assert.Equal(("000001.log", first[1], first[2] - first[1]), (batch.FileName, batch.Offset, batch.Length));
        InspectionFinding regression = Single(report, "wal-sequence-regression");
        Assert.Equal(("000001.log", first[3]), (regression.FileName, regression.Offset));
        InspectionFinding gap = Single(report, "wal-sequence-gap");
        Assert.Equal(("000002.log", 0L, second[1]), (gap.FileName, gap.Offset, gap.Length));
        InspectionFinding framing = Single(report, "log-framing-invalid");
        Assert.Equal(("000003.log", 0L), (framing.FileName, framing.Offset));
    }

    [Fact]
    public async Task Torn_wal_tail_is_a_warning_whose_discard_matches_a_later_open()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        SortedDictionary<string, string> model = await CreateAsync(fileSystem, path);
        string log = Path.Combine(path, FilesOfKind(fileSystem, path, DatabaseFileKind.Log)[^1]);
        long length = ReadFile(fileSystem, log).Length;
        Truncate(fileSystem, log, length - 3);
        SortedDictionary<string, byte[]> before = Snapshot(fileSystem, path);

        VerifyReport report = await VerifyAsync(fileSystem, path);
        Assert.True(report.IsValid, Describe(report.Findings));
        Assert.True(report.DiscardedWalBytes > 0);
        InspectionFinding torn = Single(report, "log-torn-tail");
        Assert.Equal((FindingSeverity.Warning, Path.GetFileName(log)), (torn.Severity, torn.FileName));
        InspectionFinding discarded = Single(report, "recovery-discarded");
        Assert.Equal((torn.Offset, report.DiscardedWalBytes), (discarded.Offset, discarded.Length));
        AssertUnchanged(before, fileSystem, path);

        await using StratumDb db = await OpenAsync(fileSystem, path, Quiet());
        Assert.Equal(report.DiscardedWalBytes, Assert.Single(db.RecoveryFindings).DiscardedBytes);
        Assert.Equal(torn.Offset, db.RecoveryFindings[0].Offset);
        model.Remove("tail-4");
        AssertMatches(db, model, 80);
    }

    [Fact]
    public async Task Corrupt_current_needs_no_normal_open_and_checks_every_file_standalone()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        await CreateAsync(fileSystem, path);
        string table = TablePath(fileSystem, path);
        (IReadOnlyList<BlockDescription> blocks, _) = await DescribeAsync(fileSystem, table);
        FlipByte(fileSystem, table, (long)Block(blocks, BlockKind.Data).Handle.Offset);
        Truncate(fileSystem, Path.Combine(path, "CURRENT"), 5);
        SortedDictionary<string, byte[]> before = Snapshot(fileSystem, path);

        VerifyReport report = await VerifyAsync(fileSystem, path);
        Assert.False(report.IsValid);
        Assert.False(report.Complete);
        Assert.Equal(FindingSeverity.Error, Single(report, "current-invalid").Severity);
        Assert.Equal(string.Empty, Single(report, "traversal-incomplete").FileName);
        Assert.True(Has(report.Findings, "block-checksum-mismatch", Path.GetFileName(table)));
        int tables = FilesOfKind(fileSystem, path, DatabaseFileKind.Table).Count;
        int logs = FilesOfKind(fileSystem, path, DatabaseFileKind.Log).Count;
        Assert.Equal(1 + tables + logs, report.FilesChecked);
        AssertUnchanged(before, fileSystem, path);
        await Assert.ThrowsAsync<StratumCorruptionException>(() => OpenAsync(fileSystem, path).AsTask());

        fileSystem.DeleteFile(Path.Combine(path, "CURRENT"));
        report = await VerifyAsync(fileSystem, path);
        Assert.Equal("CURRENT does not exist.", Single(report, "current-invalid").Message);
        Assert.False(report.Complete);
    }

    [Fact]
    public async Task Damaged_manifest_record_is_reported_and_references_fall_back_to_standalone_checks()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        await CreateAsync(fileSystem, path);
        string manifest = ManifestPath(fileSystem, path);
        FlipByte(fileSystem, manifest, 10);
        SortedDictionary<string, byte[]> before = Snapshot(fileSystem, path);

        VerifyReport report = await VerifyAsync(fileSystem, path);
        Assert.False(report.IsValid);
        InspectionFinding finding = Single(report, "log-checksum-mismatch");
        Assert.Equal((Path.GetFileName(manifest), 0L, FindingSeverity.Error), (finding.FileName, finding.Offset, finding.Severity));
        Assert.True(Has(report.Findings, "manifest-state-invalid", Path.GetFileName(manifest)));
        AssertUnchanged(before, fileSystem, path);
    }

    [Fact]
    public async Task Torn_final_manifest_edit_is_a_warning()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        await CreateAsync(fileSystem, path);
        string manifest = ManifestPath(fileSystem, path);
        byte[] bytes = ReadFile(fileSystem, manifest);
        byte[] torn = new VersionEdit { LastSequence = 1000 }.Encode();
        using (IRandomAccessFile file = fileSystem.OpenFile(manifest, writable: true))
        {
            using var writer = new LogWriter(file, bytes.Length);
            writer.AddRecord(torn);
            writer.Sync();
            file.SetLength(file.Length - 2);
            file.FlushToDisk();
        }

        VerifyReport report = await VerifyAsync(fileSystem, path);
        Assert.True(report.IsValid, Describe(report.Findings));
        InspectionFinding finding = Single(report, "log-torn-tail");
        Assert.Equal((FindingSeverity.Warning, (long)bytes.Length), (finding.Severity, finding.Offset));
    }

    [Fact]
    public async Task Crafted_manifest_with_overlapping_level_one_files_and_wrong_metadata_is_reported()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        await CreateAsync(fileSystem, path, count: 30, flushes: 2, unflushed: 0);
        List<(int Level, FileMetadata File)> tables = LiveTables(fileSystem, path);
        Assert.Equal(2, tables.Count);
        FileMetadata first = tables[0].File;
        FileMetadata second = tables[1].File;
        var wrong = new FileMetadata(second.Number, second.Size + 1, second.SmallestMemory.ToArray(),
            second.LargestMemory.ToArray(), second.SmallestSequence, second.LargestSequence + 1);
        var shifted = new FileMetadata(first.Number, first.Size, InternalKeyOf("a", first.SmallestSequence),
            InternalKeyOf("zzz", first.LargestSequence), first.SmallestSequence, first.LargestSequence);
        long number = FilesOfKind(fileSystem, path, DatabaseFileKind.Log).Select(name =>
            DatabaseFileNames.TryParse(name, out _, out long parsed) ? parsed : 0).Max();
        string manifest = WriteManifest(fileSystem, path, number + 10,
            SnapshotEdit((ulong)number, (ulong)number + 20, 1000, (1, shifted), (1, wrong)));

        VerifyReport report = await VerifyAsync(fileSystem, path);
        Assert.False(report.IsValid);
        Assert.True(report.Complete);
        InspectionFinding overlap = Single(report, "level-overlap");
        Assert.Equal(manifest, overlap.FileName);
        Assert.Contains("overlap at level 1", overlap.Message, StringComparison.Ordinal);
        InspectionFinding[] mismatches = [.. report.Findings.Where(finding => finding.Code == "table-metadata-mismatch")];
        Assert.Equal(4, mismatches.Length);
        Assert.Equal(2, mismatches.Count(finding => finding.FileName == second.FileName));
        Assert.Contains(mismatches, finding => finding.FileName == first.FileName && finding.Message.Contains("smallest key", StringComparison.Ordinal));
        Assert.Contains(mismatches, finding => finding.FileName == first.FileName && finding.Message.Contains("largest key", StringComparison.Ordinal));
        Assert.Throws<StratumCorruptionException>(() => VersionSet.Recover(fileSystem, path, new StratumOptions()).Dispose());
    }

    [Fact]
    public async Task Comparer_identity_mismatch_is_reported_for_the_manifest_and_the_tables()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        await CreateAsync(fileSystem, path);

        VerifyReport report = await VerifyAsync(fileSystem, path, Quiet() with { Comparer = new RenamedComparer() });
        Assert.False(report.IsValid);
        InspectionFinding[] identity = [.. report.Findings.Where(finding => finding.Code == "identity-mismatch")];
        Assert.Contains(identity, finding => finding.FileName.StartsWith("MANIFEST-", StringComparison.Ordinal));
        Assert.Contains(identity, finding => finding.FileName.EndsWith(".sst", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Missing_log_number_segment_and_unrecognized_files_are_handled()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        SeedManifest(fileSystem, path, logNumber: 5, highestNumber: 8);
        WriteLog(fileSystem, path, 3, Record(1, ("old", "1")));
        WriteLog(fileSystem, path, 6, Record(1, ("a", "1")));
        using (IRandomAccessFile notes = fileSystem.CreateFile(Path.Combine(path, "notes.txt")))
        {
            notes.Write([1, 2, 3], 0);
        }

        VerifyReport report = await VerifyAsync(fileSystem, path);
        Assert.False(report.IsValid);
        Assert.Equal("000005.log", Single(report, "missing-file").FileName);
        Assert.DoesNotContain(report.Findings, finding => finding.FileName == "000003.log");
    }

    [Fact]
    public async Task Locked_missing_canceled_and_invalid_arguments()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        await CreateAsync(fileSystem, path);
        await using (StratumDb db = await OpenAsync(fileSystem, path, Quiet()))
        {
            await Assert.ThrowsAsync<DatabaseLockedException>(() => VerifyAsync(fileSystem, path).AsTask());
        }

        using var canceled = new CancellationTokenSource();
        await canceled.CancelAsync();
        VerifyReport report = await VerifyAsync(fileSystem, path, ct: canceled.Token);
        Assert.False(report.Complete);
        Assert.True(report.IsValid);
        Assert.Equal(FindingSeverity.Warning, Single(report, "traversal-incomplete").Severity);

        InvalidOperationException missing = await Assert.ThrowsAsync<InvalidOperationException>(
            () => VerifyAsync(fileSystem, NewPath()).AsTask());
        Assert.Equal("The database does not exist.", missing.Message);
        await Assert.ThrowsAsync<ArgumentException>(() => VerifyAsync(fileSystem, string.Empty).AsTask());
        await Assert.ThrowsAnyAsync<ArgumentException>(
            () => VerifyAsync(fileSystem, path, Quiet() with { MemTableBytes = 0 }).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => StratumDb.VerifyAsync(Path.Combine(Path.GetTempPath(), "stratum-missing-" + Guid.NewGuid().ToString("N")),
                new StratumOptions(), Token).AsTask());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Verification_counts_every_cancellation_point(bool standalone)
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        await CreateAsync(fileSystem, path);
        if (standalone)
        {
            Truncate(fileSystem, Path.Combine(path, "CURRENT"), 3);
        }

        int reads = 0;
        for (int cancelAfter = 1; cancelAfter < 400; cancelAfter++)
        {
            using var cancellation = new CancellationTokenSource();
            var counting = new CountingFileSystem(fileSystem, cancelAfter, cancellation);
            VerifyReport report = await StratumDb.VerifyAsync(path, Quiet(), counting, cancellation.Token);
            reads = counting.Reads;
            if (!cancellation.IsCancellationRequested)
            {
                Assert.Equal(!standalone, report.Complete);
                break;
            }

            Assert.False(report.Complete);
            Assert.Contains(report.Findings, finding => finding.Code == "traversal-incomplete");
        }

        Assert.True(reads > 0);
    }

    [Theory]
    [InlineData(false, ".sst")]
    [InlineData(true, ".sst")]
    [InlineData(false, "MANIFEST-")]
    [InlineData(true, "MANIFEST-")]
    [InlineData(false, ".log")]
    [InlineData(true, ".log")]
    [InlineData(false, "CURRENT")]
    public async Task Unreadable_files_make_the_report_incomplete(bool read, string pattern)
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        await CreateAsync(fileSystem, path);
        fileSystem.InjectFault(read ? FileSystemOperation.Read : FileSystemOperation.Open,
            pathPredicate: file => Path.GetFileName(file).Contains(pattern, StringComparison.Ordinal));
        VerifyReport report = await VerifyAsync(fileSystem, path);
        fileSystem.ClearFault();
        Assert.False(report.IsValid);
        Assert.False(report.Complete);
        string code = pattern == "CURRENT" ? "current-invalid" : "traversal-incomplete";
        Assert.Contains(report.Findings, finding => finding.Code == code && finding.Severity == FindingSeverity.Error
            && finding.FileName.Contains(pattern, StringComparison.Ordinal) && finding.Message.Contains("Injected", StringComparison.Ordinal));
    }

    [Fact]
    public async Task File_shorter_than_its_captured_length_is_reported()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        await CreateAsync(fileSystem, path);
        using (IRandomAccessFile staging = fileSystem.CreateFile(Path.Combine(path, "000999.dbtmp")))
        {
            staging.Write([1], 0);
        }

        string log = FilesOfKind(fileSystem, path, DatabaseFileKind.Log)[^1];
        VerifyReport report = await StratumDb.VerifyAsync(path, Quiet(), new LongerFileSystem(fileSystem, log), Token);
        Assert.False(report.IsValid);
        InspectionFinding changed = Single(report, "file-length-changed");
        Assert.Equal(log, changed.FileName);
        Assert.Equal(ReadFile(fileSystem, Path.Combine(path, log)).Length + 10, changed.Length);
    }

    [Fact]
    public async Task Table_shorter_than_a_footer_is_reported_whole()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        await CreateAsync(fileSystem, path);
        string table = TablePath(fileSystem, path);
        Truncate(fileSystem, table, 30);
        VerifyReport report = await VerifyAsync(fileSystem, path);
        InspectionFinding finding = Single(report, "block-structure-invalid");
        Assert.Equal((Path.GetFileName(table), 0L, 30L), (finding.FileName, finding.Offset, finding.Length));
    }

    [Theory]
    [InlineData(BlockKind.Metaindex, false, "block-structure-invalid")]
    [InlineData(BlockKind.Index, false, "block-structure-invalid")]
    [InlineData(BlockKind.Properties, false, "block-structure-invalid")]
    [InlineData(BlockKind.Index, true, "block-unknown-compression")]
    public async Task Metadata_block_with_a_valid_checksum_but_invalid_contents_is_located(BlockKind kind, bool codec, string code)
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        await CreateAsync(fileSystem, path);
        string table = TablePath(fileSystem, path);
        (IReadOnlyList<BlockDescription> blocks, _) = await DescribeAsync(fileSystem, table);
        BlockDescription block = Block(blocks, kind);
        byte[] bytes = ReadFile(fileSystem, table);
        int offset = (int)block.Handle.Offset;
        int size = (int)block.Handle.Size;
        Span<byte> trailer = bytes.AsSpan(offset + size, 5);
        if (codec)
        {
            trailer[0] = 7;
        }
        else
        {
            // A restart count larger than the block, sealed with a matching trailer.
            FixedWidth.WriteUInt32(bytes.AsSpan(offset + size - 4), uint.MaxValue);
            BlockTrailer.Write(trailer, bytes.AsSpan(offset, size), BlockCompression.None);
        }

        Overwrite(fileSystem, table, 0, bytes);
        VerifyReport report = await VerifyAsync(fileSystem, path);
        InspectionFinding finding = Single(report, code);
        Assert.Equal((Path.GetFileName(table), (long)offset, (long)size + 5), (finding.FileName, finding.Offset, finding.Length));
    }

    private static byte[] InternalKeyOf(string user, ulong sequence)
    {
        byte[] key = new byte[InternalKey.GetEncodedLength(user.Length)];
        InternalKey.Encode(key, Bytes(user), sequence, EntryType.Put);
        return key;
    }

    /// <summary>Reports one file as 10 bytes longer than it is, as if it shrank after its length was captured.</summary>
    private sealed class LongerFileSystem(IFileSystem inner, string name) : IFileSystem
    {
        public void CreateDirectory(string path) => inner.CreateDirectory(path);
        public bool FileExists(string path) => inner.FileExists(path);
        public IRandomAccessFile CreateFile(string path) => inner.CreateFile(path);
        public IRandomAccessFile OpenFile(string path, bool writable = false, bool inspection = false)
        {
            IRandomAccessFile file = inner.OpenFile(path, writable, inspection);
            return Path.GetFileName(path) == name ? new LongerFile(file) : file;
        }

        public void RenameFile(string source, string destination, bool replace = false) => inner.RenameFile(source, destination, replace);
        public void DeleteFile(string path) => inner.DeleteFile(path);
        public string[] ListFiles(string directory) => inner.ListFiles(directory);
        public void SyncDirectory(string directory) => inner.SyncDirectory(directory);
        public IDisposable AcquireLock(string directory, bool readOnly = false) => inner.AcquireLock(directory, readOnly);

        private sealed class LongerFile(IRandomAccessFile file) : IRandomAccessFile
        {
            public long Length => file.Length + 10;
            public int Read(Span<byte> destination, long offset) => file.Read(destination, offset);
            public void Write(ReadOnlySpan<byte> source, long offset) => file.Write(source, offset);
            public void SetLength(long length) => file.SetLength(length);
            public void FlushToDisk() => file.FlushToDisk();
            public void Dispose() => file.Dispose();
        }
    }

    /// <summary>Cancels a token once a number of reads has happened.</summary>
    private sealed class CountingFileSystem(IFileSystem inner, int limit, CancellationTokenSource cancellation) : IFileSystem
    {
        public int Reads { get; private set; }

        public void CreateDirectory(string path) => inner.CreateDirectory(path);
        public bool FileExists(string path) => inner.FileExists(path);
        public IRandomAccessFile CreateFile(string path) => inner.CreateFile(path);
        public IRandomAccessFile OpenFile(string path, bool writable = false, bool inspection = false) =>
            new CountingFile(this, inner.OpenFile(path, writable, inspection));
        public void RenameFile(string source, string destination, bool replace = false) => inner.RenameFile(source, destination, replace);
        public void DeleteFile(string path) => inner.DeleteFile(path);
        public string[] ListFiles(string directory) => inner.ListFiles(directory);
        public void SyncDirectory(string directory) => inner.SyncDirectory(directory);
        public IDisposable AcquireLock(string directory, bool readOnly = false) => inner.AcquireLock(directory, readOnly);

        private void Count()
        {
            if (++Reads == limit)
            {
                cancellation.Cancel();
            }
        }

        private sealed class CountingFile(CountingFileSystem owner, IRandomAccessFile file) : IRandomAccessFile
        {
            public long Length => file.Length;

            public int Read(Span<byte> destination, long offset)
            {
                owner.Count();
                return file.Read(destination, offset);
            }

            public void Write(ReadOnlySpan<byte> source, long offset) => file.Write(source, offset);
            public void SetLength(long length) => file.SetLength(length);
            public void FlushToDisk() => file.FlushToDisk();
            public void Dispose() => file.Dispose();
        }
    }
}
