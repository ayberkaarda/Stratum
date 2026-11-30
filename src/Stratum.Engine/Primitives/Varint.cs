using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Stratum.Engine.Primitives;

/// <summary>
/// The outcome of decoding a variable-width integer or a length-prefixed slice.
/// </summary>
internal enum VarintStatus
{
    /// <summary>The value was decoded.</summary>
    Success,

    /// <summary>The encoding runs past the end of the buffer.</summary>
    Truncated,

    /// <summary>The encoding is longer than the maximum length of its type.</summary>
    TooLong,

    /// <summary>The final permitted byte carries bits beyond the range of the type.</summary>
    Overflow,

    /// <summary>A slice length exceeds the limit supplied by the caller.</summary>
    LengthOutOfRange,
}

/// <summary>
/// Unsigned LEB128 codecs for <c>varint32</c> and <c>varint64</c> and for length-prefixed slices (FORMAT.md 1.2, 1.3).
/// </summary>
/// <remarks>
/// Writers always emit the minimal encoding. Readers accept non-minimal encodings that stay within the maximum length
/// and range of the type, and reject everything else as corruption.
/// </remarks>
internal static class Varint
{
    /// <summary>The maximum encoded length of a <c>varint32</c>.</summary>
    public const int MaxLength32 = 5;

    /// <summary>The maximum encoded length of a <c>varint64</c>.</summary>
    public const int MaxLength64 = 10;

    /// <summary>The largest value the fifth byte of a <c>varint32</c> may hold.</summary>
    private const byte MaxFinalByte32 = 0x0F;

    /// <summary>The largest value the tenth byte of a <c>varint64</c> may hold.</summary>
    private const byte MaxFinalByte64 = 0x01;

    private const byte ContinuationBit = 0x80;

    /// <summary>Gets the minimal encoded length of <paramref name="value"/>.</summary>
    /// <param name="value">The value to measure.</param>
    /// <returns>A length from 1 to <see cref="MaxLength32"/>.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int GetLength(uint value) => (BitOperations.Log2(value) / 7) + 1;

    /// <summary>Gets the minimal encoded length of <paramref name="value"/>.</summary>
    /// <param name="value">The value to measure.</param>
    /// <returns>A length from 1 to <see cref="MaxLength64"/>.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int GetLength(ulong value) => (BitOperations.Log2(value) / 7) + 1;

    /// <summary>Writes the minimal encoding of <paramref name="value"/>.</summary>
    /// <param name="destination">The buffer that receives the encoding.</param>
    /// <param name="value">The value to encode.</param>
    /// <returns>The number of bytes written.</returns>
    /// <exception cref="ArgumentException"><paramref name="destination"/> is too short.</exception>
    public static int Write(Span<byte> destination, uint value)
    {
        if (!TryWrite(destination, value, out int written))
        {
            throw CreateDestinationTooShort(nameof(destination));
        }

        return written;
    }

    /// <summary>Writes the minimal encoding of <paramref name="value"/>.</summary>
    /// <param name="destination">The buffer that receives the encoding.</param>
    /// <param name="value">The value to encode.</param>
    /// <returns>The number of bytes written.</returns>
    /// <exception cref="ArgumentException"><paramref name="destination"/> is too short.</exception>
    public static int Write(Span<byte> destination, ulong value)
    {
        if (!TryWrite(destination, value, out int written))
        {
            throw CreateDestinationTooShort(nameof(destination));
        }

        return written;
    }

    /// <summary>Writes the minimal encoding of <paramref name="value"/> when it fits.</summary>
    /// <param name="destination">The buffer that receives the encoding.</param>
    /// <param name="value">The value to encode.</param>
    /// <param name="bytesWritten">The number of bytes written, or 0 when the buffer is too short.</param>
    /// <returns><see langword="true"/> when the encoding was written; otherwise nothing is written.</returns>
    public static bool TryWrite(Span<byte> destination, uint value, out int bytesWritten)
    {
        int length = GetLength(value);
        if (destination.Length < length)
        {
            bytesWritten = 0;
            return false;
        }

        int index = 0;
        while (value >= ContinuationBit)
        {
            destination[index++] = (byte)(value | ContinuationBit);
            value >>= 7;
        }

        destination[index] = (byte)value;
        bytesWritten = length;
        return true;
    }

