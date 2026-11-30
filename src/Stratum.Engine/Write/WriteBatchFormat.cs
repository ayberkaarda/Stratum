using Stratum.Engine.Primitives;

namespace Stratum.Engine.Write;

/// <summary>
/// The outcome of validating a WriteBatch representation or WAL record payload (FORMAT.md 6.3).
/// </summary>
internal enum WriteBatchStatus
{
    /// <summary>The representation is well formed.</summary>
    Valid,

    /// <summary>The payload is shorter than the 12-byte header.</summary>
    TooShort,

    /// <summary>The payload exceeds the 64 MiB representation limit.</summary>
    TooLarge,

    /// <summary>The header declares zero entries.</summary>
    ZeroCount,

    /// <summary>The first sequence is zero.</summary>
    InvalidSequence,

    /// <summary>The last sequence of the record exceeds 2^56 - 1.</summary>
    SequenceOverflow,

    /// <summary>An entry tag is neither <c>Delete</c> (0) nor <c>Put</c> (1).</summary>
    InvalidTag,

    /// <summary>A key length is 0 or greater than 4096.</summary>
    InvalidKeyLength,

    /// <summary>A value length is greater than 4 MiB.</summary>
    InvalidValueLength,

    /// <summary>A length prefix is not a valid <c>varint32</c>.</summary>
    MalformedLength,

    /// <summary>A slice runs past the end of the payload.</summary>
    Truncated,

    /// <summary>The payload ends before the declared number of entries.</summary>
    MissingEntries,

    /// <summary>Bytes remain after the declared number of entries.</summary>
    TrailingBytes,
}

/// <summary>
/// Layout constants and codecs of the WriteBatch representation, which is byte-identical to a WAL logical record
/// payload (FORMAT.md 6.1 to 6.4).
/// </summary>
internal static class WriteBatchFormat
{
    /// <summary>The header length: <c>fixed64 first_sequence</c> followed by <c>fixed32 count</c>.</summary>
    public const int HeaderLength = FixedWidth.Size64 + FixedWidth.Size32;

    /// <summary>The largest representation, header included: 64 MiB (FORMAT.md 10).</summary>
    public const int MaxRepresentationLength = 64 * 1024 * 1024;

    /// <summary>The largest value length: 4 MiB (FORMAT.md 10).</summary>
    public const int MaxValueLength = 4 * 1024 * 1024;

    /// <summary>Gets the encoded length of one entry.</summary>
    /// <param name="type">The entry type.</param>
    /// <param name="keyLength">The user key length.</param>
    /// <param name="valueLength">The value length; ignored for <see cref="EntryType.Delete"/>.</param>
    /// <returns>The tag byte, the key slice and, for <see cref="EntryType.Put"/>, the value slice.</returns>
    /// <exception cref="ArgumentOutOfRangeException">A length is negative or <paramref name="type"/> is undefined.
    /// </exception>
    public static int GetEntryLength(EntryType type, int keyLength, int valueLength) => type switch
    {
        EntryType.Put => 1 + Varint.GetSliceLength(keyLength) + Varint.GetSliceLength(valueLength),
        EntryType.Delete => 1 + Varint.GetSliceLength(keyLength),
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, "Unknown entry type."),
    };

    /// <summary>Writes the header at the start of a representation.</summary>
    /// <param name="representation">The representation; at least <see cref="HeaderLength"/> bytes.</param>
    /// <param name="firstSequence">The sequence of entry 0, or 0 for a batch without assigned sequences.</param>
    /// <param name="count">The number of entries.</param>
    /// <exception cref="ArgumentException"><paramref name="representation"/> is shorter than the header.</exception>
    public static void WriteHeader(Span<byte> representation, ulong firstSequence, uint count)
    {
        if (representation.Length < HeaderLength)
        {
            throw new ArgumentException("The buffer is shorter than the WriteBatch header.", nameof(representation));
        }

        FixedWidth.WriteUInt64(representation, firstSequence);
        FixedWidth.WriteUInt32(representation[FixedWidth.Size64..], count);
    }

    /// <summary>Reads the header at the start of a representation without validating it.</summary>
    /// <param name="representation">The representation; at least <see cref="HeaderLength"/> bytes.</param>
    /// <param name="firstSequence">The sequence of entry 0.</param>
    /// <param name="count">The declared number of entries.</param>
    /// <exception cref="ArgumentException"><paramref name="representation"/> is shorter than the header.</exception>
    public static void ReadHeader(ReadOnlySpan<byte> representation, out ulong firstSequence, out uint count)
    {
        if (representation.Length < HeaderLength)
        {
            throw new ArgumentException("The buffer is shorter than the WriteBatch header.", nameof(representation));
        }

        firstSequence = FixedWidth.ReadUInt64(representation);
        count = FixedWidth.ReadUInt32(representation[FixedWidth.Size64..]);
    }

    /// <summary>
    /// Validates a persisted WAL record payload completely, as required before any of its entries is applied
    /// (FORMAT.md 6.3). Cross-record sequence ordering is the caller's responsibility.
    /// </summary>
    /// <param name="payload">The logical record payload.</param>
    /// <param name="firstSequence">The declared first sequence, or 0 when the header is incomplete.</param>
    /// <param name="count">The declared entry count, or 0 when the header is incomplete.</param>
    /// <returns><see cref="WriteBatchStatus.Valid"/> or the first violation found.</returns>
    public static WriteBatchStatus Validate(ReadOnlySpan<byte> payload, out ulong firstSequence, out uint count)
    {
        firstSequence = 0;
        count = 0;
        if (payload.Length < HeaderLength)
        {
            return WriteBatchStatus.TooShort;
        }

        ReadHeader(payload, out firstSequence, out count);
        if (payload.Length > MaxRepresentationLength)
        {
            return WriteBatchStatus.TooLarge;
        }

        if (count == 0)
        {
            return WriteBatchStatus.ZeroCount;
        }

        if (!InternalKey.IsValidSequence(firstSequence))
        {
            return WriteBatchStatus.InvalidSequence;
        }

        if (count - 1UL > InternalKey.MaxSequence - firstSequence)
        {
            return WriteBatchStatus.SequenceOverflow;
        }

        var reader = new WriteBatchReader(payload);
        while (reader.TryReadNext(out _, out _, out _))
        {
        }

        return reader.Status;
    }

    /// <summary>Describes a validation outcome without revealing any key or value content.</summary>
    /// <param name="status">The outcome.</param>
    /// <returns>A short English description.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="status"/> is undefined.</exception>
    public static string Describe(WriteBatchStatus status) => status switch
    {
        WriteBatchStatus.Valid => "valid",
        WriteBatchStatus.TooShort => "shorter than the 12-byte header",
        WriteBatchStatus.TooLarge => "larger than the 64 MiB limit",
        WriteBatchStatus.ZeroCount => "declares zero entries",
        WriteBatchStatus.InvalidSequence => "first sequence is zero",
        WriteBatchStatus.SequenceOverflow => "last sequence exceeds 2^56 - 1",
        WriteBatchStatus.InvalidTag => "entry tag is neither Delete nor Put",
        WriteBatchStatus.InvalidKeyLength => "key length is outside 1..4096",
        WriteBatchStatus.InvalidValueLength => "value length exceeds 4 MiB",
        WriteBatchStatus.MalformedLength => "length prefix is not a valid varint32",
        WriteBatchStatus.Truncated => "a slice runs past the end of the payload",
        WriteBatchStatus.MissingEntries => "payload ends before the declared entry count",
        WriteBatchStatus.TrailingBytes => "bytes remain after the declared entries",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "Unknown WriteBatch status."),
    };
}
