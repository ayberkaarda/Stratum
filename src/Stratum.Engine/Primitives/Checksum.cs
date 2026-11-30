using System.IO.Hashing;

namespace Stratum.Engine.Primitives;

/// <summary>
/// Computes <c>checksum32</c>: the low 32 bits of XxHash3-64 with seed 0 (FORMAT.md 1.4, ADR 0004).
/// </summary>
/// <remarks>
/// A checksum over several regions is computed over their concatenation in the given order, never combined from
/// partial results. Multi-region overloads stream the regions through a per-thread hasher, so no call allocates
/// after the first one on a thread and no region is copied.
/// </remarks>
internal static class Checksum
{
    /// <summary>The stored width of a checksum, a <c>fixed32</c>.</summary>
    public const int Size = sizeof(uint);

    [ThreadStatic]
    private static XxHash3? _threadHasher;

    /// <summary>Computes <c>checksum32</c> of <paramref name="data"/>.</summary>
    /// <param name="data">The covered bytes.</param>
    /// <returns>The checksum.</returns>
    public static uint Compute(ReadOnlySpan<byte> data) => (uint)XxHash3.HashToUInt64(data, 0);

    /// <summary>Computes <c>checksum32</c> of <c>first || second</c>.</summary>
    /// <param name="first">The first covered region.</param>
    /// <param name="second">The second covered region.</param>
    /// <returns>The checksum.</returns>
    public static uint Compute(ReadOnlySpan<byte> first, ReadOnlySpan<byte> second)
    {
        XxHash3 hasher = RentHasher();
        hasher.Append(first);
        hasher.Append(second);
        return (uint)hasher.GetCurrentHashAsUInt64();
    }

    /// <summary>Computes <c>checksum32</c> of <c>first || second || third</c>.</summary>
    /// <param name="first">The first covered region.</param>
    /// <param name="second">The second covered region.</param>
    /// <param name="third">The third covered region.</param>
    /// <returns>The checksum.</returns>
    public static uint Compute(ReadOnlySpan<byte> first, ReadOnlySpan<byte> second, ReadOnlySpan<byte> third)
    {
        XxHash3 hasher = RentHasher();
        hasher.Append(first);
        hasher.Append(second);
        hasher.Append(third);
        return (uint)hasher.GetCurrentHashAsUInt64();
    }

    /// <summary>Computes <c>checksum32</c> of <c>prefix || data</c>, the coverage of a log fragment.</summary>
    /// <param name="prefix">The leading byte, such as a fragment type.</param>
    /// <param name="data">The bytes that follow it.</param>
    /// <returns>The checksum.</returns>
    public static uint Compute(byte prefix, ReadOnlySpan<byte> data) => Compute(new ReadOnlySpan<byte>(in prefix), data);

    /// <summary>Computes <c>checksum32</c> of <c>data || suffix</c>, the coverage of a table block.</summary>
    /// <param name="data">The leading bytes, such as block contents.</param>
    /// <param name="suffix">The trailing byte, such as a compression type.</param>
    /// <returns>The checksum.</returns>
    public static uint Compute(ReadOnlySpan<byte> data, byte suffix) => Compute(data, new ReadOnlySpan<byte>(in suffix));

    private static XxHash3 RentHasher()
    {
        XxHash3? hasher = _threadHasher;
        if (hasher is null)
        {
            hasher = new XxHash3(0);
            _threadHasher = hasher;
        }
        else
        {
            hasher.Reset();
        }

        return hasher;
    }
}
