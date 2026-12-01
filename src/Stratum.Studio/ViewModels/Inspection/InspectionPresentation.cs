using System.Globalization;
using Stratum.Studio.Controls;
using Stratum.Studio.Services.Encoding;
using Stratum.Studio.Services.Inspection;
using Stratum.Studio.ViewModels.Shell;

namespace Stratum.Studio.ViewModels.Inspection;

internal static class InspectionPresentation
{
    public static string Number(long value) => value.ToString("N0", CultureInfo.InvariantCulture);
    public static string Bytes(ReadOnlyMemory<byte> bytes) => ByteText.Format(bytes.Span, ByteEncoding.Utf8);
    public static BadgeViewModel Checksum(ChecksumStatus status) => new(status.ToString(), status == ChecksumStatus.Valid ? BadgeKind.Valid : status == ChecksumStatus.Invalid ? BadgeKind.Corruption : BadgeKind.Neutral);
    public static BadgeViewModel Type(EntryType type) => new(type.ToString(), type == EntryType.Delete ? BadgeKind.Tombstone : BadgeKind.Valid);
    public static FindingRowViewModel Finding(FindingInfo info) => new(info, new(info.Severity.ToString(), info.Severity == FindingSeverity.Error ? BadgeKind.Corruption : info.Severity == FindingSeverity.Warning ? BadgeKind.Slowdown : BadgeKind.Neutral), $"{info.FileName} @ {Number(info.Offset)} + {Number(info.Length)}", info.Message);
}
