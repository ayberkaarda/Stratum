using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace Stratum.Engine.Primitives;

/// <summary>
/// The outcome of validating an encoded internal key.
/// </summary>
internal enum InternalKeyStatus
{
    /// <summary>The internal key is well formed.</summary>
    Valid,

    /// <summary>The key is shorter than the trailer plus a one-byte user key.</summary>
    TooShort,

    /// <summary>The user key is longer than <see cref="InternalKey.MaxUserKeyLength"/> bytes.</summary>
    UserKeyTooLong,

    /// <summary>The sequence number is 0, which is never assigned to an entry.</summary>
    InvalidSequence,

    /// <summary>The value type is neither <see cref="EntryType.Delete"/> nor <see cref="EntryType.Put"/>.</summary>
    InvalidType,
}

/// <summary>
/// Internal key encoding: <c>user_key || fixed64((sequence &lt;&lt; 8) | value_type)</c> (FORMAT.md 2).
/// </summary>
/// <remarks>
/// Internal keys order by user key ascending, then by trailer descending; see
/// <see cref="Comparers.InternalKeyComparer"/>. Because the trailer is unsigned, descending trailer order is
/// descending <c>(sequence, type)</c> order, so newer entries come first.
/// </remarks>
internal static class InternalKey
{
    /// <summary>The width of the trailer.</summary>
    public const int TrailerSize = sizeof(ulong);

    /// <summary>The shortest valid user key.</summary>
    public const int MinUserKeyLength = 1;

    /// <summary>The longest valid user key.</summary>
    public const int MaxUserKeyLength = 4096;

    /// <summary>The largest sequence number, <c>2^56 - 1</c>.</summary>
    public const ulong MaxSequence = (1UL << 56) - 1;

    /// <summary>The trailer of synthesized index separators: <see cref="MaxSequence"/> with type Put.</summary>
    public const ulong MaxSequenceTrailer = (MaxSequence << 8) | (byte)EntryType.Put;

    private const int TypeBits = 8;

    /// <summary>Determines whether <paramref name="sequence"/> may be assigned to an entry (1 to
    /// <see cref="MaxSequence"/>).</summary>
    /// <param name="sequence">The sequence number.</param>
    /// <returns><see langword="true"/> for an assignable sequence number.</returns>
    public static bool IsValidSequence(ulong sequence) => sequence - 1 < MaxSequence;

    /// <summary>Determines whether <paramref name="type"/> is a value type defined by format version 1.</summary>
    /// <param name="type">The value type.</param>
    /// <returns><see langword="true"/> for <see cref="EntryType.Delete"/> and <see cref="EntryType.Put"/>.</returns>
    public static bool IsValidType(EntryType type) => (byte)type <= (byte)EntryType.Put;

    /// <summary>Packs a trailer.</summary>
    /// <param name="sequence">The sequence number, from 0 to <see cref="MaxSequence"/>; 0 occurs only in seek keys
    /// of an empty database.</param>
    /// <param name="type">The value type.</param>
    /// <returns><c>(sequence &lt;&lt; 8) | type</c>.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="sequence"/> exceeds
    /// <see cref="MaxSequence"/>, or <paramref name="type"/> is undefined.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong PackTrailer(ulong sequence, EntryType type)
    {
        if (sequence > MaxSequence)
        {
            throw CreateSequenceOutOfRange(sequence);
        }

        if (!IsValidType(type))
        {
            throw CreateTypeOutOfRange(type);
        }

        return (sequence << TypeBits) | (byte)type;
    }

    /// <summary>Gets the trailer of the seek key for a lookup at <paramref name="snapshotSequence"/>: the smallest
    /// internal key of a user key that is visible at that sequence.</summary>
    /// <param name="snapshotSequence">The snapshot sequence, from 0 to <see cref="MaxSequence"/>.</param>
    /// <returns><c>(snapshotSequence &lt;&lt; 8) | Put</c>.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="snapshotSequence"/> exceeds
    /// <see cref="MaxSequence"/>.</exception>
    public static ulong SeekTrailer(ulong snapshotSequence) => PackTrailer(snapshotSequence, EntryType.Put);

    /// <summary>Gets the sequence number of a trailer.</summary>
    /// <param name="trailer">The trailer.</param>
    /// <returns>Bits 8 to 63 of the trailer.</returns>
    public static ulong GetSequence(ulong trailer) => trailer >> TypeBits;

