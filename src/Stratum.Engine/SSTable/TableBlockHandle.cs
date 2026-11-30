using System.Buffers;
using Stratum.Engine.Primitives;

namespace Stratum.Engine.SSTable;

/// <summary>
/// Locates the stored bytes of a table block, excluding its trailer (FORMAT.md 8.2).
/// </summary>
/// <param name="Offset">The file offset of the first stored byte.</param>
/// <param name="Size">The number of stored bytes, trailer not included.</param>
internal readonly record struct TableBlockHandle(ulong Offset, ulong Size)
{
    /// <summary>The longest encoding of a handle: two <c>varint64</c> values.</summary>
    public const int MaxEncodedLength = 2 * Varint.MaxLength64;

    /// <summary>Gets the minimal encoded length of this handle.</summary>
    public int EncodedLength => Varint.GetLength(Offset) + Varint.GetLength(Size);

    /// <summary>Writes the handle as <c>varint64 offset || varint64 size</c>.</summary>
    /// <param name="destination">The buffer that receives the encoding.</param>
    /// <returns>The number of bytes written.</returns>
    /// <exception cref="ArgumentException"><paramref name="destination"/> is shorter than
    /// <see cref="EncodedLength"/>; nothing is written.</exception>
    public int Encode(Span<byte> destination)
    {
        if (destination.Length < EncodedLength)
        {
            throw new ArgumentException("The destination is too short for the block handle.", nameof(destination));
        }

        int written = Varint.Write(destination, Offset);
        return written + Varint.Write(destination[written..], Size);
    }

    /// <summary>Appends the handle encoding to <paramref name="writer"/>.</summary>
    /// <param name="writer">The writer that receives the encoding.</param>
    /// <exception cref="ArgumentNullException"><paramref name="writer"/> is <see langword="null"/>.</exception>
    public void Write(IBufferWriter<byte> writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.Advance(Encode(writer.GetSpan(MaxEncodedLength)));
    }

    /// <summary>
    /// Returns whether the block and its trailer end at or before <paramref name="footerOffset"/>, that is whether
    /// <c>offset + size + 5 &lt;= footerOffset</c> holds without overflow (FORMAT.md 8.2).
    /// </summary>
    /// <param name="footerOffset">The file offset of the footer: file length minus 52.</param>
    /// <returns><see langword="true"/> when the handle is valid for a file with that footer offset.</returns>
    public bool IsWithin(long footerOffset)
    {
        if (footerOffset < TableFormat.BlockTrailerSize)
        {
            return false;
        }

        ulong limit = (ulong)footerOffset - TableFormat.BlockTrailerSize;
        return Size <= limit && Offset <= limit - Size;
    }

    /// <summary>Decodes a handle at the start of <paramref name="source"/> without throwing.</summary>
    /// <param name="source">The bytes to decode.</param>
    /// <param name="handle">The decoded handle, or the default value on failure.</param>
    /// <param name="bytesConsumed">On success, the encoded length. On failure, the number of bytes examined
    /// through the offending byte.</param>
    /// <returns>The status of the first failing <c>varint64</c>, or <see cref="VarintStatus.Success"/>.</returns>
    public static VarintStatus TryDecode(ReadOnlySpan<byte> source, out TableBlockHandle handle, out int bytesConsumed)
    {
        VarintStatus status = Varint.TryRead(source, out ulong offset, out int offsetLength);
        if (status != VarintStatus.Success)
        {
            handle = default;
            bytesConsumed = offsetLength;
            return status;
        }

        status = Varint.TryRead(source[offsetLength..], out ulong size, out int sizeLength);
        bytesConsumed = offsetLength + sizeLength;
        handle = status == VarintStatus.Success ? new TableBlockHandle(offset, size) : default;
        return status;
    }

    /// <summary>Decodes a handle at <paramref name="offset"/> and advances the offset past it.</summary>
    /// <param name="source">The buffer that holds the encoding.</param>
    /// <param name="offset">The position of the encoding within <paramref name="source"/>; advanced on success and
    /// unchanged on failure.</param>
    /// <param name="fileName">The table file name relative to the database directory, used in errors.</param>
    /// <param name="sourceFileOffset">The file offset of <paramref name="source"/>[0], used in errors.</param>
    /// <returns>The decoded handle.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="offset"/> lies outside
    /// <paramref name="source"/>, or <paramref name="sourceFileOffset"/> is negative.</exception>
    /// <exception cref="StratumCorruptionException">The encoding is truncated, too long or out of range. The
    /// exception carries <paramref name="fileName"/> and the file offset of the encoding.</exception>
    public static TableBlockHandle Decode(ReadOnlySpan<byte> source, ref int offset, string fileName, long sourceFileOffset)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(sourceFileOffset);
        if ((uint)offset > (uint)source.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(offset), offset, "The offset lies outside the source.");
        }

        VarintStatus status = TryDecode(source[offset..], out TableBlockHandle handle, out int consumed);
        if (status != VarintStatus.Success)
        {
            throw new StratumCorruptionException(
                $"Malformed block handle: {Varint.Describe(status)}.",
                fileName,
                sourceFileOffset + offset);
        }

        offset += consumed;
        return handle;
    }
}