    /// <summary>Writes the minimal encoding of <paramref name="value"/> when it fits.</summary>
    /// <param name="destination">The buffer that receives the encoding.</param>
    /// <param name="value">The value to encode.</param>
    /// <param name="bytesWritten">The number of bytes written, or 0 when the buffer is too short.</param>
    /// <returns><see langword="true"/> when the encoding was written; otherwise nothing is written.</returns>
    public static bool TryWrite(Span<byte> destination, ulong value, out int bytesWritten)
    {
        int length = GetLength(value);
        if (destination.Length < length)
        {
            bytesWritten = 0;
            return false;
        }

        int index = 0;
        while (value >= ContinuationBit)
        {
            destination[index++] = (byte)(value | ContinuationBit);
            value >>= 7;
        }

        destination[index] = (byte)value;
        bytesWritten = length;
        return true;
    }

    /// <summary>Appends the minimal encoding of <paramref name="value"/>.</summary>
    /// <param name="writer">The writer that receives the encoding.</param>
    /// <param name="value">The value to encode.</param>
    /// <exception cref="ArgumentNullException"><paramref name="writer"/> is <see langword="null"/>.</exception>
    public static void Write(IBufferWriter<byte> writer, uint value)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.Advance(Write(writer.GetSpan(MaxLength32), value));
    }

    /// <summary>Appends the minimal encoding of <paramref name="value"/>.</summary>
    /// <param name="writer">The writer that receives the encoding.</param>
    /// <param name="value">The value to encode.</param>
    /// <exception cref="ArgumentNullException"><paramref name="writer"/> is <see langword="null"/>.</exception>
    public static void Write(IBufferWriter<byte> writer, ulong value)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.Advance(Write(writer.GetSpan(MaxLength64), value));
    }

    /// <summary>Decodes a <c>varint32</c> at the start of <paramref name="source"/>.</summary>
    /// <param name="source">The bytes to decode.</param>
    /// <param name="value">The decoded value, or 0 on failure.</param>
    /// <param name="bytesConsumed">On success, the encoded length. On failure, the number of bytes examined: the
    /// offending byte is at <c>bytesConsumed - 1</c>, and for <see cref="VarintStatus.Truncated"/> it equals the
    /// buffer length.</param>
    /// <returns><see cref="VarintStatus.Success"/>, <see cref="VarintStatus.Truncated"/>,
    /// <see cref="VarintStatus.TooLong"/> (the fifth byte has its continuation bit set) or
    /// <see cref="VarintStatus.Overflow"/> (the fifth byte exceeds <c>0x0F</c>).</returns>
    public static VarintStatus TryRead(ReadOnlySpan<byte> source, out uint value, out int bytesConsumed)
    {
        if (!source.IsEmpty && source[0] < ContinuationBit)
        {
            value = source[0];
            bytesConsumed = 1;
            return VarintStatus.Success;
        }

        uint result = 0;
        int limit = Math.Min(source.Length, MaxLength32);
        for (int index = 0; index < limit; index++)
        {
            uint current = source[index];
            if (index == MaxLength32 - 1)
            {
                bytesConsumed = MaxLength32;
                if (current > MaxFinalByte32)
                {
                    value = 0;
                    return (current & ContinuationBit) != 0 ? VarintStatus.TooLong : VarintStatus.Overflow;
                }

                value = result | (current << 28);
                return VarintStatus.Success;
            }

            result |= (current & 0x7F) << (7 * index);
            if ((current & ContinuationBit) == 0)
            {
                value = result;
                bytesConsumed = index + 1;
                return VarintStatus.Success;
            }
        }

        value = 0;
        bytesConsumed = limit;
        return VarintStatus.Truncated;
    }

    /// <summary>Decodes a <c>varint64</c> at the start of <paramref name="source"/>.</summary>
    /// <param name="source">The bytes to decode.</param>
    /// <param name="value">The decoded value, or 0 on failure.</param>
    /// <param name="bytesConsumed">On success, the encoded length. On failure, the number of bytes examined: the
    /// offending byte is at <c>bytesConsumed - 1</c>, and for <see cref="VarintStatus.Truncated"/> it equals the
    /// buffer length.</param>
    /// <returns><see cref="VarintStatus.Success"/>, <see cref="VarintStatus.Truncated"/>,
    /// <see cref="VarintStatus.TooLong"/> (the tenth byte has its continuation bit set) or
    /// <see cref="VarintStatus.Overflow"/> (the tenth byte exceeds <c>0x01</c>).</returns>
    public static VarintStatus TryRead(ReadOnlySpan<byte> source, out ulong value, out int bytesConsumed)
    {
        if (!source.IsEmpty && source[0] < ContinuationBit)
        {
            value = source[0];
            bytesConsumed = 1;
            return VarintStatus.Success;
        }

        ulong result = 0;
        int limit = Math.Min(source.Length, MaxLength64);
        for (int index = 0; index < limit; index++)
        {
            ulong current = source[index];
            if (index == MaxLength64 - 1)
            {
                bytesConsumed = MaxLength64;
                if (current > MaxFinalByte64)
                {
                    value = 0;
                    return (current & ContinuationBit) != 0 ? VarintStatus.TooLong : VarintStatus.Overflow;
                }

                value = result | (current << 63);
                return VarintStatus.Success;
            }

            result |= (current & 0x7F) << (7 * index);
            if ((current & ContinuationBit) == 0)
            {
                value = result;
                bytesConsumed = index + 1;
                return VarintStatus.Success;
            }
        }

        value = 0;
        bytesConsumed = limit;
        return VarintStatus.Truncated;
    }

    /// <summary>Decodes a <c>varint32</c> at <paramref name="offset"/> and advances the offset past it.</summary>
    /// <param name="source">The buffer to decode from.</param>
    /// <param name="offset">The position of the encoding; advanced on success and unchanged on failure.</param>
    /// <returns>The decoded value.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="offset"/> lies outside
    /// <paramref name="source"/>.</exception>
    /// <exception cref="StratumCorruptionException">The encoding is truncated, too long or out of range.</exception>
    public static uint ReadUInt32(ReadOnlySpan<byte> source, ref int offset)
    {
        ValidateOffset(source, offset);
        VarintStatus status = TryRead(source[offset..], out uint value, out int consumed);
        if (status != VarintStatus.Success)
        {
            throw CreateCorruption("varint32", status, offset, consumed);
        }

        offset += consumed;
        return value;
    }

    /// <summary>Decodes a <c>varint64</c> at <paramref name="offset"/> and advances the offset past it.</summary>
    /// <param name="source">The buffer to decode from.</param>
    /// <param name="offset">The position of the encoding; advanced on success and unchanged on failure.</param>
    /// <returns>The decoded value.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="offset"/> lies outside
    /// <paramref name="source"/>.</exception>
    /// <exception cref="StratumCorruptionException">The encoding is truncated, too long or out of range.</exception>
    public static ulong ReadUInt64(ReadOnlySpan<byte> source, ref int offset)
    {
        ValidateOffset(source, offset);
        VarintStatus status = TryRead(source[offset..], out ulong value, out int consumed);
        if (status != VarintStatus.Success)
        {
            throw CreateCorruption("varint64", status, offset, consumed);
        }

        offset += consumed;
        return value;
    }

    /// <summary>Gets the encoded length of a slice whose payload has <paramref name="payloadLength"/> bytes.</summary>
    /// <param name="payloadLength">The payload length.</param>
    /// <returns>The length prefix plus the payload length.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="payloadLength"/> is negative, or the slice
    /// length exceeds <see cref="int.MaxValue"/>.</exception>
    public static int GetSliceLength(int payloadLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(payloadLength);
        int prefix = GetLength((uint)payloadLength);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(payloadLength, int.MaxValue - prefix);
        return prefix + payloadLength;
    }

    /// <summary>Writes <paramref name="payload"/> as a slice: a <c>varint32</c> length followed by the bytes.</summary>
    /// <param name="destination">The buffer that receives the slice.</param>
    /// <param name="payload">The payload bytes.</param>
    /// <returns>The number of bytes written.</returns>
    /// <exception cref="ArgumentException"><paramref name="destination"/> is too short.</exception>
    public static int WriteSlice(Span<byte> destination, ReadOnlySpan<byte> payload)
    {
        int total = GetSliceLength(payload.Length);
        if (destination.Length < total)
        {
            throw CreateDestinationTooShort(nameof(destination));
        }

        int prefix = Write(destination, (uint)payload.Length);
        payload.CopyTo(destination[prefix..]);
        return total;
    }

    /// <summary>Appends <paramref name="payload"/> as a slice: a <c>varint32</c> length followed by the bytes.</summary>
    /// <param name="writer">The writer that receives the slice.</param>
    /// <param name="payload">The payload bytes.</param>
    /// <exception cref="ArgumentNullException"><paramref name="writer"/> is <see langword="null"/>.</exception>
    public static void WriteSlice(IBufferWriter<byte> writer, ReadOnlySpan<byte> payload)
    {
        ArgumentNullException.ThrowIfNull(writer);
        int total = GetSliceLength(payload.Length);
        writer.Advance(WriteSlice(writer.GetSpan(total), payload));
    }

    /// <summary>Decodes a slice at the start of <paramref name="source"/>.</summary>
    /// <param name="source">The bytes to decode.</param>
    /// <param name="maxLength">The largest acceptable payload length.</param>
    /// <param name="payload">The payload, a view into <paramref name="source"/>, or empty on failure.</param>
    /// <param name="bytesConsumed">On success, the prefix plus payload length. On failure, the number of bytes
    /// examined, as for <see cref="TryRead(ReadOnlySpan{byte}, out uint, out int)"/>; for a payload that is too long or
    /// truncated, the length of the prefix.</param>
    /// <returns>The status of the length prefix, <see cref="VarintStatus.LengthOutOfRange"/> when the length exceeds
    /// <paramref name="maxLength"/>, or <see cref="VarintStatus.Truncated"/> when the payload runs past the
    /// buffer.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxLength"/> is negative.</exception>
    public static VarintStatus TryReadSlice(
        ReadOnlySpan<byte> source,
        int maxLength,
        out ReadOnlySpan<byte> payload,
        out int bytesConsumed)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxLength);
        payload = default;
        VarintStatus status = TryRead(source, out uint length, out bytesConsumed);
        if (status != VarintStatus.Success)
        {
            return status;
        }

        if (length > (uint)maxLength)
        {
            return VarintStatus.LengthOutOfRange;
        }

        if (length > (uint)(source.Length - bytesConsumed))
        {
            return VarintStatus.Truncated;
        }

        payload = source.Slice(bytesConsumed, (int)length);
        bytesConsumed += (int)length;
        return VarintStatus.Success;
    }

    /// <summary>Decodes a slice at <paramref name="offset"/> and advances the offset past it.</summary>
    /// <param name="source">The buffer to decode from.</param>
    /// <param name="offset">The position of the slice; advanced on success and unchanged on failure.</param>
    /// <param name="maxLength">The largest acceptable payload length.</param>
    /// <returns>The payload, a view into <paramref name="source"/>.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="offset"/> lies outside
    /// <paramref name="source"/>, or <paramref name="maxLength"/> is negative.</exception>
    /// <exception cref="StratumCorruptionException">The slice is malformed, truncated or longer than
    /// <paramref name="maxLength"/>.</exception>
    public static ReadOnlySpan<byte> ReadSlice(ReadOnlySpan<byte> source, ref int offset, int maxLength)
    {
        ValidateOffset(source, offset);
        VarintStatus status = TryReadSlice(source[offset..], maxLength, out ReadOnlySpan<byte> payload, out int consumed);
        if (status != VarintStatus.Success)
        {
            throw CreateCorruption("slice", status, offset, consumed);
        }

        offset += consumed;
        return payload;
    }

    /// <summary>Describes a decoding failure without revealing any decoded content.</summary>
    /// <param name="status">The failure status.</param>
    /// <returns>A short English description.</returns>
    public static string Describe(VarintStatus status) => status switch
    {
        VarintStatus.Success => "valid",
        VarintStatus.Truncated => "truncated",
        VarintStatus.TooLong => "longer than the maximum encoded length",
        VarintStatus.Overflow => "out of range for its type",
        VarintStatus.LengthOutOfRange => "length exceeds the permitted maximum",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "Unknown varint status."),
    };

    private static void ValidateOffset(ReadOnlySpan<byte> source, int offset)
    {
        if ((uint)offset > (uint)source.Length)
        {
            throw CreateOffsetOutOfRange(offset);
        }
    }

    private static ArgumentOutOfRangeException CreateOffsetOutOfRange(int offset) =>
        new ArgumentOutOfRangeException(nameof(offset), offset, "The offset lies outside the buffer.");

    private static ArgumentException CreateDestinationTooShort(string paramName) =>
        new ArgumentException("The destination buffer is too short for the encoding.", paramName);

    private static StratumCorruptionException CreateCorruption(string kind, VarintStatus status, int offset, int consumed) =>
        new StratumCorruptionException(
            $"Invalid {kind} at buffer offset {offset}: {Describe(status)} after {consumed} byte(s).");
}
