using System.Text;
using System.Text.Json;
using Stratum.Engine.IO;
using Stratum.Engine.Primitives;
using Stratum.Engine.Recovery;
using Stratum.Engine.SSTable;
using Stratum.Engine.Tests.Database;
using Stratum.Engine.Version;
using static Stratum.Engine.Tests.Database.DatabaseTestKit;
using static Stratum.Engine.Tests.Database.LsmTestSupport;
using static Stratum.Engine.Tests.Recovery.VerificationTestKit;

namespace Stratum.Engine.Tests.Recovery;

public sealed class RepairTests
{
    private static ValueTask<RepairReport> RepairAsync(IFileSystem fileSystem, string path, StratumOptions? options = null,
        string? reportPath = null) =>
        StratumDb.RepairAsync(path, options ?? Quiet(), fileSystem, reportPath, Token);

    /// <summary>Opens the repaired database, checks it against the model and verifies it online and offline.</summary>
    private static async Task AssertRepairedAsync(InMemoryFileSystem fileSystem, string path,
        SortedDictionary<string, string> model, int keySpace)
    {
        await using (StratumDb db = await OpenAsync(fileSystem, path, Quiet()))
        {
            AssertMatches(db, model, keySpace);
            VerifyReport live = await db.VerifyAsync(Token);
            Assert.True(live.IsValid && live.Complete, Describe(live.Findings));
        }

        VerifyReport offline = await StratumDb.VerifyAsync(path, Quiet(), fileSystem, Token);
        Assert.True(offline.IsValid && offline.Complete, Describe(offline.Findings));
    }

    [Fact]
    public async Task Repair_of_a_healthy_database_keeps_every_write_and_the_prefix_contract()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        SortedDictionary<string, string> model = await CreateAsync(fileSystem, path);
        SortedDictionary<string, byte[]> before = Snapshot(fileSystem, path);
        ulong lastSequence;
        using (var versions = VersionSet.Recover(fileSystem, path, new StratumOptions()))
        {
            lastSequence = versions.LastSequence;
        }

        RepairReport report = await RepairAsync(fileSystem, path);
        Assert.True(report.Installed);
        Assert.True(report.PrefixContractPreserved, Describe(report.Findings));
        Assert.NotNull(report.NewManifestNumber);
        Assert.Equal(before.Keys, report.PreservedFiles);
        Assert.All(report.Findings, finding => Assert.NotEqual(FindingSeverity.Error, finding.Severity));
        Assert.Equal(DatabaseFileNames.Manifest((long)report.NewManifestNumber!.Value) + "\n",
            Encoding.ASCII.GetString(ReadFile(fileSystem, Path.Combine(path, "CURRENT"))));
        foreach ((string name, byte[] bytes) in before)
        {
            if (name != "CURRENT")
            {
                Assert.True(bytes.AsSpan().SequenceEqual(ReadFile(fileSystem, Path.Combine(path, name))), name);
            }
        }

