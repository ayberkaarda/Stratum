namespace Stratum.Engine.Tests.Primitives;

/// <summary>Parses the space-separated hex dumps used by the format documentation.</summary>
internal static class Hex
{
    public static byte[] Parse(string dump) => Convert.FromHexString(dump.Replace(" ", string.Empty, StringComparison.Ordinal));

    public static string Format(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(bytes);
}
