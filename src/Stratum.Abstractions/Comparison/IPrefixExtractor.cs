namespace Stratum;

/// <summary>
/// Maps user keys to prefixes for prefix blooms and prefix-mode iteration.
/// </summary>
/// <remarks>
/// Implementations must be deterministic, thread-safe and nonblocking, must return the same bytes for the lifetime
/// of a <see cref="Name"/>, and must declare membership consistent with the comparer ordering so that every prefix
/// covers one contiguous key range. Keys outside the domain remain valid database keys but never enter the prefix
/// bloom or match prefix mode.
/// </remarks>
public interface IPrefixExtractor
{
    /// <summary>
    /// Gets the stable identity of this extraction: a non-empty UTF-8 string of at most 255 bytes.
    /// </summary>
    string Name { get; }

    /// <summary>
    /// Returns whether <paramref name="key"/> has a prefix under this extractor.
    /// </summary>
    /// <param name="key">The user key.</param>
    /// <returns><see langword="true"/> when the key is in the extractor's domain.</returns>
    bool InDomain(ReadOnlySpan<byte> key);

    /// <summary>
    /// Returns the prefix of an in-domain key.
    /// </summary>
    /// <param name="key">A key for which <see cref="InDomain"/> returns <see langword="true"/>.</param>
    /// <returns>A span that aliases only <paramref name="key"/>.</returns>
    ReadOnlySpan<byte> ExtractPrefix(ReadOnlySpan<byte> key);

    /// <summary>
    /// Returns the key range that exactly encloses all keys whose prefix is <paramref name="prefix"/>.
    /// </summary>
    /// <param name="prefix">An extracted prefix.</param>
    /// <returns>Bounds made of owned bytes.</returns>
    PrefixBounds GetBounds(ReadOnlySpan<byte> prefix);
}
