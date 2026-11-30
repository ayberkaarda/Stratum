using System.Globalization;
using System.Text.Json;

namespace Stratum.Cli;

internal static class CliRendering
{
    internal static void WriteVerification(VerifyReport report, Utf8JsonWriter? json, TextWriter output)
    {
        if (json is not null)
        {
            JsonSerializer.Serialize(json, report, CliJsonContext.Default.VerifyReport);
            return;
        }
        output.WriteLine(FormattableString.Invariant($"{(report.IsValid && report.Complete ? "Valid" : "Invalid or incomplete")}; files: {report.FilesChecked}; bytes: {report.BytesChecked}; discarded WAL bytes: {report.DiscardedWalBytes}"));
        WriteFindings(report.Findings, output);
    }

    internal static void WriteRepair(RepairReport report, Utf8JsonWriter? json, TextWriter output)
    {
        if (json is not null)
        {
            JsonSerializer.Serialize(json, report, CliJsonContext.Default.RepairReport);
            return;
        }
        output.WriteLine(FormattableString.Invariant($"Installed: {report.Installed}; prefix preserved: {report.PrefixContractPreserved}; recovered entries: {report.RecoveredEntries}; manifest: {report.NewManifestNumber?.ToString(CultureInfo.InvariantCulture) ?? "none"}"));
        foreach (string file in report.PreservedFiles) { output.WriteLine($"Preserved: {file}"); }
        WriteFindings(report.Findings, output);
    }

    internal static void WriteLogRecord(InspectedLogRecord record, Utf8JsonWriter? json, TextWriter output)
    {
        if (json is not null)
        {
            JsonSerializer.Serialize(json, record, CliJsonContext.Default.InspectedLogRecord);
            return;
        }
        output.WriteLine(FormattableString.Invariant($"Offset: {record.Offset}; bytes: {record.PhysicalBytes}; checksum: {record.Checksum}; torn tail: {record.TornTail}; first sequence: {record.FirstSequence?.ToString(CultureInfo.InvariantCulture) ?? "none"}"));
        foreach (InspectedEntry entry in record.Entries)
        {
            output.WriteLine(FormattableString.Invariant($"{entry.Sequence}\t{entry.Type}\t{Convert.ToHexString(entry.Key.Span)}\t{Convert.ToHexString(entry.Value.Span)}"));
        }
        if (record.VersionEdit is { } edit)
        {
            output.WriteLine(FormattableString.Invariant($"Snapshot: {edit.IsSnapshot}; added: {edit.Added.Count}; removed: {edit.Removed.Count}; compaction pointers: {edit.CompactPointers.Count}; log: {edit.LogNumber}; last sequence: {edit.LastSequence}; next file: {edit.NextFileNumber}"));
            foreach (FileDescription file in edit.Added) { output.WriteLine(FormattableString.Invariant($"Add: {file.Number}; level: {file.Level}; bytes: {file.SizeBytes}")); }
            foreach (RemovedFile file in edit.Removed) { output.WriteLine(FormattableString.Invariant($"Remove: {file.Number}; level: {file.Level}")); }
        }
        WriteFindings(record.Findings, output);
    }

    internal static void WriteDescription<T>(string label, T value,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo, TextWriter output)
    {
        WriteElement(label, JsonSerializer.SerializeToElement(value, typeInfo), output);
    }

    private static void WriteElement(string label, JsonElement element, TextWriter output)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty property in element.EnumerateObject())
            {
                WriteElement(label + "." + property.Name, property.Value, output);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            int index = 0;
            foreach (JsonElement item in element.EnumerateArray())
            {
                WriteElement(label + "[" + index.ToString(CultureInfo.InvariantCulture) + "]", item, output);
                index++;
            }
            if (index == 0) { output.WriteLine(label + ": []"); }
        }
        else
        {
            output.WriteLine(label + ": " + element.ToString());
        }
    }
    private static void WriteFindings(IReadOnlyList<InspectionFinding> findings, TextWriter output)
    {
        foreach (InspectionFinding finding in findings)
        {
            output.WriteLine(FormattableString.Invariant($"{finding.Severity} {finding.Code} {finding.FileName}:{finding.Offset}+{finding.Length}: {finding.Message}"));
        }
    }
}

