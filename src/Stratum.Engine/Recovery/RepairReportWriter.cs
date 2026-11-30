using System.Buffers;
using System.Text.Json;
using Stratum.Engine.IO;

namespace Stratum.Engine.Recovery;

/// <summary>
/// Writes a <see cref="RepairReport"/> as UTF-8 JSON with <see cref="Utf8JsonWriter"/>: camelCase names equal to the
/// report members, findings as objects with the <see cref="InspectionFinding"/> members and severities as strings.
/// </summary>
internal static class RepairReportWriter
{
    /// <summary>Serializes <paramref name="report"/>.</summary>
    /// <param name="report">The report.</param>
    /// <returns>The UTF-8 JSON bytes.</returns>
    public static byte[] Serialize(RepairReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var buffer = new ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            json.WriteStartObject();
            json.WriteBoolean("installed", report.Installed);
            json.WriteBoolean("prefixContractPreserved", report.PrefixContractPreserved);
            if (report.NewManifestNumber is { } manifest)
            {
                json.WriteNumber("newManifestNumber", manifest);
            }
            else
            {
                json.WriteNull("newManifestNumber");
            }

            json.WriteNumber("recoveredEntries", report.RecoveredEntries);
            json.WriteStartArray("preservedFiles");
            foreach (string name in report.PreservedFiles)
            {
                json.WriteStringValue(name);
            }

            json.WriteEndArray();
            json.WriteStartArray("findings");
            foreach (InspectionFinding finding in report.Findings)
            {
                json.WriteStartObject();
                json.WriteString("severity", finding.Severity.ToString());
                json.WriteString("code", finding.Code);
                json.WriteString("fileName", finding.FileName);
                json.WriteNumber("offset", finding.Offset);
                json.WriteNumber("length", finding.Length);
                json.WriteString("message", finding.Message);
                json.WriteEndObject();
            }

            json.WriteEndArray();
            json.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>Creates or replaces <paramref name="path"/> with the serialized report and flushes it.</summary>
    /// <param name="fileSystem">The file system.</param>
    /// <param name="path">The full report path.</param>
    /// <param name="report">The report.</param>
    public static void Write(IFileSystem fileSystem, string path, RepairReport report)
    {
        byte[] bytes = Serialize(report);
        if (fileSystem.FileExists(path))
        {
            fileSystem.DeleteFile(path);
        }

        using IRandomAccessFile file = fileSystem.CreateFile(path);
        file.Write(bytes, 0);
        file.FlushToDisk();
    }
}
