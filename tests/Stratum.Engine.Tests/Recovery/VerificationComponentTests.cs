using Stratum.Engine.IO;
using Stratum.Engine.Primitives;
using Stratum.Engine.Primitives.Comparers;
using Stratum.Engine.Recovery;
using Stratum.Engine.Tests.Database;
using Stratum.Engine.Version;
using static Stratum.Engine.Tests.Database.DatabaseTestKit;
using static Stratum.Engine.Tests.Recovery.VerificationTestKit;

namespace Stratum.Engine.Tests.Recovery;

public sealed class VerificationComponentTests
{
    private static FileMetadata File(ulong number, string smallest, string largest, ulong sequence = 1) =>
        new(number, 100, Key(smallest, sequence), Key(largest, sequence), sequence, sequence);

    private static byte[] Key(string user, ulong sequence)
    {
        byte[] key = new byte[InternalKey.GetEncodedLength(user.Length)];
        InternalKey.Encode(key, Bytes(user), sequence, EntryType.Put);
        return key;
    }

    private static (ManifestState State, FindingList Findings) Replay(StratumOptions options, params VersionEdit[] edits)
    {
        var fileSystem = new InMemoryFileSystem();
        string directory = NewPath();
        fileSystem.CreateDirectory(directory);
        WriteRawLog(fileSystem, directory, "MANIFEST-000050", Array.ConvertAll(edits, edit => edit.Encode()));
        var findings = new FindingList();
        using IRandomAccessFile file = fileSystem.OpenFile(Path.Combine(directory, "MANIFEST-000050"));
        ManifestState state = LogVerifier.VerifyManifest(file, "MANIFEST-000050", options, findings, Token, out bool complete);
        Assert.True(complete);
        return (state, findings);
    }

    private static string[] Messages(FindingList findings, string code) =>
        [.. findings.ToSortedList().Where(finding => finding.Code == code).Select(finding => finding.Message)];

    [Fact]
    public void Manifest_replay_reports_every_state_rule_and_continues()
    {
        VersionEdit snapshot = SnapshotEdit(10, 40, 100, (0, File(11, "a", "c")), (1, File(12, "d", "f")));
        var deleteAbsent = new VersionEdit { LogNumber = 9, LastSequence = 90 };
        deleteAbsent.AddDeletedFile(2, 12);
        deleteAbsent.AddNewFile(0, File(11, "x", "y"));
        var beyond = new VersionEdit { NextFileNumber = 45 };
        beyond.AddNewFile(2, File(46, "g", "h"));
        var marked = new VersionEdit { IsSnapshot = true, ComparerName = "stratum.bytewise", LogNumber = 10, NextFileNumber = 47, LastSequence = 100, PrefixExtractorName = "test.two-byte" };
        marked.SetCompactPointer(1, Key("e", 5));

        (ManifestState state, FindingList findings) = Replay(new StratumOptions { PrefixExtractor = new OneBytePrefixExtractor() },
            snapshot, deleteAbsent, beyond, marked);
        string[] invalid = Messages(findings, "manifest-state-invalid");
        Assert.Contains(invalid, message => message.Contains("decreases", StringComparison.Ordinal));
        Assert.Contains(invalid, message => message.Contains("file 12 at level 2", StringComparison.Ordinal));
        Assert.Contains(invalid, message => message.Contains("adds file 11", StringComparison.Ordinal));
        Assert.Contains(invalid, message => message.Contains("at or above the next file number", StringComparison.Ordinal));
        Assert.Contains(invalid, message => message.Contains("snapshot marker", StringComparison.Ordinal));
        Assert.Single(Messages(findings, "identity-mismatch"));
        Assert.True(state.IdentityMismatch);
        Assert.Equal(4, state.EditCount);
        Assert.True(state.IsUsable);
        Assert.Equal((10UL, 47UL, 100UL), (state.LogNumber!.Value, state.NextFileNumber!.Value, state.LastSequence!.Value));
        Assert.Equal([11UL, 12UL, 46UL], state.GetFiles().Select(file => file.File.Number));
    }

