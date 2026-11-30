using Stratum.Engine.IO;
using Stratum.Engine.Primitives;
using Stratum.Engine.Tests.Database;
using Stratum.Engine.Version;
using Stratum.Engine.Wal;

namespace Stratum.Engine.Tests.Diagnostics.Inspection;

public sealed class LogInspectionRegressionTests
{
    private const string Snapshot = "8BAA72161B000101107374726174756D2E6279746577697365020403090478080009";
    private const string WalDamage = "656A892711000101000000000000000100000001016B017650D577521100010000000000000000000000000000000000";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(Snapshot + "CAC4D4880E0001048201C4603A39030001048C01", false)]
    [InlineData(Snapshot + "CAC4D488030001048201C4603A39030001000000", true)]
    public async Task Manifest_damage_uses_complete_record_tail_rule(string hex, bool torn)
    {
        var fs = new InMemoryFileSystem();
        fs.CreateDirectory("inspect");
        string path = Path.Combine("inspect", "manifest");
        using (IRandomAccessFile file = fs.CreateFile(path)) { file.Write(Convert.FromHexString(hex), 0); }
        await using LogInspection inspection = await StratumInspection.OpenManifestAsync(path, null, fs, Ct);
        VerifyReport report = await inspection.VerifyAsync(Ct);
        InspectionFinding finding = Assert.Single(report.Findings);
        Assert.Equal(torn, report.IsValid);
        Assert.Equal(torn ? FindingSeverity.Warning : FindingSeverity.Error, finding.Severity);
        Assert.Equal(torn ? "log-torn-tail" : "log-framing-invalid", finding.Code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Wal_checksum_damage_severity_depends_on_live_tail_role(bool live)
    {
        var fs = new InMemoryFileSystem();
        fs.CreateDirectory("inspect");
        string directory = DatabaseTestKit.NewPath();
        ulong number;
        await using (StratumDb initial = await DatabaseTestKit.OpenAsync(fs, directory))
        {
            number = Assert.Single(initial.DescribeCurrentVersion().LiveWalNumbers);
        }
        string path = Path.Combine(directory, DatabaseFileNames.Log((long)number));
        using (IRandomAccessFile file = fs.OpenFile(path, writable: true))
        {
            file.Write(Convert.FromHexString(WalDamage), 0);
        }

        await using StratumDb db = await DatabaseTestKit.OpenAsync(fs, directory, new StratumOptions { ReadOnly = true });
        await using LogInspection inspection = live ? await db.OpenWalAsync(number, ct: Ct)
            : await StratumInspection.OpenWalAsync(path, null, fs, Ct);
        VerifyReport report = await inspection.VerifyAsync(Ct);
        InspectionFinding finding = Assert.Single(report.Findings);
        Assert.Equal(live, report.IsValid);
        Assert.Equal(live ? FindingSeverity.Warning : FindingSeverity.Error, finding.Severity);
        Assert.Equal("log-checksum-mismatch", finding.Code);
        Assert.Equal(24, finding.Offset);
        Assert.Equal(24, report.DiscardedWalBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Manifest_requires_exactly_one_initial_snapshot(bool laterSnapshot)
    {
        var fs = new InMemoryFileSystem();
        fs.CreateDirectory("inspect");
        using (IRandomAccessFile file = fs.CreateFile(Path.Combine("inspect", "manifest")))
        {
            using var writer = new LogWriter(file);
            if (laterSnapshot)
            {
                writer.AddRecord(Convert.FromHexString(Snapshot).AsSpan(LogFormat.HeaderSize));
            }

            writer.AddRecord(laterSnapshot ? Convert.FromHexString(Snapshot).AsSpan(LogFormat.HeaderSize).ToArray()
                : new VersionEdit { LastSequence = 1 }.Encode());
        }

        await using LogInspection inspection = await StratumInspection.OpenManifestAsync(Path.Combine("inspect", "manifest"), null, fs, Ct);
        VerifyReport report = await inspection.VerifyAsync(Ct);
        Assert.False(report.IsValid);
        Assert.Equal("manifest-edit-invalid", Assert.Single(report.Findings).Code);
    }

    [Fact]
    public async Task Read_only_session_without_wal_rejects_synthetic_live_number()
    {
        var fs = new InMemoryFileSystem();
        fs.CreateDirectory("inspect");
        string directory = DatabaseTestKit.NewPath();
        await using (StratumDb db = await DatabaseTestKit.OpenAsync(fs, directory)) { await db.FlushAsync(Ct); }
        foreach (string path in fs.ListFiles(directory))
        {
            if (path.EndsWith(".log", StringComparison.Ordinal)) { fs.DeleteFile(path); }
        }

        await using StratumDb readOnly = await DatabaseTestKit.OpenAsync(fs, directory, new StratumOptions { ReadOnly = true });
        ulong number = Assert.Single(readOnly.DescribeCurrentVersion().LiveWalNumbers);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await readOnly.OpenWalAsync(number, ct: Ct));
    }

    [Fact]
    public async Task Interrupted_record_preserves_valid_fragment_checksums()
    {
        var fs = new InMemoryFileSystem();
        fs.CreateDirectory("inspect");
        byte[] payload = DatabaseTestKit.Record(1, ("k", "v"));
        using (IRandomAccessFile file = fs.CreateFile(Path.Combine("inspect", "wal")))
        {
            byte[] first = new byte[LogFormat.HeaderSize + 1];
            FixedWidth.WriteUInt16(first.AsSpan(4), 1);
            first[6] = (byte)LogFragmentType.First;
            first[7] = 42;
            FixedWidth.WriteUInt32(first, Checksum.Compute(first[6], first.AsSpan(LogFormat.HeaderSize)));
            file.Write(first, 0);
            using var writer = new LogWriter(file, first.Length);
            writer.AddRecord(payload);
        }

        await using LogInspection inspection = await StratumInspection.OpenWalAsync(Path.Combine("inspect", "wal"), null, fs, Ct);
        var records = new List<InspectedLogRecord>();
        await foreach (InspectedLogRecord record in inspection.ReadRecordsAsync(Ct)) { records.Add(record); }
        Assert.Equal(2, records.Count);
        Assert.Equal(ChecksumStatus.Valid, records[0].Checksum);
        Assert.Equal("log-framing-invalid", Assert.Single(records[0].Findings).Code);
    }
}
