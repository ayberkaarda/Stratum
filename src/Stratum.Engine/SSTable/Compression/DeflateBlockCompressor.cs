using System.Buffers;
using System.IO.Compression;

namespace Stratum.Engine.SSTable.Compression;

/// <summary>
/// Raw DEFLATE (RFC 1951, no zlib or gzip wrapper) at the fastest level. Thread-safe: each thread reuses its own
/// runtime encoder and decoder, reset at the start of every block.
/// </summary>
internal sealed class DeflateBlockCompressor : BlockCompressorBase
{
    /// <summary>The zlib level that <see cref="CompressionLevel.Fastest"/> selects.</summary>
    internal const int FastestQuality = 1;

    [ThreadStatic]
    private static DeflateEncoder? _encoder;

    [ThreadStatic]
    private static DeflateDecoder? _decoder;

    private DeflateBlockCompressor()
    {
    }

    /// <summary>Gets the shared instance.</summary>
    public static DeflateBlockCompressor Instance { get; } = new();

    /// <inheritdoc/>
    public override BlockCompression Type => BlockCompression.Deflate;

    /// <inheritdoc/>
    protected override OperationStatus Compress(
        ReadOnlySpan<byte> source, Span<byte> destination, out int consumed, out int written, bool reset)
    {
        DeflateEncoder encoder = _encoder ??= new DeflateEncoder(FastestQuality);
        if (reset)
        {
            encoder.Reset();
        }

        return encoder.Compress(source, destination, out consumed, out written, isFinalBlock: true);
    }

    /// <inheritdoc/>
    protected override OperationStatus Decompress(
        ReadOnlySpan<byte> source, Span<byte> destination, out int consumed, out int written, bool reset)
    {
        DeflateDecoder decoder = _decoder ??= new DeflateDecoder();
        if (reset)
        {
            decoder.Reset();
        }

        return decoder.Decompress(source, destination, out consumed, out written);
    }

    /// <inheritdoc/>
    protected override void DiscardEncoder()
    {
        _encoder?.Dispose();
        _encoder = null;
    }

    /// <inheritdoc/>
    protected override void DiscardDecoder()
    {
        _decoder?.Dispose();
        _decoder = null;
    }
}