    [Fact]
    public void Manifest_replay_requires_a_snapshot_and_the_watermarks()
    {
        var delta = new VersionEdit { LastSequence = 3 };
        (ManifestState state, FindingList findings) = Replay(new StratumOptions(), delta);
        string[] invalid = Messages(findings, "manifest-state-invalid");
        Assert.Contains(invalid, message => message.Contains("not a snapshot", StringComparison.Ordinal));
        Assert.Contains(invalid, message => message.Contains("does not record", StringComparison.Ordinal));
        Assert.False(state.IsUsable);

        (state, findings) = Replay(new StratumOptions(), SnapshotEdit(10, 60, 0));
        Assert.Equal(0, findings.Count);
        Assert.True(state.IsUsable);

        (_, findings) = Replay(new StratumOptions(), SnapshotEdit(10, 50, 0));
        Assert.Contains(Messages(findings, "manifest-state-invalid"),
            message => message.Contains("manifest number", StringComparison.Ordinal));

        var fileSystem = new InMemoryFileSystem();
        string directory = NewPath();
        fileSystem.CreateDirectory(directory);
        using (fileSystem.CreateFile(Path.Combine(directory, "MANIFEST-000003")))
        {
        }

        findings = new FindingList();
        using IRandomAccessFile empty = fileSystem.OpenFile(Path.Combine(directory, "MANIFEST-000003"));
        state = LogVerifier.VerifyManifest(empty, "MANIFEST-000003", new StratumOptions(), findings, Token, out _);
        Assert.Contains(Messages(findings, "manifest-state-invalid"), message => message.Contains("no complete edit", StringComparison.Ordinal));
        Assert.False(state.IsUsable);
    }

    [Fact]
    public void Undecodable_edit_oversized_record_and_canceled_traversal()
    {
        var fileSystem = new InMemoryFileSystem();
        string directory = NewPath();
        fileSystem.CreateDirectory(directory);
        byte[] snapshot = SnapshotEdit(10, 20, 0).Encode();
        long[] offsets = WriteRawLog(fileSystem, directory, "MANIFEST-000005", snapshot, [0x63, 0x01]);
        var findings = new FindingList();
        using (IRandomAccessFile file = fileSystem.OpenFile(Path.Combine(directory, "MANIFEST-000005")))
        {
            LogVerifier.VerifyManifest(file, "MANIFEST-000005", new StratumOptions(), findings, Token, out _);
        }

        InspectionFinding invalid = Assert.Single(findings.ToSortedList());
        Assert.Equal(("manifest-edit-invalid", offsets[1]), (invalid.Code, invalid.Offset));

        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        findings = new FindingList();
        using (IRandomAccessFile file = fileSystem.OpenFile(Path.Combine(directory, "MANIFEST-000005")))
        {
            LogVerifier.VerifyManifest(file, "MANIFEST-000005", new StratumOptions(), findings, canceled.Token, out bool complete);
            Assert.False(complete);
            WalTraversal traversal = LogVerifier.VerifyWal(file, "000001.log", tail: false, 0, findings, canceled.Token);
            Assert.False(traversal.Complete);
        }

        Assert.Equal(0, findings.Count);
    }

    [Fact]
    public void Defect_reasons_map_to_codes()
    {
        Assert.Equal("log-checksum-mismatch", LogVerifier.Classify("x: Fragment checksum mismatch.", out bool torn));
        Assert.False(torn);
        Assert.Equal("log-record-too-large", LogVerifier.Classify("x: Logical record exceeds the size limit.", out _));
        Assert.Equal("log-torn-tail", LogVerifier.Classify("x: Truncated fragment payload.", out torn));
        Assert.True(torn);
        Assert.Equal("log-torn-tail", LogVerifier.Classify("x: End of file within a partial record.", out torn));
        Assert.True(torn);
        Assert.Equal("log-framing-invalid", LogVerifier.Classify("x: Invalid fragment type.", out torn));
        Assert.False(torn);
    }

