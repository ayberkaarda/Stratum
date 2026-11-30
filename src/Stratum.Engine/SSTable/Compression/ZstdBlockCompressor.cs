using System.Buffers;
using System.IO.Compression;

namespace Stratum.Engine.SSTable.Compression;

/// <summary>
/// One Zstandard frame (RFC 8878) per block at a configured level. Thread-safe: each thread reuses its own runtime
/// encoder (per level) and decoder, reset at the start of every block.
/// </summary>
internal sealed class ZstdBlockCompressor : BlockCompressorBase
{
    /// <summary>
    /// The window of frames written and accepted: 2^23 bytes covers the largest data block, and the decoder refuses
    /// frames that would need a larger window, which bounds its memory.
    /// </summary>
    internal const int WindowLog2 = 23;

    [ThreadStatic]
    private static ZstandardEncoder? _encoder;

    [ThreadStatic]
    private static int _encoderLevel;

    [ThreadStatic]
    private static ZstandardDecoder? _decoder;

    /// <summary>Initializes a new instance of the <see cref="ZstdBlockCompressor"/> class.</summary>
    /// <param name="level">The compression level, within the runtime codec's quality bounds.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="level"/> is out of range.</exception>
    public ZstdBlockCompressor(int level)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(level, ZstandardCompressionOptions.MinQuality);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(level, ZstandardCompressionOptions.MaxQuality);
        Level = level;
    }

    /// <summary>Gets the compression level.</summary>
    public int Level { get; }

    /// <inheritdoc/>
    public override BlockCompression Type => BlockCompression.Zstd;

    /// <inheritdoc/>
    protected override OperationStatus Compress(
        ReadOnlySpan<byte> source, Span<byte> destination, out int consumed, out int written, bool reset)
    {
        ZstandardEncoder? encoder = _encoder;
        if (encoder is null || _encoderLevel != Level)
        {
            encoder?.Dispose();
            encoder = new ZstandardEncoder(Level, WindowLog2);
            _encoder = encoder;
            _encoderLevel = Level;
        }

        if (reset)
        {
            encoder.Reset();
            encoder.SetSourceLength(source.Length);
        }

        return encoder.Compress(source, destination, out consumed, out written, isFinalBlock: true);
    }

    /// <inheritdoc/>
    protected override OperationStatus Decompress(
        ReadOnlySpan<byte> source, Span<byte> destination, out int consumed, out int written, bool reset)
    {
        ZstandardDecoder decoder = _decoder ??= new ZstandardDecoder(new ZstandardDecompressionOptions { MaxWindowLog2 = WindowLog2 });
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
