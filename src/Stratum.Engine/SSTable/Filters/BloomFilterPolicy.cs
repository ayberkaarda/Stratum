using System.Runtime.CompilerServices;
using Stratum.Engine.Primitives;

namespace Stratum.Engine.SSTable.Filters;

/// <summary>
/// Sizing and probing rules shared by the bloom filter builder and reader (FORMAT.md 8.8, ADR 0006).
/// </summary>
internal static class BloomFilterPolicy
{
    /// <summary>The smallest accepted bits-per-key setting of an enabled filter.</summary>
    public const int MinBitsPerKey = 1;

    /// <summary>The largest accepted bits-per-key setting.</summary>
    public const int MaxBitsPerKey = 32;

    /// <summary>The largest probe count of the current encoding; larger stored values are reserved.</summary>
    public const int MaxProbes = 30;

    /// <summary>The smallest bit array, in bytes (64 bits).</summary>
    public const int MinBitArrayBytes = 8;

    private const int MinBitArrayBits = MinBitArrayBytes * 8;

    /// <summary>Gets the probe count <c>k = clamp((bpk * 69 + 50) / 100, 1, 30)</c>.</summary>
    /// <param name="bitsPerKey">The bits per key, from <see cref="MinBitsPerKey"/> to <see cref="MaxBitsPerKey"/>.</param>
    /// <returns>The number of probes per key.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="bitsPerKey"/> is out of range.</exception>
    public static int GetProbeCount(int bitsPerKey)
    {
        ValidateBitsPerKey(bitsPerKey);
        return Math.Clamp(((bitsPerKey * 69) + 50) / 100, 1, MaxProbes);
    }

    /// <summary>Gets the bit array length <c>(max(n * bpk, 64) + 7) / 8</c> in bytes.</summary>
    /// <param name="keyCount">The number of keys added to the filter; not negative.</param>
    /// <param name="bitsPerKey">The bits per key, from <see cref="MinBitsPerKey"/> to <see cref="MaxBitsPerKey"/>.</param>
    /// <returns>The bit array length in bytes, excluding the probe-count byte.</returns>
    /// <exception cref="ArgumentOutOfRangeException">An argument is out of range.</exception>
    public static long GetBitArrayBytes(long keyCount, int bitsPerKey)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(keyCount);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(keyCount, long.MaxValue / MaxBitsPerKey);
        ValidateBitsPerKey(bitsPerKey);
        long bits = Math.Max(keyCount * bitsPerKey, MinBitArrayBits);
        return (bits + 7) / 8;
    }

    /// <summary>
    /// Gets the bit selected by probe <paramref name="probe"/> for a key whose bloom hash is <paramref name="hash"/>
    /// (<c>h1</c> in the low and <c>h2</c> in the high 32 bits): <c>(uint32)(h1 + probe * h2) mod bitCount</c>, the
    /// modulo taken in 64 bits through <see cref="Hashing.ProbeBit"/>.
    /// </summary>
    /// <param name="hash">The packed hash halves from <see cref="GetHash"/>.</param>
    /// <param name="probe">The zero-based probe index.</param>
    /// <param name="bitCount">The number of bits in the filter; positive, and may exceed 2^32.</param>
    /// <returns>A bit index from 0 to <paramref name="bitCount"/> - 1.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong GetProbeBit(ulong hash, int probe, ulong bitCount) =>
        Hashing.ProbeBit((uint)hash, (uint)(hash >> 32), (uint)probe, bitCount);

    /// <summary>Gets the bloom hash of <paramref name="key"/> packed as <c>h2 &lt;&lt; 32 | h1</c>.</summary>
    /// <param name="key">The key or prefix bytes.</param>
    /// <returns>The packed hash halves.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong GetHash(ReadOnlySpan<byte> key)
    {
        Hashing.BloomHash(key, out uint h1, out uint h2);
        return ((ulong)h2 << 32) | h1;
    }

    /// <summary>Returns whether all <paramref name="probeCount"/> probed bits of <paramref name="hash"/> are set.</summary>
    /// <param name="bits">The bit array; at least one byte.</param>
    /// <param name="hash">The packed key hash.</param>
    /// <param name="probeCount">The number of probes.</param>
    /// <returns><see langword="true"/> when every probed bit is set.</returns>
    internal static bool AllBitsSet(ReadOnlySpan<byte> bits, ulong hash, int probeCount)
    {
        ulong bitCount = (ulong)bits.Length * 8;
        for (int probe = 0; probe < probeCount; probe++)
        {
            ulong bit = GetProbeBit(hash, probe, bitCount);
            if ((bits[(int)(bit >> 3)] & (1 << (int)(bit & 7))) == 0)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Sets all <paramref name="probeCount"/> probed bits of <paramref name="hash"/>.</summary>
    /// <param name="bits">The bit array; at least one byte.</param>
    /// <param name="hash">The packed key hash.</param>
    /// <param name="probeCount">The number of probes.</param>
    internal static void SetBits(Span<byte> bits, ulong hash, int probeCount)
    {
        ulong bitCount = (ulong)bits.Length * 8;
        for (int probe = 0; probe < probeCount; probe++)
        {
            ulong bit = GetProbeBit(hash, probe, bitCount);
            bits[(int)(bit >> 3)] |= (byte)(1 << (int)(bit & 7));
        }
    }

    private static void ValidateBitsPerKey(int bitsPerKey)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(bitsPerKey, MinBitsPerKey);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(bitsPerKey, MaxBitsPerKey);
    }
}
