namespace Stratum.Engine.SSTable.Compression;

/// <summary>
/// A data block codec (FORMAT.md 8.3): Deflate (raw RFC 1951 at the fastest level) or Zstd (one frame at the
/// configured level). Implementations are thread-safe and keep no state between calls.
/// </summary>
internal interface IBlockCompressor
{
    /// <summary>Gets the compression type written into the block trailer.</summary>
    BlockCompression Type { get; }

    /// <summary>
    /// Writes <c>varint32(contents.Length) || compressed payload</c>. Returns <see langword="false"/> (destination
    /// contents unspecified) when the codec fails, the output does not fit, or the 12.5 percent rule rejects it.
    /// Never throws for data.
    /// </summary>
    /// <param name="contents">The uncompressed block contents.</param>
    /// <param name="destination">The buffer that receives the stored bytes.</param>
    /// <param name="storedLength">The stored length on success; otherwise 0.</param>
    /// <returns><see langword="true"/> when the block should be stored compressed.</returns>
    bool TryCompress(ReadOnlySpan<byte> contents, Span<byte> destination, out int storedLength);

    /// <summary>
    /// Decodes <paramref name="payload"/>, the stored bytes after the <c>varint32</c> prefix. Succeeds only when
    /// exactly <c>destination.Length</c> bytes result and the stream ends exactly at the end of the payload.
    /// </summary>
    /// <param name="payload">The compressed stream.</param>
    /// <param name="destination">A buffer of exactly the declared uncompressed size.</param>
    /// <returns>The decode outcome; never throws for data.</returns>
    BlockDecodeStatus TryDecompress(ReadOnlySpan<byte> payload, Span<byte> destination);
}
