using System.Buffers;

namespace Stratum;

/// <summary>
/// Total ordering of user keys, together with the separator and successor functions used to shorten index keys.
/// </summary>
/// <remarks>
/// Implementations must be deterministic, thread-safe and nonblocking. They must equate two keys only when their
/// bytes are equal, because filters hash raw key bytes. <see cref="Name"/> is persisted and must change whenever
/// the ordering changes; opening a database with a different comparer name always fails.
/// </remarks>
public interface IKeyComparer
{
    /// <summary>
    /// Gets the stable identity of this ordering: a non-empty UTF-8 string of at most 255 bytes.
    /// </summary>
    string Name { get; }

    /// <summary>
    /// Compares two user keys.
    /// </summary>
    /// <param name="left">The first key.</param>
    /// <param name="right">The second key.</param>
    /// <returns>A negative value when <paramref name="left"/> orders first, zero when the keys are byte-identical,
    /// and a positive value when <paramref name="right"/> orders first.</returns>
    int Compare(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right);

    /// <summary>
    /// Writes a key <c>s</c> with <c>start &lt;= s &lt; limit</c>, preferably shorter than <paramref name="start"/>.
    /// </summary>
    /// <param name="start">The lower key; callers guarantee <c>start &lt; limit</c>.</param>
    /// <param name="limit">The upper key.</param>
    /// <param name="destination">The writer that receives the separator. Writing <paramref name="start"/> unchanged is valid.</param>
    void FindShortestSeparator(ReadOnlySpan<byte> start, ReadOnlySpan<byte> limit, IBufferWriter<byte> destination);

    /// <summary>
    /// Writes a key greater than or equal to <paramref name="key"/>, preferably shorter.
    /// </summary>
    /// <param name="key">The key to succeed.</param>
    /// <param name="destination">The writer that receives the successor. Writing <paramref name="key"/> unchanged is valid.</param>
    void FindShortSuccessor(ReadOnlySpan<byte> key, IBufferWriter<byte> destination);
}
