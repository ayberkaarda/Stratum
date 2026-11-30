using System.IO.Hashing;
using System.Runtime.CompilerServices;

namespace Stratum.Engine.Primitives;

/// <summary>
/// The XxHash3-64 key hash used by bloom filters and its double-hashing probe sequence (FORMAT.md 8.8, ADR 0006).
/// </summary>
internal static class Hashing
{
    /// <summary>Computes XxHash3-64 with seed 0.</summary>
    /// <param name="data">The hashed bytes.</param>
    /// <returns>The 64-bit hash.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong Hash64(ReadOnlySpan<byte> data) => XxHash3.HashToUInt64(data, 0);

    /// <summary>Splits the XxHash3-64 hash of <paramref name="key"/> into the two bloom hash halves.</summary>
    /// <param name="key">The key or prefix bytes.</param>
    /// <param name="h1">The low 32 bits of the hash.</param>
    /// <param name="h2">The high 32 bits of the hash.</param>
    public static void BloomHash(ReadOnlySpan<byte> key, out uint h1, out uint h2)
    {
        ulong hash = Hash64(key);
        h1 = (uint)hash;
        h2 = (uint)(hash >> 32);
    }

    /// <summary>
    /// Gets the bit selected by probe <paramref name="probe"/>: <c>g = (uint32)(h1 + probe * h2)</c> in wrapping 32-bit
    /// arithmetic, then <c>g mod bitCount</c> taken in 64 bits. A filter block may hold up to 1 GiB, so the bit count
    /// can reach and exceed 2^32 (FORMAT.md 8.8 and 10).
    /// </summary>
    /// <param name="h1">The low hash half.</param>
    /// <param name="h2">The high hash half.</param>
    /// <param name="probe">The zero-based probe index.</param>
    /// <param name="bitCount">The number of bits in the filter; positive.</param>
    /// <returns>A bit index from 0 to <paramref name="bitCount"/> - 1.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong ProbeBit(uint h1, uint h2, uint probe, ulong bitCount) => (ulong)unchecked(h1 + (probe * h2)) % bitCount;
}
