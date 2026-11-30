using Stratum.Engine.Primitives;

namespace Stratum.Engine.SSTable.Compression;

/// <summary>Codec selection and the codec-independent rules of compressed data blocks (FORMAT.md 8.3).</summary>
internal static class BlockCompressors
{
    private static readonly ZstdBlockCompressor ZstdReader = new(1);

    /// <summary>Gets the compressor a table builder uses for data blocks.</summary>
    /// <param name="compression">The configured compression.</param>
    /// <param name="zstdLevel">The Zstd level; validated only for <see cref="BlockCompression.Zstd"/>.</param>
    /// <returns>The compressor, or <see langword="null"/> for <see cref="BlockCompression.None"/>.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The compression or the Zstd level is out of range.</exception>
    public static IBlockCompressor? ForWriting(BlockCompression compression, int zstdLevel) => compression switch
    {
        BlockCompression.None => null,
        BlockCompression.Deflate => DeflateBlockCompressor.Instance,
        BlockCompression.Zstd => new ZstdBlockCompressor(zstdLevel),
        _ => throw new ArgumentOutOfRangeException(nameof(compression), compression, "Unknown block compression."),
    };

    /// <summary>Gets the compressor that decodes blocks of a compressed trailer type.</summary>
    /// <param name="compression"><see cref="BlockCompression.Deflate"/> or <see cref="BlockCompression.Zstd"/>.</param>
    /// <returns>A shared compressor.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The type is not a compressed type.</exception>
    public static IBlockCompressor ForReading(BlockCompression compression) => compression switch
    {
        BlockCompression.Deflate => DeflateBlockCompressor.Instance,
        BlockCompression.Zstd => ZstdReader,
        _ => throw new ArgumentOutOfRangeException(nameof(compression), compression, "Not a compressed block type."),
    };

    /// <summary>Gets the informational compressor name recorded in the table properties.</summary>
    /// <param name="compression">The compression.</param>
    /// <returns><c>none</c>, <c>deflate</c> or <c>zstd</c>.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The compression is unknown.</exception>
    public static string GetName(BlockCompression compression) => compression switch
    {
        BlockCompression.None => "none",
        BlockCompression.Deflate => "deflate",
        BlockCompression.Zstd => "zstd",
        _ => throw new ArgumentOutOfRangeException(nameof(compression), compression, "Unknown block compression."),
    };

    /// <summary>
    /// Gets the largest stored length (prefix included) the 12.5 percent rule accepts:
    /// <c>raw - (raw &gt;&gt; 3) - 1</c>. A result of 0 or less means the block is never compressed.
    /// </summary>
    /// <param name="contentsLength">The uncompressed length; not negative.</param>
    /// <returns>The largest accepted stored length.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="contentsLength"/> is negative.</exception>
    public static int GetMaxStoredLength(int contentsLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(contentsLength);
        return contentsLength - (contentsLength >> 3) - 1;
    }

    /// <summary>Applies the 12.5 percent rule: <c>stored &lt; raw - (raw &gt;&gt; 3)</c>.</summary>
    /// <param name="contentsLength">The uncompressed length; not negative.</param>
    /// <param name="storedLength">The compressed stored length, prefix included; not negative.</param>
    /// <returns><see langword="true"/> when the block should be stored compressed.</returns>
    /// <exception cref="ArgumentOutOfRangeException">A length is negative.</exception>
    public static bool IsWorthStoring(int contentsLength, int storedLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(contentsLength);
        ArgumentOutOfRangeException.ThrowIfNegative(storedLength);
        return storedLength < contentsLength - (contentsLength >> 3);
    }

    /// <summary>Reads the <c>varint32</c> uncompressed-size prefix of compressed stored bytes.</summary>
    /// <param name="stored">The stored bytes of a Deflate or Zstd block.</param>
    /// <param name="uncompressedLength">The declared size on success; otherwise 0.</param>
    /// <param name="prefixLength">The prefix length on success; otherwise 0.</param>
    /// <returns><see cref="BlockDecodeStatus.Success"/>, <see cref="BlockDecodeStatus.MalformedSizePrefix"/> or
    /// <see cref="BlockDecodeStatus.SizeExceedsLimit"/> (above 8 MiB).</returns>
    public static BlockDecodeStatus TryReadUncompressedLength(
        ReadOnlySpan<byte> stored, out int uncompressedLength, out int prefixLength)
    {
        uncompressedLength = 0;
        prefixLength = 0;
        if (Varint.TryRead(stored, out uint value, out int consumed) != VarintStatus.Success)
        {
            return BlockDecodeStatus.MalformedSizePrefix;
        }

        if (value > TableFormat.MaxDataBlockContents)
        {
            return BlockDecodeStatus.SizeExceedsLimit;
        }

        uncompressedLength = (int)value;
        prefixLength = consumed;
        return BlockDecodeStatus.Success;
    }
}
