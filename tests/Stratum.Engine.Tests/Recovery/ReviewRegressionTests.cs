using System.Text;
using Stratum.Engine.IO;
using Stratum.Engine.Version;
using static Stratum.Engine.Tests.Database.DatabaseTestKit;
using static Stratum.Engine.Tests.Database.LsmTestSupport;
using static Stratum.Engine.Tests.Recovery.VerificationTestKit;

namespace Stratum.Engine.Tests.Recovery;

/// <summary>Regressions for review findings on verification and repair.</summary>
public sealed class ReviewRegressionTests
{
    private static ValueTask<RepairReport> RepairAsync(IFileSystem fileSystem, string path) =>
        StratumDb.RepairAsync(path, Quiet(), fileSystem, null, Token);

    private static ValueTask<VerifyReport> VerifyAsync(IFileSystem fileSystem, string path) =>
        StratumDb.VerifyAsync(path, Quiet(), fileSystem, Token);

    /// <summary>P5-R01: an interrupted repair of a database whose newest segment has a torn tail leaves either the
    /// original or the repaired state, and both open with ParanoidChecks on.</summary>
    [Fact]
    public async Task Interrupted_repair_over_a_torn_newest_segment_always_leaves_an_openable_state()
    {
        FileSystemOperation[] operations =
        [
            FileSystemOperation.Create, FileSystemOperation.Write, FileSystemOperation.Flush,
            FileSystemOperation.SyncDirectory, FileSystemOperation.Rename,
        ];
        int original = 0;
        int repaired = 0;
        foreach (FileSystemOperation operation in operations)
        {
            for (int occurrence = 1; ; occurrence++)
            {
                bool crashed = false;
                foreach (FaultTiming timing in new[] { FaultTiming.Before, FaultTiming.After })
                {
                    var fileSystem = new InMemoryFileSystem();
                    string path = NewPath();
                    SortedDictionary<string, string> model = await CreateAsync(fileSystem, path, count: 20, unflushed: 3);
                    string log = Path.Combine(path, FilesOfKind(fileSystem, path, DatabaseFileKind.Log)[^1]);
                    Truncate(fileSystem, log, ReadFile(fileSystem, log).Length - 3);
                    model.Remove("tail-2");
                    string current = Encoding.ASCII.GetString(ReadFile(fileSystem, Path.Combine(path, "CURRENT")));
                    fileSystem.InjectFault(operation, occurrence, timing, crash: true);
                    Exception? failure = await Xunit.Record.ExceptionAsync(() => RepairAsync(fileSystem, path).AsTask());
                    fileSystem.ClearFault();
                    if (failure is null)
                    {
                        continue;
                    }

                    crashed = true;
                    string point = $"{operation} #{occurrence} {timing}";
                    Assert.True(failure is SimulatedCrashException, point + ": " + failure);
                    if (Encoding.ASCII.GetString(ReadFile(fileSystem, Path.Combine(path, "CURRENT"))) == current)
                    {
                        original++;
                    }
                    else
                    {
                        repaired++;
                    }

                    await using (StratumDb db = await OpenAsync(fileSystem, path, Quiet()))
                    {
                        AssertMatches(db, model, 40);
                    }

                    VerifyReport report = await VerifyAsync(fileSystem, path);
                    Assert.True(report.IsValid, point + ": " + Describe(report.Findings));
                }

                if (!crashed)
                {
                    break;
                }
            }
        }

        Assert.True(original > 0 && repaired > 0, $"original {original}, repaired {repaired}");
    }

    /// <summary>P5-R01: the window after CURRENT and before the fresh segment exists opens and verifies.</summary>
    [Fact]
    public async Task Repaired_state_without_its_fresh_segment_opens_and_verifies()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        SortedDictionary<string, string> model = await CreateAsync(fileSystem, path);
        RepairReport report = await RepairAsync(fileSystem, path);
        ulong logNumber;
        using (var versions = VersionSet.Recover(fileSystem, path, new StratumOptions()))
        {
            logNumber = versions.LogNumber;
        }

