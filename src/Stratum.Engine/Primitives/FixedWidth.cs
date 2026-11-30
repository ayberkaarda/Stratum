using System.Buffers;
using System.Buffers.Binary;

namespace Stratum.Engine.Primitives;

/// <summary>
/// Little-endian <c>fixed16</c>, <c>fixed32</c> and <c>fixed64</c> codecs (FORMAT.md 1.1). Fields are unaligned.
/// </summary>
internal static class FixedWidth
{
    /// <summary>The width of a <c>fixed16</c>.</summary>
    public const int Size16 = sizeof(ushort);

    /// <summary>The width of a <c>fixed32</c>.</summary>
    public const int Size32 = sizeof(uint);

    /// <summary>The width of a <c>fixed64</c>.</summary>
    public const int Size64 = sizeof(ulong);

    /// <summary>Writes a <c>fixed16</c> at the start of <paramref name="destination"/>.</summary>
    /// <param name="destination">The buffer; at least <see cref="Size16"/> bytes.</param>
    /// <param name="value">The value.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="destination"/> is too short.</exception>
    public static void WriteUInt16(Span<byte> destination, ushort value) =>
        BinaryPrimitives.WriteUInt16LittleEndian(destination, value);

    /// <summary>Writes a <c>fixed32</c> at the start of <paramref name="destination"/>.</summary>
    /// <param name="destination">The buffer; at least <see cref="Size32"/> bytes.</param>
    /// <param name="value">The value.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="destination"/> is too short.</exception>
    public static void WriteUInt32(Span<byte> destination, uint value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(destination, value);

    /// <summary>Writes a <c>fixed64</c> at the start of <paramref name="destination"/>.</summary>
    /// <param name="destination">The buffer; at least <see cref="Size64"/> bytes.</param>
    /// <param name="value">The value.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="destination"/> is too short.</exception>
    public static void WriteUInt64(Span<byte> destination, ulong value) =>
        BinaryPrimitives.WriteUInt64LittleEndian(destination, value);

    /// <summary>Appends a <c>fixed16</c>.</summary>
    /// <param name="writer">The writer.</param>
    /// <param name="value">The value.</param>
    /// <exception cref="ArgumentNullException"><paramref name="writer"/> is <see langword="null"/>.</exception>
    public static void WriteUInt16(IBufferWriter<byte> writer, ushort value)
    {
        ArgumentNullException.ThrowIfNull(writer);
        BinaryPrimitives.WriteUInt16LittleEndian(writer.GetSpan(Size16), value);
        writer.Advance(Size16);
    }

    /// <summary>Appends a <c>fixed32</c>.</summary>
    /// <param name="writer">The writer.</param>
    /// <param name="value">The value.</param>
    /// <exception cref="ArgumentNullException"><paramref name="writer"/> is <see langword="null"/>.</exception>
    public static void WriteUInt32(IBufferWriter<byte> writer, uint value)
    {
        ArgumentNullException.ThrowIfNull(writer);
        BinaryPrimitives.WriteUInt32LittleEndian(writer.GetSpan(Size32), value);
        writer.Advance(Size32);
    }

    /// <summary>Appends a <c>fixed64</c>.</summary>
    /// <param name="writer">The writer.</param>
    /// <param name="value">The value.</param>
    /// <exception cref="ArgumentNullException"><paramref name="writer"/> is <see langword="null"/>.</exception>
    public static void WriteUInt64(IBufferWriter<byte> writer, ulong value)
    {
        ArgumentNullException.ThrowIfNull(writer);
        BinaryPrimitives.WriteUInt64LittleEndian(writer.GetSpan(Size64), value);
        writer.Advance(Size64);
    }

    /// <summary>Reads a <c>fixed16</c> from the start of <paramref name="source"/>.</summary>
    /// <param name="source">The buffer; at least <see cref="Size16"/> bytes.</param>
    /// <returns>The value.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="source"/> is too short.</exception>
    public static ushort ReadUInt16(ReadOnlySpan<byte> source) => BinaryPrimitives.ReadUInt16LittleEndian(source);

    /// <summary>Reads a <c>fixed32</c> from the start of <paramref name="source"/>.</summary>
    /// <param name="source">The buffer; at least <see cref="Size32"/> bytes.</param>
    /// <returns>The value.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="source"/> is too short.</exception>
    public static uint ReadUInt32(ReadOnlySpan<byte> source) => BinaryPrimitives.ReadUInt32LittleEndian(source);

    /// <summary>Reads a <c>fixed64</c> from the start of <paramref name="source"/>.</summary>
    /// <param name="source">The buffer; at least <see cref="Size64"/> bytes.</param>
    /// <returns>The value.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="source"/> is too short.</exception>
    public static ulong ReadUInt64(ReadOnlySpan<byte> source) => BinaryPrimitives.ReadUInt64LittleEndian(source);

    /// <summary>Reads a <c>fixed16</c> at <paramref name="offset"/> and advances the offset past it.</summary>
    /// <param name="source">The buffer.</param>
    /// <param name="offset">The field position; advanced on success and unchanged on failure.</param>
    /// <returns>The value.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="offset"/> lies outside
    /// <paramref name="source"/>.</exception>
    /// <exception cref="StratumCorruptionException">The field runs past the end of the buffer.</exception>
    public static ushort ReadUInt16(ReadOnlySpan<byte> source, ref int offset)
    {
        ushort value = BinaryPrimitives.ReadUInt16LittleEndian(Field(source, offset, Size16, "fixed16"));
        offset += Size16;
        return value;
    }

    /// <summary>Reads a <c>fixed32</c> at <paramref name="offset"/> and advances the offset past it.</summary>
    /// <param name="source">The buffer.</param>
    /// <param name="offset">The field position; advanced on success and unchanged on failure.</param>
    /// <returns>The value.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="offset"/> lies outside
    /// <paramref name="source"/>.</exception>
    /// <exception cref="StratumCorruptionException">The field runs past the end of the buffer.</exception>
    public static uint ReadUInt32(ReadOnlySpan<byte> source, ref int offset)
    {
        uint value = BinaryPrimitives.ReadUInt32LittleEndian(Field(source, offset, Size32, "fixed32"));
        offset += Size32;
        return value;
    }

    /// <summary>Reads a <c>fixed64</c> at <paramref name="offset"/> and advances the offset past it.</summary>
    /// <param name="source">The buffer.</param>
    /// <param name="offset">The field position; advanced on success and unchanged on failure.</param>
    /// <returns>The value.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="offset"/> lies outside
    /// <paramref name="source"/>.</exception>
    /// <exception cref="StratumCorruptionException">The field runs past the end of the buffer.</exception>
    public static ulong ReadUInt64(ReadOnlySpan<byte> source, ref int offset)
    {
        ulong value = BinaryPrimitives.ReadUInt64LittleEndian(Field(source, offset, Size64, "fixed64"));
        offset += Size64;
        return value;
    }

    private static ReadOnlySpan<byte> Field(ReadOnlySpan<byte> source, int offset, int width, string kind)
    {
        if ((uint)offset > (uint)source.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(offset), offset, "The offset lies outside the buffer.");
        }

        if (source.Length - offset < width)
        {
            throw new StratumCorruptionException(
                $"Truncated {kind} at buffer offset {offset}: {source.Length - offset} of {width} byte(s) present.");
        }

        return source.Slice(offset, width);
    }
}
