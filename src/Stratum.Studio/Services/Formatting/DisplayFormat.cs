using System.Globalization;

namespace Stratum.Studio.Services.Formatting;

/// <summary>
/// Number and size formatting shared by every Studio view. Counts use group separators, sizes use
/// binary units with at most one decimal, and output is culture-invariant so columns line up.
/// </summary>
internal static class DisplayFormat
{
    private static readonly string[] Units = ["B", "KiB", "MiB", "GiB", "TiB", "PiB"];

    /// <summary>Formats a count with group separators, for example <c>18,442,907</c>.</summary>
    public static string Count(long value) => value.ToString("N0", CultureInfo.InvariantCulture);

    /// <summary>Formats an unsigned count with group separators.</summary>
    public static string Count(ulong value) => value.ToString("N0", CultureInfo.InvariantCulture);

    /// <summary>Formats a byte size in binary units, for example <c>412 B</c>, <c>21.4 MiB</c> or <c>2.5 GiB</c>.</summary>
    public static string Bytes(long bytes)
    {
        int unit = UnitFor(bytes);
        return string.Create(CultureInfo.InvariantCulture, $"{Scaled(bytes, unit)} {Units[unit]}");
    }

    /// <summary>
    /// Formats a used/total pair in the unit of the total, for example <c>("21.4", "/32 MiB")</c>, so the
    /// used part can be emphasised separately.
    /// </summary>
    public static (string Used, string OfTotal) BytesOf(long used, long total)
    {
        int unit = UnitFor(Math.Max(total, used));
        return (Scaled(used, unit), string.Create(CultureInfo.InvariantCulture, $"/{Scaled(total, unit)} {Units[unit]}"));
    }

    private static int UnitFor(long bytes)
    {
        double magnitude = Math.Abs((double)bytes);
        int unit = 0;
        while (magnitude >= 1024 && unit < Units.Length - 1)
        {
            magnitude /= 1024;
            unit++;
        }

        return unit;
    }

    private static string Scaled(long bytes, int unit)
    {
        double value = bytes / Math.Pow(1024, unit);
        return unit == 0
            ? bytes.ToString(CultureInfo.InvariantCulture)
            : value.ToString("0.#", CultureInfo.InvariantCulture);
    }
}