        fileSystem.DeleteFile(LogPath(path, (long)logNumber));
        VerifyReport verify = await VerifyAsync(fileSystem, path);
        Assert.True(verify.IsValid, Describe(verify.Findings));
        Assert.Equal(FindingSeverity.Warning, Single(verify, "missing-file").Severity);
        await using StratumDb db = await OpenAsync(fileSystem, path, Quiet());
        AssertMatches(db, model, 80);
        Assert.True(report.Installed);
    }

    /// <summary>P5-R02: a damaged filter does not discard the data blocks of its table.</summary>
    [Fact]
    public async Task Damaged_filter_block_keeps_every_data_block_of_its_table()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        SortedDictionary<string, string> model = await CreateAsync(fileSystem, path, unflushed: 0);
        string table = TablePath(fileSystem, path);
        (IReadOnlyList<BlockDescription> blocks, _) = await DescribeAsync(fileSystem, table);
        BlockDescription filter = Block(blocks, BlockKind.KeyFilter);
        FlipByte(fileSystem, table, (long)filter.Handle.Offset + 2);

        RepairReport report = await RepairAsync(fileSystem, path);
        Assert.True(report.PrefixContractPreserved, Describe(report.Findings));
        Assert.Equal(80, report.RecoveredEntries);
        InspectionFinding damage = Assert.Single(report.Findings, f => f.Code == "repair-block-unreadable");
        Assert.Equal((FindingSeverity.Warning, Path.GetFileName(table), (long)filter.Handle.Offset),
            (damage.Severity, damage.FileName, damage.Offset));
        Assert.DoesNotContain(report.Findings, f => f.Code == "repair-excluded-file" && f.Severity == FindingSeverity.Error);
        await using StratumDb db = await OpenAsync(fileSystem, path, Quiet());
        AssertMatches(db, model, 80);
    }

    /// <summary>P5-R02: a compressed table with a damaged properties block is salvaged through its index.</summary>
    [Fact]
    public async Task Damaged_properties_of_a_compressed_table_keep_its_data()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        SortedDictionary<string, string> model = await CreateAsync(fileSystem, path, unflushed: 0,
            options: Quiet() with { Compression = BlockCompression.Zstd });
        string table = TablePath(fileSystem, path);
        (IReadOnlyList<BlockDescription> blocks, _) = await DescribeAsync(fileSystem, table);
        FlipByte(fileSystem, table, (long)Block(blocks, BlockKind.Properties).Handle.Offset + 1);

        RepairReport report = await RepairAsync(fileSystem, path);
        Assert.Equal(80, report.RecoveredEntries);
        await using StratumDb db = await OpenAsync(fileSystem, path, Quiet());
        AssertMatches(db, model, 80);
    }

    /// <summary>P5-R03: a damaged manifest still bounds the sequence high-water mark from its decoded edits.</summary>
    [Fact]
    public async Task Damaged_manifest_keeps_its_decoded_sequence_bound()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        fileSystem.CreateDirectory(path);
        WriteLog(fileSystem, path, 3, Record(1, ("a", "1")), Record(2, ("b", "2")));
        string manifest = DatabaseFileNames.Manifest(10);
        long[] offsets = WriteRawLog(fileSystem, path, manifest, SnapshotEdit(3, 20, 1000).Encode(),
            new VersionEdit { LastSequence = 1000 }.Encode(), new VersionEdit { LastSequence = 1000 }.Encode());
        CurrentFile.Replace(fileSystem, path, 10, 11);
        FlipByte(fileSystem, Path.Combine(path, manifest), offsets[1] + 8);

        RepairReport report = await RepairAsync(fileSystem, path);
        Assert.False(report.PrefixContractPreserved);
        Assert.Contains("at least 1000", report.Findings.Single(f => f.Code == "repair-sequence-uncertain").Message,
            StringComparison.Ordinal);
        await using StratumDb db = await OpenAsync(fileSystem, path, Quiet());
        Assert.Equal(1000UL, db.VisibleSequence);
        Assert.Equal("2", Get(db, "b"));
    }

    /// <summary>P5-R04: a table the manifest references but the directory lacks clears the prefix guarantee.</summary>
    [Fact]
    public async Task Missing_referenced_table_is_reported_and_clears_the_prefix_guarantee()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        await CreateAsync(fileSystem, path, unflushed: 0);
        string table = TablePath(fileSystem, path, 0);
        fileSystem.DeleteFile(table);

        RepairReport report = await RepairAsync(fileSystem, path);
        Assert.True(report.Installed);
        Assert.False(report.PrefixContractPreserved);
        InspectionFinding missing = Assert.Single(report.Findings, f => f.Code == "missing-file");
        Assert.Equal((FindingSeverity.Error, Path.GetFileName(table)), (missing.Severity, missing.FileName));
    }

    /// <summary>P5-R05: a manifest that lost a record falls back to standalone checks of every file.</summary>
    [Fact]
    public async Task Manifest_with_a_lost_record_triggers_standalone_checks()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        await CreateAsync(fileSystem, path, count: 30, flushes: 2, unflushed: 0);
        List<(int Level, FileMetadata File)> tables = LiveTables(fileSystem, path);
        long number = FilesOfKind(fileSystem, path, DatabaseFileKind.Log).Select(name =>
            DatabaseFileNames.TryParse(name, out _, out long parsed) ? parsed : 0).Max();
        var second = new VersionEdit();
        second.AddNewFile(0, tables[1].File);
        string manifest = WriteManifest(fileSystem, path, number + 10,
            SnapshotEdit((ulong)number, (ulong)number + 20, 1000, tables[0]), second, new VersionEdit { LastSequence = 1000 });
        byte[] bytes = ReadFile(fileSystem, Path.Combine(path, manifest));
        long secondOffset = bytes.Length - (7 + new VersionEdit { LastSequence = 1000 }.Encode().Length) - (7 + second.Encode().Length);
        FlipByte(fileSystem, Path.Combine(path, manifest), secondOffset + 9);

        VerifyReport report = await VerifyAsync(fileSystem, path);
        Assert.False(report.Complete);
        Assert.Contains(report.Findings, f => f.Code == "traversal-incomplete" && f.FileName.Length == 0);
        int logs = FilesOfKind(fileSystem, path, DatabaseFileKind.Log).Count;
        Assert.Equal(1 + 1 + 2 + logs, report.FilesChecked);
    }

    /// <summary>P5-R06: a read failure while a table is traversed yields an incomplete report, not an exception.</summary>
    [Fact]
    public async Task Table_read_failure_during_traversal_is_reported()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        await CreateAsync(fileSystem, path);
        string table = Path.GetFileName(TablePath(fileSystem, path));
        int hits = 0;
        for (int occurrence = 1; occurrence <= 40; occurrence++)
        {
            fileSystem.InjectFault(FileSystemOperation.Read, occurrence, pathPredicate: file => file.EndsWith(table, StringComparison.Ordinal));
            VerifyReport report = await VerifyAsync(fileSystem, path);
            bool fired = report.Findings.Any(f => f.Code == "traversal-incomplete" && f.FileName == table);
            fileSystem.ClearFault();
            if (fired)
            {
                hits++;
                Assert.False(report.Complete);
                Assert.False(report.IsValid);
            }
        }

        Assert.True(hits > 5);
    }

    /// <summary>P5-R07: read failures in one input do not abort the repair of the others.</summary>
    [Theory]
    [InlineData(".sst")]
    [InlineData(".log")]
    [InlineData("MANIFEST-")]
    public async Task Read_failures_in_one_input_keep_the_other_survivors(string pattern)
    {
        for (int occurrence = 1; occurrence <= 12; occurrence++)
        {
            var fileSystem = new InMemoryFileSystem();
            string path = NewPath();
            await CreateAsync(fileSystem, path);
            fileSystem.InjectFault(FileSystemOperation.Read, occurrence,
                pathPredicate: file => Path.GetFileName(file).Contains(pattern, StringComparison.Ordinal));
            RepairReport report = await RepairAsync(fileSystem, path);
            fileSystem.ClearFault();
            Assert.True(report.Installed, $"{pattern} #{occurrence}");
            await using StratumDb db = await OpenAsync(fileSystem, path, Quiet());
            // Tables hold the flushed keys and the newest segment the tail; a failure in one kind keeps the other.
            Assert.Equal(pattern == ".log" ? "value-0-0" : "tail-value-0", Get(db, pattern == ".log" ? Key(0) : "tail-0"));
        }
    }

    /// <summary>P5-R08: files that share a number are reported and both are checked and salvaged.</summary>
    [Fact]
    public async Task Files_sharing_a_number_are_reported_and_both_salvaged()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        SeedManifest(fileSystem, path, logNumber: 2, highestNumber: 3);
        WriteLog(fileSystem, path, "000002.log", Record(1, ("a", "1")));
        WriteLog(fileSystem, path, "0000002.log", Record(5, ("b", "2")));

        VerifyReport verify = await VerifyAsync(fileSystem, path);
        Assert.False(verify.Complete);
        Assert.False(verify.IsValid);
        Assert.Equal("0000002.log", Single(verify, "traversal-incomplete").FileName);

        RepairReport report = await RepairAsync(fileSystem, path);
        Assert.Contains(report.Findings, f => f.Code == "traversal-incomplete" && f.FileName == "0000002.log");
        Assert.Equal(2, report.RecoveredEntries);
        Assert.False(report.PrefixContractPreserved);
    }

    /// <summary>P5-R10: only traversed bytes are counted when a defect ends the newest segment early.</summary>
    [Fact]
    public async Task Bytes_checked_exclude_the_unread_suffix_of_the_newest_segment()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        SeedManifest(fileSystem, path, logNumber: 1, highestNumber: 3);
        byte[][] records = new byte[12][];
        for (int index = 0; index < records.Length; index++)
        {
            records[index] = Record((ulong)index + 1, (Key(index), new string('x', 10000)));
        }

        long[] offsets = WriteLog(fileSystem, path, 1, records);
        FlipByte(fileSystem, LogPath(path, 1), offsets[0] + 9);
        long total = 0;
        foreach (byte[] bytes in Snapshot(fileSystem, path).Values)
        {
            total += bytes.Length;
        }

        VerifyReport report = await VerifyAsync(fileSystem, path);
        Assert.Equal(offsets[^1], report.DiscardedWalBytes);
        long logRead = 32768;
        Assert.Equal(total - offsets[^1] + logRead, report.BytesChecked);
    }
}