    [Fact]
    public void Level_checker_reports_order_and_overlap()
    {
        var comparer = new InternalKeyComparer(BytewiseKeyComparer.Instance);
        var findings = new FindingList();
        LeveledFile[] files =
        [
            new(0, File(1, "a", "z")), new(0, File(2, "a", "z")),
            new(2, File(3, "m", "p")), new(2, File(4, "a", "c")), new(2, File(5, "c", "d")),
        ];
        LevelChecker.Check(files, comparer, presorted: true, "MANIFEST-000009", findings);
        string[] messages = Messages(findings, "level-overlap");
        Assert.Equal(["Files 3 and 4 at level 2 are out of key order.", "Files 4 and 5 overlap at level 2."], messages);

        findings = new FindingList();
        LevelChecker.Check(files, comparer, presorted: false, "MANIFEST-000009", findings);
        Assert.Equal(["Files 4 and 5 overlap at level 2."], Messages(findings, "level-overlap"));
    }

    [Fact]
    public void Findings_are_ordered_by_file_then_offset_keeping_insertion_order()
    {
        var findings = new FindingList();
        findings.Information("c", "b.log", 5, 0, "1");
        findings.Warning("c", "a.log", 9, 0, "2");
        findings.Add(FindingSeverity.Error, "c", "b.log", 1, 0, "3");
        findings.Error("c", "a.log", 9, 0, "4");
        findings.Error("c", string.Empty, 0, 0, "5");
        Assert.True(findings.HasErrors);
        Assert.Equal(["5", "2", "4", "3", "1"], findings.ToSortedList().Select(finding => finding.Message));
    }

    [Fact]
    public void Captured_file_never_reads_beyond_its_length_and_rejects_writes()
    {
        var fileSystem = new InMemoryFileSystem();
        string directory = NewPath();
        fileSystem.CreateDirectory(directory);
        string path = Path.Combine(directory, "000001.log");
        using (IRandomAccessFile created = fileSystem.CreateFile(path))
        {
            created.Write(new byte[100], 0);
        }

        using var file = new CapturedFile(fileSystem.OpenFile(path), 60);
        byte[] buffer = new byte[100];
        Assert.Equal(60, file.Read(buffer, 0));
        Assert.Equal(10, file.Read(buffer, 50));
        Assert.Equal(0, file.Read(buffer, 60));
        Assert.Equal(0, file.Read([], 0));
        Assert.False(file.Shortened);
        Assert.Equal(100, file.CurrentLength);
        Assert.Throws<InvalidOperationException>(() => file.Write([1], 0));
        Assert.Throws<InvalidOperationException>(() => file.SetLength(1));
        Assert.Throws<InvalidOperationException>(file.FlushToDisk);
        Assert.Throws<ArgumentOutOfRangeException>(() => new CapturedFile(fileSystem.OpenFile(path), -1));

        Truncate(fileSystem, path, 30);
        Assert.Equal(30, file.Read(buffer, 0));
        Assert.Equal(0, file.Read(buffer, 30));
        Assert.True(file.Shortened);
    }

    [Fact]
    public void Report_paths_resolve_outside_the_directory()
    {
        string directory = Path.GetFullPath(NewPath());
        Assert.Throws<ArgumentException>(() => DatabaseRepairer.ValidateReportPath(directory, directory));
        Assert.Throws<ArgumentException>(() => DatabaseRepairer.ValidateReportPath(directory, Path.Combine(directory, "r.json")));
        Assert.Throws<ArgumentException>(() => DatabaseRepairer.ValidateReportPath(directory, string.Empty));
        string sibling = directory + "-report.json";
        Assert.Equal(sibling, DatabaseRepairer.ValidateReportPath(directory, sibling));
        if (OperatingSystem.IsWindows())
        {
            Assert.Throws<ArgumentException>(() => DatabaseRepairer.ValidateReportPath(directory,
                Path.Combine(directory.ToUpperInvariant(), "r.json")));
        }
    }
}
