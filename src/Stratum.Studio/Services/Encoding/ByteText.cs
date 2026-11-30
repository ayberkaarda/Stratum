using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Stratum.Studio.Services.Encoding;

internal enum ByteEncoding { Utf8, Hex }
internal sealed record HexDumpLine(long Offset, string Hex, string Ascii);

internal static class ByteText
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static bool IsValidUtf8(ReadOnlySpan<byte> bytes)
    {
        try { StrictUtf8.GetCharCount(bytes); return true; }
        catch (DecoderFallbackException) { return false; }
    }

    public static string Format(ReadOnlySpan<byte> bytes, ByteEncoding encoding)
    {
        if (encoding == ByteEncoding.Hex || !IsValidUtf8(bytes))
        {
            return Convert.ToHexStringLower(bytes);
        }
        StringBuilder result = new();
        foreach (char character in StrictUtf8.GetString(bytes))
        {
            if (char.IsControl(character)) { result.Append(CultureInfo.InvariantCulture, $"\\x{(int)character:x2}"); }
            else { result.Append(character); }
        }
        return result.ToString();
    }

    public static bool TryParse(string text, ByteEncoding encoding, out byte[] bytes, out string? error)
    {
        error = null;
        if (encoding == ByteEncoding.Utf8) { bytes = System.Text.Encoding.UTF8.GetBytes(text); return true; }
        List<char> digits = [];
        for (int index = 0; index < text.Length; index++)
        {
            char digit = text[index];
            if (char.IsWhiteSpace(digit)) { continue; }
            if (!Uri.IsHexDigit(digit))
            {
                bytes = [];
                error = $"Invalid hex digit '{digit}' at position {index}";
                return false;
            }
            digits.Add(digit);
        }
        if (digits.Count % 2 != 0) { bytes = []; error = "Odd number of hex digits"; return false; }
        bytes = Convert.FromHexString(new string([.. digits]));
        return true;
    }

    public static IReadOnlyList<HexDumpLine> HexDump(ReadOnlySpan<byte> bytes, int maxBytes = 65536)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        List<HexDumpLine> lines = [];
        int length = Math.Min(bytes.Length, maxBytes);
        for (int offset = 0; offset < length; offset += 16)
        {
            StringBuilder hex = new();
            StringBuilder ascii = new();
            for (int column = 0; column < Math.Min(16, length - offset); column++)
            {
                if (column > 0) { hex.Append(column == 8 ? "  " : " "); }
                byte value = bytes[offset + column];
                hex.Append(value.ToString("x2", CultureInfo.InvariantCulture));
                ascii.Append(value is >= 32 and <= 126 ? (char)value : '.');
            }
            lines.Add(new(offset, hex.ToString(), ascii.ToString()));
        }
        return lines;
    }

    public static bool TryFormatJson(ReadOnlySpan<byte> utf8, out string formatted)
    {
        formatted = string.Empty;
        if (!IsValidUtf8(utf8)) { return false; }
        try
        {
            using var document = JsonDocument.Parse(utf8.ToArray());
            using MemoryStream stream = new();
            using (Utf8JsonWriter writer = new(stream, new JsonWriterOptions { Indented = true })) { document.WriteTo(writer); }
            formatted = System.Text.Encoding.UTF8.GetString(stream.ToArray());
            return true;
        }
        catch (JsonException) { return false; }
    }

    public static string Preview(ReadOnlySpan<byte> bytes, ByteEncoding encoding, int maxChars = 48)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxChars);
        string text = Format(bytes, encoding);
        return text.Length > maxChars ? string.Concat(text.AsSpan(0, maxChars), "…") : text;
    }
}