        await AssertRepairedAsync(fileSystem, path, model, 80);
        await using StratumDb db = await OpenAsync(fileSystem, path, Quiet());
        Assert.True(db.VisibleSequence >= lastSequence);
    }

    [Fact]
    public async Task Repair_from_tables_only_with_an_unknown_high_water_mark()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        SortedDictionary<string, string> model = await CreateAsync(fileSystem, path, unflushed: 0);
        foreach (string name in FilesOfKind(fileSystem, path, DatabaseFileKind.Log)
            .Concat(FilesOfKind(fileSystem, path, DatabaseFileKind.Manifest)).Append("CURRENT"))
        {
            fileSystem.DeleteFile(Path.Combine(path, name));
        }

        RepairReport report = await RepairAsync(fileSystem, path);
        Assert.True(report.Installed);
        Assert.False(report.PrefixContractPreserved);
        Assert.Equal(FindingSeverity.Warning, report.Findings.Single(f => f.Code == "repair-sequence-uncertain").Severity);
        Assert.Equal(80, report.RecoveredEntries);
        await AssertRepairedAsync(fileSystem, path, model, 80);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Damaged_current_or_manifest_makes_the_high_water_mark_unknown(bool damageCurrent)
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        SortedDictionary<string, string> model = await CreateAsync(fileSystem, path);
        string manifest = ManifestPath(fileSystem, path);
        if (damageCurrent)
        {
            Truncate(fileSystem, Path.Combine(path, "CURRENT"), 4);
        }
        else
        {
            FlipByte(fileSystem, manifest, 12);
        }

        RepairReport report = await RepairAsync(fileSystem, path);
        Assert.True(report.Installed);
        Assert.False(report.PrefixContractPreserved);
        InspectionFinding uncertain = report.Findings.Single(f => f.Code == "repair-sequence-uncertain");
        Assert.Equal(damageCurrent ? "CURRENT" : Path.GetFileName(manifest), uncertain.FileName);
        Assert.Contains(damageCurrent ? "CURRENT is unusable" : "is damaged", uncertain.Message, StringComparison.Ordinal);
        await AssertRepairedAsync(fileSystem, path, model, 80);
    }

    [Fact]
    public async Task Repair_from_wal_segments_only()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        SeedManifest(fileSystem, path, logNumber: 1, highestNumber: 3);
        WriteLog(fileSystem, path, 1, Record(1, ("a", "1"), ("b", "2")), Record(3, ("a", null)));
        WriteLog(fileSystem, path, 2, Record(4, ("c", "3")), Record(5, ("d", "")));

        RepairReport report = await RepairAsync(fileSystem, path);
        Assert.True(report.Installed);
        Assert.True(report.PrefixContractPreserved, Describe(report.Findings));
        Assert.Equal(5, report.RecoveredEntries);
        var model = new SortedDictionary<string, string> { ["b"] = "2", ["c"] = "3", ["d"] = string.Empty };
        await using (StratumDb db = await OpenAsync(fileSystem, path, Quiet()))
        {
            Assert.Equal(5UL, db.VisibleSequence);
            Assert.Equal(model.Keys, Keys(db));
            Assert.Equal(string.Empty, Get(db, "d"));
            Assert.Null(Get(db, "a"));
        }

        VerifyReport offline = await StratumDb.VerifyAsync(path, Quiet(), fileSystem, Token);
        Assert.True(offline.IsValid, Describe(offline.Findings));
    }

    [Fact]
    public async Task Repair_with_damaged_tables_and_logs_reports_exactly_what_was_lost()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        SeedManifest(fileSystem, path, logNumber: 1, highestNumber: 9);
        // Record 2 spans two blocks, so the reader resynchronizes in the second block and record 3 survives.
        long[] first = WriteLog(fileSystem, path, 1, Record(1, ("w1", "1")), Record(2, ("w2", new string('p', 33000))),
            Record(3, ("w3", "3")));
        long[] second = WriteLog(fileSystem, path, 2, Record(4, ("w4", "4")), Record(5, ("w5", "5")));
        FlipByte(fileSystem, LogPath(path, 1), first[1] + 8);
        Truncate(fileSystem, LogPath(path, 2), second[2] - 3);
        // Table 7 holds two data blocks; the second one is damaged.
        string table = WriteTable(fileSystem, path, 7, 512, Enumerable.Range(0, 60)
            .Select(index => (Key(index), (ulong)(100 + index), EntryType.Put, new string('t', 40))).ToArray());
        (IReadOnlyList<BlockDescription> blocks, _) = await DescribeAsync(fileSystem, table);
        BlockDescription[] data = [.. blocks.Where(block => block.Kind == BlockKind.Data)];
        Assert.True(data.Length >= 2);
        FlipByte(fileSystem, table, (long)data[1].Handle.Offset + 1);
        string broken = WriteTable(fileSystem, path, 8, 4096, ("x", 200, EntryType.Put, "lost"));
        Truncate(fileSystem, broken, 20);
        SortedDictionary<string, byte[]> before = Snapshot(fileSystem, path);

        RepairReport report = await RepairAsync(fileSystem, path);
        Assert.True(report.Installed);
        Assert.False(report.PrefixContractPreserved);
        InspectionFinding gap = report.Findings.Single(f => f.Code == "repair-wal-gap" && f.FileName == "000001.log");
        Assert.Equal((FindingSeverity.Error, first[1], first[2] - first[1]), (gap.Severity, gap.Offset, gap.Length));
        Assert.Contains("Sequences 2..2 are missing", gap.Message, StringComparison.Ordinal);
        InspectionFinding torn = report.Findings.Single(f => f.Code == "repair-wal-gap" && f.FileName == "000002.log");
        Assert.Equal((FindingSeverity.Warning, second[1], second[2] - 3 - second[1]), (torn.Severity, torn.Offset, torn.Length));
        InspectionFinding block = report.Findings.Single(f => f.Code == "repair-block-unreadable");
        Assert.Equal((Path.GetFileName(table), (long)data[1].Handle.Offset, (long)data[1].Handle.Size + 5),
            (block.FileName, block.Offset, block.Length));
        InspectionFinding excluded = report.Findings.Single(f => f.Code == "repair-excluded-file" && f.FileName == Path.GetFileName(broken));
        Assert.Equal((FindingSeverity.Error, 20L), (excluded.Severity, excluded.Length));
        Assert.Equal(before.Keys, report.PreservedFiles);

        await using StratumDb db = await OpenAsync(fileSystem, path, Quiet());
        Assert.Equal("1", Get(db, "w1"));
        Assert.Null(Get(db, "w2"));
        Assert.Equal("3", Get(db, "w3"));
        Assert.Equal("4", Get(db, "w4"));
        Assert.Null(Get(db, "w5"));
        Assert.Null(Get(db, "x"));
        Assert.Equal(new string('t', 40), Get(db, Key(0)));
        int survivors = Keys(db).Count(key => key.StartsWith("key-", StringComparison.Ordinal));
        Assert.True(survivors is > 0 and < 60);
        Assert.Equal(3 + survivors, report.RecoveredEntries);
    }

    [Fact]
    public async Task Invalid_and_out_of_order_records_and_unreadable_inputs_are_skipped()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        SeedManifest(fileSystem, path, logNumber: 1, highestNumber: 9);
        byte[] invalid = Record(2, ("bad", "1"));
        invalid[8] = 0;
        invalid[9] = 0;
        invalid[10] = 0;
        invalid[11] = 0;
        long[] offsets = WriteLog(fileSystem, path, 1, Record(5, ("a", "1")), invalid, Record(3, ("b", "2")), Record(6, ("c", "3")));
        WriteLog(fileSystem, path, 2, Record(7, ("d", "4")));
        WriteLog(fileSystem, path, 3, Record(8, ("e", "5")));
        WriteTable(fileSystem, path, 7, 4096, ("t", 1, EntryType.Put, "1"));
        using (IRandomAccessFile staging = fileSystem.CreateFile(Path.Combine(path, "000008.dbtmp")))
        {
            staging.Write([1], 0);
        }

        fileSystem.InjectFault(FileSystemOperation.Open, pathPredicate: file => file.EndsWith("000007.sst", StringComparison.Ordinal));
        RepairReport report = await RepairAsync(fileSystem, path);
        fileSystem.ClearFault();
        InspectionFinding gap = Assert.Single(report.Findings, f => f.Code == "repair-wal-gap");
        Assert.Equal(("000001.log", offsets[1], offsets[3] - offsets[1]), (gap.FileName, gap.Offset, gap.Length));
        Assert.Contains("not a valid batch", gap.Message, StringComparison.Ordinal);
        Assert.Contains(report.Findings, f => f is { Code: "repair-excluded-file", Severity: FindingSeverity.Error }
            && f.FileName == "000007.sst");
        Assert.Contains(report.Findings, f => f is { Code: "repair-excluded-file", Severity: FindingSeverity.Information }
            && f.FileName == "000008.dbtmp");
        Assert.Equal(4, report.RecoveredEntries);

        fileSystem.InjectFault(FileSystemOperation.Open, pathPredicate: file => file.EndsWith("000002.log", StringComparison.Ordinal));
        report = await RepairAsync(fileSystem, path);
        fileSystem.ClearFault();
        Assert.Contains(report.Findings, f => f is { Code: "repair-excluded-file", Severity: FindingSeverity.Error }
            && f.FileName == "000002.log");

        string other = NewPath();
        SeedManifest(fileSystem, other, logNumber: 1, highestNumber: 9);
        WriteTable(fileSystem, other, 7, 4096, ("t", 1, EntryType.Put, "1"));
        fileSystem.DeleteFile(Path.Combine(other, "CURRENT"));
        StratumException identity = await Assert.ThrowsAsync<StratumException>(
            () => RepairAsync(fileSystem, other, Quiet() with { Comparer = new RenamedComparer() }).AsTask());
        Assert.Equal(StratumErrorCode.IdentityMismatch, identity.Code);
    }

    [Fact]
    public async Task Conflicting_duplicates_keep_the_higher_file_number_and_are_reported()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        SeedManifest(fileSystem, path, logNumber: 1, highestNumber: 9);
        WriteLog(fileSystem, path, 1, Record(1, ("same", "s")));
        WriteTable(fileSystem, path, 5, 4096, ("k", 3, EntryType.Put, "older"), ("same", 1, EntryType.Put, "s"));
        string newer = WriteTable(fileSystem, path, 6, 4096, ("k", 3, EntryType.Put, "newer"));

        RepairReport report = await RepairAsync(fileSystem, path);
        InspectionFinding conflict = Assert.Single(report.Findings, f => f.Code == "repair-key-conflict");
        Assert.Equal("000005.sst", conflict.FileName);
        Assert.Contains(Path.GetFileName(newer), conflict.Message, StringComparison.Ordinal);
        Assert.Equal(2, report.RecoveredEntries);
        Assert.False(report.PrefixContractPreserved);
        await using StratumDb db = await OpenAsync(fileSystem, path, Quiet());
        Assert.Equal("newer", Get(db, "k"));
        Assert.Equal("s", Get(db, "same"));
        Assert.Equal(3UL, db.VisibleSequence);
    }

    [Fact]
    public async Task Large_runs_are_cut_only_between_distinct_user_keys()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        SeedManifest(fileSystem, path, logNumber: 1, highestNumber: 2);
        var records = new List<byte[]>();
        ulong sequence = 1;
        for (int index = 0; index < 400; index++)
        {
            records.Add(Record(sequence++, (Key(index % 50), new string('r', 100))));
        }

        WriteLog(fileSystem, path, 1, [.. records]);
        RepairReport report = await RepairAsync(fileSystem, path, Quiet() with { TargetFileBytes = 2048 });
        Assert.Equal(400, report.RecoveredEntries);
        List<(int Level, FileMetadata File)> tables = LiveTables(fileSystem, path);
        Assert.True(tables.Count > 2);
        Assert.All(tables, table => Assert.Equal(0, table.Level));
        for (int i = 1; i < tables.Count; i++)
        {
            Assert.True(BytewiseKeyComparer.Instance.Compare(tables[i - 1].File.LargestUserKey, tables[i].File.SmallestUserKey) < 0);
        }

        await using StratumDb db = await OpenAsync(fileSystem, path, Quiet());
        Assert.Equal(new string('r', 100), Get(db, Key(49)));
        Assert.Equal(50, Keys(db).Count);
    }

    [Fact]
    public async Task Repair_is_idempotent()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        SortedDictionary<string, string> model = await CreateAsync(fileSystem, path);
        RepairReport first = await RepairAsync(fileSystem, path);
        RepairReport second = await RepairAsync(fileSystem, path);
        Assert.True(second.Installed && second.PrefixContractPreserved, Describe(second.Findings));
        Assert.True(second.NewManifestNumber > first.NewManifestNumber);
        Assert.True(second.RecoveredEntries <= first.RecoveredEntries);
        await AssertRepairedAsync(fileSystem, path, model, 80);
    }

    [Fact]
    public async Task Empty_directory_has_nothing_to_salvage()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        fileSystem.CreateDirectory(path);
        RepairReport report = await RepairAsync(fileSystem, path);
        Assert.False(report.Installed);
        Assert.False(report.PrefixContractPreserved);
        Assert.Null(report.NewManifestNumber);
        Assert.Empty(report.PreservedFiles);
        Assert.Equal("repair-nothing-to-salvage", Assert.Single(report.Findings).Code);
        Assert.False(fileSystem.FileExists(Path.Combine(path, "CURRENT")));
    }

    [Fact]
    public async Task Report_path_inside_the_directory_is_rejected_and_outside_round_trips()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        await CreateAsync(fileSystem, path);
        await Assert.ThrowsAsync<ArgumentException>(() => RepairAsync(fileSystem, path, reportPath: Path.Combine(path, "report.json")).AsTask());
        await Assert.ThrowsAsync<ArgumentException>(() => RepairAsync(fileSystem, path, reportPath: path + Path.DirectorySeparatorChar).AsTask());
        await Assert.ThrowsAsync<ArgumentException>(() => RepairAsync(fileSystem, path, reportPath: Path.Combine(path, "sub", "..", "r.json")).AsTask());
        Assert.False(fileSystem.FileExists(Path.Combine(path, "report.json")));

        string reports = NewPath();
        fileSystem.CreateDirectory(reports);
        string reportPath = Path.Combine(reports, "repair.json");
        using (IRandomAccessFile stale = fileSystem.CreateFile(reportPath))
        {
            stale.Write(new byte[4096], 0);
        }

        string table = TablePath(fileSystem, path);
        (IReadOnlyList<BlockDescription> blocks, _) = await DescribeAsync(fileSystem, table);
        FlipByte(fileSystem, table, (long)Block(blocks, BlockKind.Data).Handle.Offset);
        RepairReport report = await RepairAsync(fileSystem, path, reportPath: reportPath);
        using var json = JsonDocument.Parse(ReadFile(fileSystem, reportPath));
        JsonElement root = json.RootElement;
        Assert.Equal(report.Installed, root.GetProperty("installed").GetBoolean());
        Assert.Equal(report.PrefixContractPreserved, root.GetProperty("prefixContractPreserved").GetBoolean());
        Assert.Equal(report.NewManifestNumber, root.GetProperty("newManifestNumber").GetUInt64());
        Assert.Equal(report.RecoveredEntries, root.GetProperty("recoveredEntries").GetInt64());
        Assert.Equal(report.PreservedFiles, root.GetProperty("preservedFiles").EnumerateArray().Select(item => item.GetString()!));
        JsonElement[] findings = [.. root.GetProperty("findings").EnumerateArray()];
        Assert.Equal(report.Findings.Count, findings.Length);
        Assert.Contains(report.Findings, finding => finding.Severity == FindingSeverity.Error);
        for (int i = 0; i < findings.Length; i++)
        {
            InspectionFinding expected = report.Findings[i];
            Assert.Equal(expected.Severity.ToString(), findings[i].GetProperty("severity").GetString());
            Assert.Equal(expected.Code, findings[i].GetProperty("code").GetString());
            Assert.Equal(expected.FileName, findings[i].GetProperty("fileName").GetString());
            Assert.Equal(expected.Offset, findings[i].GetProperty("offset").GetInt64());
            Assert.Equal(expected.Length, findings[i].GetProperty("length").GetInt64());
            Assert.Equal(expected.Message, findings[i].GetProperty("message").GetString());
        }

        byte[] empty = RepairReportWriter.Serialize(new RepairReport(false, false, null, 0, [], []));
        using var nothing = JsonDocument.Parse(empty);
        Assert.Equal(JsonValueKind.Null, nothing.RootElement.GetProperty("newManifestNumber").ValueKind);
    }

    [Fact]
    public async Task Invalid_requests_are_rejected_before_anything_changes()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        await CreateAsync(fileSystem, path);
        SortedDictionary<string, byte[]> before = Snapshot(fileSystem, path);
        StratumException readOnly = await Assert.ThrowsAsync<StratumException>(
            () => RepairAsync(fileSystem, path, Quiet() with { ReadOnly = true }).AsTask());
        Assert.Equal(StratumErrorCode.ReadOnly, readOnly.Code);
        StratumException identity = await Assert.ThrowsAsync<StratumException>(
            () => RepairAsync(fileSystem, path, Quiet() with { Comparer = new RenamedComparer() }).AsTask());
        Assert.Equal(StratumErrorCode.IdentityMismatch, identity.Code);
        await using (StratumDb db = await OpenAsync(fileSystem, path, Quiet()))
        {
            await Assert.ThrowsAsync<DatabaseLockedException>(() => RepairAsync(fileSystem, path).AsTask());
        }

        before = Snapshot(fileSystem, path);
        await Assert.ThrowsAsync<InvalidOperationException>(() => RepairAsync(fileSystem, NewPath()).AsTask());
        await Assert.ThrowsAsync<ArgumentException>(() => RepairAsync(fileSystem, string.Empty).AsTask());
        using var canceled = new CancellationTokenSource();
        await canceled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => StratumDb.RepairAsync(path, Quiet(), fileSystem, null, canceled.Token).AsTask());
        AssertUnchanged(before, fileSystem, path);
        await Assert.ThrowsAsync<InvalidOperationException>(() => StratumDb.RepairAsync(
            Path.Combine(Path.GetTempPath(), "stratum-missing-" + Guid.NewGuid().ToString("N")), new StratumOptions(), null, Token).AsTask());
    }

    [Fact]
    public async Task Crash_at_every_boundary_of_the_installation_leaves_the_original_or_the_repaired_state()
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
                    string current = Encoding.ASCII.GetString(ReadFile(fileSystem, Path.Combine(path, "CURRENT")));
                    fileSystem.InjectFault(operation, occurrence, timing, crash: true);
                    Exception? failure = await Xunit.Record.ExceptionAsync(() => RepairAsync(fileSystem, path).AsTask());
                    fileSystem.ClearFault();
                    if (failure is null)
                    {
                        continue;
                    }

                    crashed = true;
                    Assert.IsType<SimulatedCrashException>(failure);
                    string after = Encoding.ASCII.GetString(ReadFile(fileSystem, Path.Combine(path, "CURRENT")));
                    if (after == current)
                    {
                        original++;
                    }
                    else
                    {
                        repaired++;
                    }

                    string point = $"{operation} #{occurrence} {timing}";
                    await using (StratumDb db = await OpenAsync(fileSystem, path, Quiet()))
                    {
                        AssertMatches(db, model, 40);
                    }

                    VerifyReport report = await StratumDb.VerifyAsync(path, Quiet(), fileSystem, Token);
                    Assert.True(report.IsValid, point + ": " + Describe(report.Findings));
                    RepairReport again = await RepairAsync(fileSystem, path);
                    Assert.True(again.Installed, point);
                    await AssertRepairedAsync(fileSystem, path, model, 40);
                }

                if (!crashed)
                {
                    break;
                }
            }
        }

        Assert.True(original > 0 && repaired > 0, $"original {original}, repaired {repaired}");
    }

    /// <summary>Writes a table of explicit entries; entries must be in internal-key order.</summary>
    private static string WriteTable(InMemoryFileSystem fileSystem, string directory, long number, int blockBytes,
        params (string Key, ulong Sequence, EntryType Type, string Value)[] entries)
    {
        string name = DatabaseFileNames.Table(number);
        StratumOptions options = Quiet() with { DataBlockBytes = blockBytes };
        using (IRandomAccessFile file = fileSystem.CreateFile(Path.Combine(directory, name)))
        using (var builder = new TableBuilder(file, name, TableBuilderOptions.From(options, DateTimeOffset.UnixEpoch)))
        {
            foreach ((string key, ulong sequence, EntryType type, string value) in entries)
            {
                byte[] encoded = new byte[InternalKey.GetEncodedLength(Encoding.UTF8.GetByteCount(key))];
                InternalKey.Encode(encoded, Bytes(key), sequence, type);
                builder.Add(encoded, type == EntryType.Delete ? [] : Bytes(value));
            }

            builder.Finish();
        }

        fileSystem.SyncDirectory(directory);
        return Path.Combine(directory, name);
    }
}
