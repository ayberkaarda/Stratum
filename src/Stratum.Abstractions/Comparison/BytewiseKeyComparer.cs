using System.Buffers;

namespace Stratum;

/// <summary>
/// The default comparer: unsigned lexicographic byte order, named <c>stratum.bytewise</c>.
/// </summary>
public sealed class BytewiseKeyComparer : IKeyComparer
{
    /// <summary>The persisted name of the bytewise ordering.</summary>
    internal const string ComparerName = "stratum.bytewise";

    private BytewiseKeyComparer()
    {
    }

    /// <summary>Gets the shared instance.</summary>
    public static BytewiseKeyComparer Instance { get; } = new();

    /// <summary>Gets the persisted name, <c>stratum.bytewise</c>.</summary>
    public string Name => ComparerName;

    /// <summary>
    /// Compares two keys as unsigned byte sequences; a proper prefix orders before every longer key it prefixes.
    /// </summary>
    /// <param name="left">The first key.</param>
    /// <param name="right">The second key.</param>
    /// <returns>A negative value, zero or a positive value as <paramref name="left"/> orders before, equal to or
    /// after <paramref name="right"/>.</returns>
    public int Compare(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right) => left.SequenceCompareTo(right);

    /// <summary>
    /// Writes <c>start[0..d) || (start[d] + 1)</c>, where <c>d</c> is the common prefix length, when
    /// <c>d &lt; min(len(start), len(limit))</c>, <c>start[d] &lt; 0xFF</c> and <c>start[d] + 1 &lt; limit[d]</c>;
    /// otherwise writes <paramref name="start"/> unchanged.
    /// </summary>
    /// <param name="start">The lower key.</param>
    /// <param name="limit">The upper key.</param>
    /// <param name="destination">The writer that receives the separator.</param>
    /// <exception cref="ArgumentNullException"><paramref name="destination"/> is <see langword="null"/>.</exception>
    public void FindShortestSeparator(ReadOnlySpan<byte> start, ReadOnlySpan<byte> limit, IBufferWriter<byte> destination)
    {
        ArgumentNullException.ThrowIfNull(destination);

        int common = start.CommonPrefixLength(limit);
        if (common < Math.Min(start.Length, limit.Length))
        {
            byte next = start[common];
            if (next < byte.MaxValue && next + 1 < limit[common])
            {
                WritePrefixWithIncrement(start, common, destination);
                return;
            }
        }

        destination.Write(start);
    }

    /// <summary>
    /// Writes <c>key[0..j) || (key[j] + 1)</c> for the first index <c>j</c> with <c>key[j] != 0xFF</c>; when every
    /// byte is <c>0xFF</c>, writes <paramref name="key"/> unchanged.
    /// </summary>
    /// <param name="key">The key to succeed.</param>
    /// <param name="destination">The writer that receives the successor.</param>
    /// <exception cref="ArgumentNullException"><paramref name="destination"/> is <see langword="null"/>.</exception>
    public void FindShortSuccessor(ReadOnlySpan<byte> key, IBufferWriter<byte> destination)
    {
        ArgumentNullException.ThrowIfNull(destination);

        int index = key.IndexOfAnyExcept(byte.MaxValue);
        if (index >= 0)
        {
            WritePrefixWithIncrement(key, index, destination);
            return;
        }

        destination.Write(key);
    }

    private static void WritePrefixWithIncrement(ReadOnlySpan<byte> source, int index, IBufferWriter<byte> destination)
    {
        int length = index + 1;
        Span<byte> target = destination.GetSpan(length);
        source[..index].CopyTo(target);
        target[index] = (byte)(source[index] + 1);
        destination.Advance(length);
    }
}
