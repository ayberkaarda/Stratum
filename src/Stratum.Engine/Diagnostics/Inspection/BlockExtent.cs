using System.Buffers;
using System.IO.Hashing;
using Stratum.Engine.IO;
using Stratum.Engine.Primitives;
using Stratum.Engine.SSTable;

namespace Stratum.Engine.Diagnostics.Inspection;

/// <summary>Outcome of checking the stored extent of one block.</summary>
internal enum ExtentStatus
{
    /// <summary>The trailer checksum matches.</summary>
    Valid,

    /// <summary>The trailer records an unknown codec.</summary>
    UnknownCompression,

    /// <summary>The trailer checksum does not match.</summary>
    ChecksumMismatch,

    /// <summary>The stored size exceeds the limit of the block kind; nothing was read.</summary>
    SizeExceedsLimit,

    /// <summary>The extent is not inside the captured file before the footer; nothing was read.</summary>
    OutOfRange,

    /// <summary>The file ended before the end of the extent.</summary>
    ShortRead,
}

/// <summary>Result of <see cref="BlockExtent.Check"/>.</summary>
/// <param name="Status">The outcome.</param>
/// <param name="CompressionByte">The trailer type byte, or 0 when the trailer was not read.</param>
/// <param name="UncompressedLength">The contents size: the stored size for an uncompressed block, the size prefix of
/// a compressed block when it parses, otherwise -1.</param>
/// <param name="ContentHash">XxHash3-64 of the stored bytes and trailer (the same fingerprint TableReader records for the
/// metadata it decodes at open), or 0 when they were not fully read.</param>
internal readonly record struct ExtentCheck(ExtentStatus Status, byte CompressionByte, long UncompressedLength, ulong ContentHash);

/// <summary>
/// Checks block extents with bounded memory: the per-kind size limit is enforced before any read, and the stored
/// bytes are hashed in chunks of at most <see cref="ChunkSize"/> bytes.
/// </summary>
internal static class BlockExtent
{
    /// <summary>The largest read issued by <see cref="Check"/>.</summary>
    public const int ChunkSize = 64 * 1024;

    /// <summary>Gets the stored-size limit of a block kind (FORMAT 8.3).</summary>
    /// <param name="kind">The block kind.</param>
    /// <returns>The limit in bytes.</returns>
    public static int LimitFor(BlockKind kind) => kind switch
    {
        BlockKind.Data => TableFormat.MaxDataBlockContents,
        BlockKind.KeyFilter or BlockKind.PrefixFilter => TableFormat.MaxFilterBlockContents,
        _ => TableFormat.MaxMetaBlockContents,
    };

    /// <summary>Checks one extent. Never throws for bad bytes; I/O errors propagate.</summary>
    /// <param name="file">The table file.</param>
    /// <param name="footerOffset">The footer offset of the captured file length.</param>
    /// <param name="handle">The block handle.</param>
    /// <param name="kind">The block kind, which selects the size limit.</param>
    /// <returns>The check result.</returns>
    public static ExtentCheck Check(IRandomAccessFile file, long footerOffset, TableBlockHandle handle, BlockKind kind)
    {
        if (!handle.IsWithin(footerOffset))
        {
            return new(ExtentStatus.OutOfRange, 0, -1, 0);
        }

        if (handle.Size > (ulong)LimitFor(kind))
        {
            return new(ExtentStatus.SizeExceedsLimit, 0, -1, 0);
        }

        byte[] chunk = ArrayPool<byte>.Shared.Rent(ChunkSize);
        try
        {
            var checksum = new XxHash3(0);
            var content = new XxHash3(0);
            Span<byte> head = stackalloc byte[Varint.MaxLength32];
            int headLength = 0;
            long remaining = (long)handle.Size;
            long offset = (long)handle.Offset;
            while (remaining > 0)
            {
                Span<byte> part = chunk.AsSpan(0, (int)Math.Min(remaining, ChunkSize));
                if (!ReadFully(file, part, offset))
                {
                    return new(ExtentStatus.ShortRead, 0, -1, 0);
                }

                if (headLength < head.Length)
                {
                    int take = Math.Min(head.Length - headLength, part.Length);
                    part[..take].CopyTo(head[headLength..]);
                    headLength += take;
                }

                checksum.Append(part);
                content.Append(part);
                offset += part.Length;
                remaining -= part.Length;
            }

            Span<byte> trailer = stackalloc byte[TableFormat.BlockTrailerSize];
            if (!ReadFully(file, trailer, offset))
            {
                return new(ExtentStatus.ShortRead, 0, -1, 0);
            }

            content.Append(trailer);
            byte type = trailer[0];
            long length = type == (byte)BlockCompression.None ? (long)handle.Size : -1;
            if (type is (byte)BlockCompression.Deflate or (byte)BlockCompression.Zstd
                && Varint.TryRead(head[..headLength], out uint declared, out _) == VarintStatus.Success)
            {
                length = declared;
            }

            ExtentStatus status;
            if (type > (byte)BlockCompression.Zstd)
            {
                status = ExtentStatus.UnknownCompression;
            }
            else
            {
                checksum.Append(trailer[..1]);
                uint expected = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(trailer[1..]);
                status = (uint)checksum.GetCurrentHashAsUInt64() == expected ? ExtentStatus.Valid : ExtentStatus.ChecksumMismatch;
            }

            return new(status, type, length, content.GetCurrentHashAsUInt64());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
    }

    /// <summary>Reads exactly <paramref name="destination"/> unless the file ends first.</summary>
    /// <param name="file">The file.</param>
    /// <param name="destination">The bytes to fill.</param>
    /// <param name="offset">The file offset.</param>
    /// <returns><see langword="false"/> when the file ended first.</returns>
    public static bool ReadFully(IRandomAccessFile file, Span<byte> destination, long offset)
    {
        while (!destination.IsEmpty)
        {
            int read = file.Read(destination, offset);
            if (read <= 0)
            {
                return false;
            }

            destination = destination[read..];
            offset += read;
        }

        return true;
    }
}
