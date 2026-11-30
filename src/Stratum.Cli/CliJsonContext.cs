using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Stratum.Cli;

internal sealed record CliError(string Code, string Message, string? FileName = null, long? Offset = null);
internal sealed record BenchResult(long Operations, double ElapsedSeconds, double OperationsPerSecond,
    double P50Microseconds, double P99Microseconds, int Seed);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true, Converters = new[] { typeof(SequenceConverter) })]
[JsonSerializable(typeof(EngineStats))]
[JsonSerializable(typeof(VersionDescription))]
[JsonSerializable(typeof(SstFooter))]
[JsonSerializable(typeof(SstProperties))]
[JsonSerializable(typeof(IReadOnlyList<BlockDescription>))]
[JsonSerializable(typeof(IReadOnlyList<IndexEntry>))]
[JsonSerializable(typeof(BloomDescription))]
[JsonSerializable(typeof(InspectedEntry))]
[JsonSerializable(typeof(InspectedLogRecord))]
[JsonSerializable(typeof(VerifyReport))]
[JsonSerializable(typeof(RepairReport))]
[JsonSerializable(typeof(CliError))]
[JsonSerializable(typeof(BenchResult))]
internal sealed partial class CliJsonContext : JsonSerializerContext;

internal sealed class SequenceConverter : JsonConverter<ulong>
{
    public override ulong Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        ulong.Parse(reader.GetString()!, CultureInfo.InvariantCulture);

    public override void Write(Utf8JsonWriter writer, ulong value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString(CultureInfo.InvariantCulture));
}
