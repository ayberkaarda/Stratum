namespace Stratum.Engine.SSTable.Compression;

/// <summary>The outcome of decoding the stored bytes of a compressed data block (FORMAT.md 8.3).</summary>
internal enum BlockDecodeStatus
{
    /// <summary>The block decoded to exactly the declared number of bytes.</summary>
    Success,

    /// <summary>The <c>varint32</c> uncompressed-size prefix is truncated, too long or overflows.</summary>
    MalformedSizePrefix,

    /// <summary>The declared uncompressed size exceeds the data block limit of 8 MiB.</summary>
    SizeExceedsLimit,

    /// <summary>The compressed stream is invalid, truncated or followed by trailing bytes.</summary>
    CodecError,

    /// <summary>The stream decoded to fewer or more bytes than declared.</summary>
    LengthMismatch,
}