    /// <summary>Gets the value type of a trailer without validating it.</summary>
    /// <param name="trailer">The trailer.</param>
    /// <returns>Bits 0 to 7 of the trailer.</returns>
    public static EntryType GetEntryType(ulong trailer) => (EntryType)(byte)trailer;

    /// <summary>Gets the encoded length of an internal key.</summary>
    /// <param name="userKeyLength">The user key length.</param>
    /// <returns><paramref name="userKeyLength"/> plus <see cref="TrailerSize"/>.</returns>
    public static int GetEncodedLength(int userKeyLength) => userKeyLength + TrailerSize;

    /// <summary>Encodes an internal key.</summary>
    /// <param name="destination">The buffer that receives the key.</param>
    /// <param name="userKey">The user key, 1 to <see cref="MaxUserKeyLength"/> bytes.</param>
    /// <param name="sequence">The sequence number, from 0 to <see cref="MaxSequence"/>.</param>
    /// <param name="type">The value type.</param>
    /// <returns>The number of bytes written.</returns>
    /// <exception cref="ArgumentException"><paramref name="userKey"/> has an invalid length, or
    /// <paramref name="destination"/> is too short.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="sequence"/> or <paramref name="type"/> is out of
    /// range.</exception>
    public static int Encode(Span<byte> destination, ReadOnlySpan<byte> userKey, ulong sequence, EntryType type) =>
        Encode(destination, userKey, PackTrailer(sequence, type));

