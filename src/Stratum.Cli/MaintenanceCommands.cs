using System.CommandLine;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Stratum.Cli;

internal static class MaintenanceCommands
{
    internal static async Task<int> ExecuteAsync(string name, ParseResult parsed, Utf8JsonWriter? json,
        TextWriter output, CancellationToken ct)
    {
        if (name == "verify")
        {
            VerifyReport report = await StratumDb.VerifyAsync(parsed.GetValue<string>("db")!,
                new StratumOptions { CreateIfMissing = false }, ct).ConfigureAwait(false);
            json?.WritePropertyName("verification");
            CliRendering.WriteVerification(report, json, output);
            return report.IsValid && report.Complete ? ExitCodes.Success : ExitCodes.Failure;
        }
        if (name == "repair")
        {
            RepairReport report = await StratumDb.RepairAsync(parsed.GetValue<string>("db")!,
                new StratumOptions { CreateIfMissing = false }, parsed.GetValue<string>("--report"), ct).ConfigureAwait(false);
            json?.WritePropertyName("repair");
            CliRendering.WriteRepair(report, json, output);
            return report.Installed ? ExitCodes.Success : ExitCodes.Failure;
        }

        LogInspection inspection = name == "dump-wal"
            ? await StratumInspection.OpenWalAsync(parsed.GetValue<string>("file")!, ct: ct).ConfigureAwait(false)
            : await StratumInspection.OpenManifestAsync(parsed.GetValue<string>("file-or-db")!, ct: ct).ConfigureAwait(false);
        await using ConfiguredAsyncDisposable inspectionLifetime = inspection.ConfigureAwait(false);
        if (json is null)
        {
            output.WriteLine(FormattableString.Invariant($"Kind: {inspection.Kind}; captured bytes: {inspection.CapturedLength}"));
        }
        else
        {
            json.WriteString("kind", inspection.Kind.ToString());
            json.WriteNumber("capturedLength", inspection.CapturedLength);
            json.WriteStartArray("records");
        }
        try
        {
            await foreach (InspectedLogRecord record in inspection.ReadRecordsAsync(ct).ConfigureAwait(false))
            {
                CliRendering.WriteLogRecord(record, json, output);
                json?.Flush();
            }
        }
        finally { json?.WriteEndArray(); }
        if (parsed.GetValue<bool>("--verify"))
        {
            VerifyReport report = await inspection.VerifyAsync(ct).ConfigureAwait(false);
            json?.WritePropertyName("verification");
            CliRendering.WriteVerification(report, json, output);
            return report.IsValid && report.Complete ? ExitCodes.Success : ExitCodes.Failure;
        }
        return ExitCodes.Success;
    }
}
