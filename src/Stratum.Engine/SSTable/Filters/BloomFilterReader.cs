namespace Stratum.Engine.SSTable.Filters;

/// <summary>
/// Answers membership queries against one bloom filter block (FORMAT.md 8.8). Immutable and thread-safe. Does not own
/// the contents; the holder keeps them alive for the lifetime of the reader.
/// </summary>
internal sealed class BloomFilterReader
{
    private readonly ReadOnlyMemory<byte> _bits;

    private BloomFilterReader(ReadOnlyMemory<byte> bits, int probeCount)
    {
        _bits = bits;
        ProbeCount = probeCount;
    }

    /// <summary>Gets the number of bits <c>m = 8 * m_bytes</c>.</summary>
    public long BitCount => (long)_bits.Length * 8;

    /// <summary>Gets the probe count <c>k</c> as stored.</summary>
    public int ProbeCount { get; }

    /// <summary>Gets a value indicating whether the probe count is reserved (above 30): every query may match.</summary>
    public bool IsReserved => ProbeCount > BloomFilterPolicy.MaxProbes;

    /// <summary>Validates filter block contents and opens a reader over them.</summary>
    /// <param name="contents">The block contents: bit array followed by the probe-count byte.</param>
    /// <param name="reader">The reader when the result is <see cref="BloomFilterStatus.Valid"/>; otherwise null.</param>
    /// <returns>The validation outcome.</returns>
    public static BloomFilterStatus TryOpen(ReadOnlyMemory<byte> contents, out BloomFilterReader? reader)
    {
        reader = null;
        if (contents.Length - 1 < BloomFilterPolicy.MinBitArrayBytes)
        {
            return BloomFilterStatus.BitArrayTooShort;
        }

        int probeCount = contents.Span[^1];
        if (probeCount == 0)
        {
            return BloomFilterStatus.ZeroProbes;
        }

        reader = new BloomFilterReader(contents[..^1], probeCount);
        return BloomFilterStatus.Valid;
    }

    /// <summary>Returns whether <paramref name="key"/> may have been added. Never a false negative; no allocation.</summary>
    /// <param name="key">The user key or prefix.</param>
    /// <returns><see langword="false"/> only when the key was certainly not added.</returns>
    public bool MayContain(ReadOnlySpan<byte> key) =>
        IsReserved || BloomFilterPolicy.AllBitsSet(_bits.Span, BloomFilterPolicy.GetHash(key), ProbeCount);
}
