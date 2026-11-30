using System.Text;
using System.Text.Json;
using Stratum.Cli;

namespace Stratum.Cli.Tests;

public sealed class RenderingTests
{
    [Fact]
    public void ReportsAndLogRecords_RenderHumanAndJsonWithoutLosingPrecision()
    {
        InspectionFinding[] findings = [new(FindingSeverity.Error, "log-checksum-mismatch", "000001.log", 12, 7, "Checksum differs.")];
        var verification = new VerifyReport(true, false, 1, 19, 0, findings);
        var repair = new RepairReport(true, false, ulong.MaxValue, 1, ["000001.log"], findings);
        var edit = new VersionEditDescription(true,
            [new FileDescription(ulong.MaxValue, 0, 100, new byte[] { 1 }, new byte[] { 2 }, 1, ulong.MaxValue)],
            [new RemovedFile(1, 2)], [new CompactionPointer(1, new byte[] { 1 })], 3, ulong.MaxValue, 5, "bytewise", null);
        var wal = new InspectedLogRecord(0, 19, ChecksumStatus.Valid, false, ulong.MaxValue,
            [new InspectedEntry(new byte[] { 1 }, new byte[] { 2 }, ulong.MaxValue, EntryType.Put)], null, findings);
        InspectedLogRecord manifest = wal with { Entries = [], FirstSequence = null, VersionEdit = edit };
        using var human = new StringWriter();
        CliRendering.WriteVerification(verification, null, human);
        CliRendering.WriteRepair(repair, null, human);
        CliRendering.WriteRepair(repair with { Installed = false, NewManifestNumber = null }, null, human);
        CliRendering.WriteLogRecord(wal, null, human);
        CliRendering.WriteLogRecord(manifest, null, human);
        Assert.Contains("Checksum differs.", human.ToString(), StringComparison.Ordinal);
        Assert.Contains("18446744073709551615", human.ToString(), StringComparison.Ordinal);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartArray();
            CliRendering.WriteVerification(verification, writer, human);
            CliRendering.WriteRepair(repair, writer, human);
            CliRendering.WriteLogRecord(wal, writer, human);
            CliRendering.WriteLogRecord(manifest, writer, human);
            writer.WriteEndArray();
        }
        using var json = JsonDocument.Parse(stream.ToArray());
        Assert.Equal("18446744073709551615", json.RootElement[1].GetProperty("newManifestNumber").GetString());
        Assert.Equal("18446744073709551615", json.RootElement[2].GetProperty("firstSequence").GetString());
        Assert.Equal("AQ==", json.RootElement[2].GetProperty("entries")[0].GetProperty("key").GetString());
        Assert.Equal("18446744073709551615", json.RootElement[3].GetProperty("versionEdit").GetProperty("lastSequence").GetString());
        ulong parsed = JsonSerializer.Deserialize("\"18446744073709551615\"", CliJsonContext.Default.UInt64);
        Assert.Equal(ulong.MaxValue, parsed);
    }
}
