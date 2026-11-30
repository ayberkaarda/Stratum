namespace Stratum;

/// <summary>
/// Block codec identifiers. The numeric values are persisted in every table block trailer and form a closed set.
/// </summary>
public enum BlockCompression : byte
{
    /// <summary>The block is stored uncompressed.</summary>
    None = 0,

    /// <summary>The block is compressed with Deflate at the fastest level.</summary>
    Deflate = 1,

    /// <summary>The block is compressed with the runtime Zstandard codec at the configured level.</summary>
    Zstd = 2,
}
