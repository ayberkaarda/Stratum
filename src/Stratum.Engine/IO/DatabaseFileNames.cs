using System.Globalization;

namespace Stratum.Engine.IO;

internal enum DatabaseFileKind
{
    Unknown,
    Lock,
    Current,
    Log,
    Table,
    Manifest,
    Temporary,
}

/// <summary>Case-sensitive, ASCII-only names from the single shared positive file-number space.</summary>
internal static class DatabaseFileNames
{
    internal static string Log(long number) => Number(number) + ".log";
    internal static string Table(long number) => Number(number) + ".sst";
    internal static string Manifest(long number) => "MANIFEST-" + Number(number);
    internal static string Temporary(long number) => Number(number) + ".dbtmp";

    internal static bool TryParse(ReadOnlySpan<char> name, out DatabaseFileKind kind, out long number)
    {
        number = 0;
        if (name.SequenceEqual("LOCK"))
        {
            kind = DatabaseFileKind.Lock;
            return true;
        }

        if (name.SequenceEqual("CURRENT"))
        {
            kind = DatabaseFileKind.Current;
            return true;
        }

        ReadOnlySpan<char> digits;
        if (name.StartsWith("MANIFEST-", StringComparison.Ordinal))
        {
            kind = DatabaseFileKind.Manifest;
            digits = name[9..];
        }
        else if (name.EndsWith(".log", StringComparison.Ordinal))
        {
            kind = DatabaseFileKind.Log;
            digits = name[..^4];
        }
        else if (name.EndsWith(".sst", StringComparison.Ordinal))
        {
            kind = DatabaseFileKind.Table;
            digits = name[..^4];
        }
        else if (name.EndsWith(".dbtmp", StringComparison.Ordinal))
        {
            kind = DatabaseFileKind.Temporary;
            digits = name[..^6];
        }
        else
        {
            kind = DatabaseFileKind.Unknown;
            return false;
        }

        if (digits.Length >= 6)
        {
            long value = 0;
            bool valid = true;
            foreach (char digit in digits)
            {
                if (digit is < '0' or > '9' || value > (long.MaxValue - (digit - '0')) / 10)
                {
                    valid = false;
                    break;
                }

                value = (value * 10) + digit - '0';
            }

            if (valid && value > 0)
            {
                number = value;
                return true;
            }
        }

        kind = DatabaseFileKind.Unknown;
        return false;
    }

    private static string Number(long number)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(number);
        return number.ToString("D6", CultureInfo.InvariantCulture);
    }
}
