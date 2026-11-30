namespace Stratum;

/// <summary>
/// The contiguous key range that holds every key with a given prefix.
/// </summary>
/// <param name="LowerInclusive">The smallest key of the range.</param>
/// <param name="UpperExclusive">The first key after the range, or <see langword="null"/> when the range is unbounded above.</param>
public sealed record PrefixBounds(ReadOnlyMemory<byte> LowerInclusive, ReadOnlyMemory<byte>? UpperExclusive);