    /// <summary>Encodes an internal key with a packed trailer.</summary>
    /// <param name="destination">The buffer that receives the key.</param>
    /// <param name="userKey">The user key, 1 to <see cref="MaxUserKeyLength"/> bytes.</param>
    /// <param name="trailer">The packed trailer, such as <see cref="MaxSequenceTrailer"/>.</param>
    /// <returns>The number of bytes written.</returns>
    /// <exception cref="ArgumentException"><paramref name="userKey"/> has an invalid length, or
    /// <paramref name="destination"/> is too short.</exception>
    public static int Encode(Span<byte> destination, ReadOnlySpan<byte> userKey, ulong trailer)
    {
        ValidateUserKey(userKey);
        int length = GetEncodedLength(userKey.Length);
        if (destination.Length < length)
        {
            throw new ArgumentException("The destination buffer is too short for the internal key.", nameof(destination));
        }

        userKey.CopyTo(destination);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[userKey.Length..], trailer);
        return length;
    }

    /// <summary>Appends an internal key.</summary>
    /// <param name="writer">The writer that receives the key.</param>
    /// <param name="userKey">The user key, 1 to <see cref="MaxUserKeyLength"/> bytes.</param>
    /// <param name="sequence">The sequence number, from 0 to <see cref="MaxSequence"/>.</param>
    /// <param name="type">The value type.</param>
    /// <exception cref="ArgumentNullException"><paramref name="writer"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="userKey"/> has an invalid length.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="sequence"/> or <paramref name="type"/> is out of
    /// range.</exception>
    public static void Write(IBufferWriter<byte> writer, ReadOnlySpan<byte> userKey, ulong sequence, EntryType type) =>
        Write(writer, userKey, PackTrailer(sequence, type));

    /// <summary>Appends an internal key with a packed trailer.</summary>
    /// <param name="writer">The writer that receives the key.</param>
    /// <param name="userKey">The user key, 1 to <see cref="MaxUserKeyLength"/> bytes.</param>
    /// <param name="trailer">The packed trailer.</param>
    /// <exception cref="ArgumentNullException"><paramref name="writer"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="userKey"/> has an invalid length.</exception>
    public static void Write(IBufferWriter<byte> writer, ReadOnlySpan<byte> userKey, ulong trailer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ValidateUserKey(userKey);
        int length = GetEncodedLength(userKey.Length);
        writer.Advance(Encode(writer.GetSpan(length), userKey, trailer));
    }

    /// <summary>Gets the user key of an encoded internal key without validating it.</summary>
    /// <param name="internalKey">An internal key of at least <see cref="TrailerSize"/> bytes.</param>
    /// <returns>All bytes before the trailer.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="internalKey"/> is shorter than the
    /// trailer.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ReadOnlySpan<byte> ExtractUserKey(ReadOnlySpan<byte> internalKey) =>
        internalKey[..(internalKey.Length - TrailerSize)];

    /// <summary>Gets the trailer of an encoded internal key without validating it.</summary>
    /// <param name="internalKey">An internal key of at least <see cref="TrailerSize"/> bytes.</param>
    /// <returns>The trailer.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="internalKey"/> is shorter than the
    /// trailer.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong ExtractTrailer(ReadOnlySpan<byte> internalKey) =>
        BinaryPrimitives.ReadUInt64LittleEndian(internalKey[(internalKey.Length - TrailerSize)..]);

    /// <summary>Validates and splits a persisted internal key.</summary>
    /// <param name="internalKey">The encoded key.</param>
    /// <param name="userKey">The user key, a view into <paramref name="internalKey"/>, or empty on failure.</param>
    /// <param name="sequence">The sequence number, or 0 on failure.</param>
    /// <param name="type">The value type, or <see cref="EntryType.Delete"/> on failure.</param>
    /// <returns>The validation outcome; checks run in the order length, user key length, sequence, type.</returns>
    public static InternalKeyStatus TryParse(
        ReadOnlySpan<byte> internalKey,
        out ReadOnlySpan<byte> userKey,
        out ulong sequence,
        out EntryType type)
    {
        userKey = default;
        sequence = 0;
        type = EntryType.Delete;

        if (internalKey.Length < MinUserKeyLength + TrailerSize)
        {
            return InternalKeyStatus.TooShort;
        }

        if (internalKey.Length > MaxUserKeyLength + TrailerSize)
        {
            return InternalKeyStatus.UserKeyTooLong;
        }

        ulong trailer = ExtractTrailer(internalKey);
        ulong parsedSequence = GetSequence(trailer);
        if (!IsValidSequence(parsedSequence))
        {
            return InternalKeyStatus.InvalidSequence;
        }

        EntryType parsedType = GetEntryType(trailer);
        if (!IsValidType(parsedType))
        {
            return InternalKeyStatus.InvalidType;
        }

        userKey = ExtractUserKey(internalKey);
        sequence = parsedSequence;
        type = parsedType;
        return InternalKeyStatus.Valid;
    }

    /// <summary>Validates and splits a persisted internal key.</summary>
    /// <param name="internalKey">The encoded key.</param>
    /// <param name="sequence">The sequence number.</param>
    /// <param name="type">The value type.</param>
    /// <returns>The user key, a view into <paramref name="internalKey"/>.</returns>
    /// <exception cref="StratumCorruptionException">The key is malformed.</exception>
    public static ReadOnlySpan<byte> Parse(ReadOnlySpan<byte> internalKey, out ulong sequence, out EntryType type)
    {
        InternalKeyStatus status = TryParse(internalKey, out ReadOnlySpan<byte> userKey, out sequence, out type);
        if (status != InternalKeyStatus.Valid)
        {
            throw new StratumCorruptionException(
                $"Invalid internal key of {internalKey.Length} byte(s): {Describe(status)}.");
        }

        return userKey;
    }

    /// <summary>Compares two trailers in internal key order: descending, so newer entries order first.</summary>
    /// <param name="left">The first trailer.</param>
    /// <param name="right">The second trailer.</param>
    /// <returns>A negative value when <paramref name="left"/> orders first.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int CompareTrailers(ulong left, ulong right) => right.CompareTo(left);

    /// <summary>Describes a validation failure without revealing key content.</summary>
    /// <param name="status">The validation outcome.</param>
    /// <returns>A short English description.</returns>
    public static string Describe(InternalKeyStatus status) => status switch
    {
        InternalKeyStatus.Valid => "valid",
        InternalKeyStatus.TooShort => "shorter than a one-byte user key plus the 8-byte trailer",
        InternalKeyStatus.UserKeyTooLong => "user key longer than 4096 bytes",
        InternalKeyStatus.InvalidSequence => "sequence number 0",
        InternalKeyStatus.InvalidType => "undefined value type",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "Unknown internal key status."),
    };

    private static void ValidateUserKey(ReadOnlySpan<byte> userKey)
    {
        if (userKey.Length is < MinUserKeyLength or > MaxUserKeyLength)
        {
            throw new ArgumentException(
                $"A user key must contain {MinUserKeyLength} to {MaxUserKeyLength} bytes; got {userKey.Length}.",
                nameof(userKey));
        }
    }

    private static ArgumentOutOfRangeException CreateSequenceOutOfRange(ulong sequence) =>
        new ArgumentOutOfRangeException(nameof(sequence), sequence, "The sequence number exceeds 2^56 - 1.");

    private static ArgumentOutOfRangeException CreateTypeOutOfRange(EntryType type) =>
        new ArgumentOutOfRangeException(nameof(type), type, "The value type is undefined.");
}
