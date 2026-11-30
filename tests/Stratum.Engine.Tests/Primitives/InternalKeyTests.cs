using System.Buffers;
using Stratum.Engine.Primitives;

namespace Stratum.Engine.Tests.Primitives;

public sealed class InternalKeyTests
{
    [Fact]
    public void Limits_MatchTheFormat()
    {
        Assert.Equal(8, InternalKey.TrailerSize);
        Assert.Equal(1, InternalKey.MinUserKeyLength);
        Assert.Equal(4096, InternalKey.MaxUserKeyLength);
        Assert.Equal(0x00FFFFFFFFFFFFFFUL, InternalKey.MaxSequence);
        Assert.Equal(0xFFFFFFFFFFFFFF01UL, InternalKey.MaxSequenceTrailer);
    }

    [Theory]
    [InlineData("apple", 1UL, EntryType.Put, "61 70 70 6c 65 01 01 00 00 00 00 00 00")]
    [InlineData("apricot", 2UL, EntryType.Put, "61 70 72 69 63 6f 74 01 02 00 00 00 00 00 00")]
    [InlineData("pear", 2UL, EntryType.Delete, "70 65 61 72 00 02 00 00 00 00 00 00")]
    [InlineData("k", 0x00FFFFFFFFFFFFFFUL, EntryType.Put, "6b 01 ff ff ff ff ff ff ff")]
    public void Encode_ProducesGoldenBytes(string userKey, ulong sequence, EntryType type, string hex)
    {
        byte[] key = System.Text.Encoding.ASCII.GetBytes(userKey);
        byte[] expected = Hex.Parse(hex);

        byte[] buffer = new byte[expected.Length + 3];
        Assert.Equal(expected.Length, InternalKey.Encode(buffer, key, sequence, type));
        Assert.Equal(expected, buffer[..expected.Length]);
        Assert.Equal(expected.Length, InternalKey.GetEncodedLength(key.Length));

        var writer = new ArrayBufferWriter<byte>();
        InternalKey.Write(writer, key, sequence, type);
        Assert.Equal(expected, writer.WrittenSpan.ToArray());

        Assert.Equal(InternalKeyStatus.Valid, InternalKey.TryParse(expected, out ReadOnlySpan<byte> parsedKey, out ulong parsedSequence, out EntryType parsedType));
        Assert.Equal(key, parsedKey.ToArray());
        Assert.Equal(sequence, parsedSequence);
        Assert.Equal(type, parsedType);

        Assert.Equal(key, InternalKey.ExtractUserKey(expected).ToArray());
        Assert.Equal(InternalKey.PackTrailer(sequence, type), InternalKey.ExtractTrailer(expected));
    }

    [Fact]
    public void PackTrailer_ShiftsSequenceAboveType()
    {
        Assert.Equal(0x101UL, InternalKey.PackTrailer(1, EntryType.Put));
        Assert.Equal(0x200UL, InternalKey.PackTrailer(2, EntryType.Delete));
        Assert.Equal(0x1UL, InternalKey.PackTrailer(0, EntryType.Put));
        Assert.Equal(InternalKey.MaxSequenceTrailer, InternalKey.PackTrailer(InternalKey.MaxSequence, EntryType.Put));

        ulong trailer = InternalKey.PackTrailer(0x123456789ABCDEUL, EntryType.Delete);
        Assert.Equal(0x123456789ABCDEUL, InternalKey.GetSequence(trailer));
        Assert.Equal(EntryType.Delete, InternalKey.GetEntryType(trailer));
        Assert.Equal((EntryType)7, InternalKey.GetEntryType(0x1007));
    }

    [Fact]
    public void PackTrailer_RejectsOutOfRangeComponents()
    {
        Assert.Throws<ArgumentOutOfRangeException>("sequence", () => InternalKey.PackTrailer(InternalKey.MaxSequence + 1, EntryType.Put));
        Assert.Throws<ArgumentOutOfRangeException>("type", () => InternalKey.PackTrailer(1, (EntryType)2));
        Assert.Throws<ArgumentOutOfRangeException>("sequence", () => InternalKey.SeekTrailer(ulong.MaxValue));
    }

    [Fact]
    public void SeekTrailer_UsesPutAtSnapshotSequence()
    {
        Assert.Equal(0x501UL, InternalKey.SeekTrailer(5));
        Assert.Equal(InternalKey.MaxSequenceTrailer, InternalKey.SeekTrailer(InternalKey.MaxSequence));
    }

    [Theory]
    [InlineData(0UL, false)]
    [InlineData(1UL, true)]
    [InlineData(0x00FFFFFFFFFFFFFFUL, true)]
    [InlineData(0x0100000000000000UL, false)]
    [InlineData(ulong.MaxValue, false)]
    public void IsValidSequence_AcceptsOneThroughMax(ulong sequence, bool expected) =>
        Assert.Equal(expected, InternalKey.IsValidSequence(sequence));

    [Theory]
    [InlineData((byte)0, true)]
    [InlineData((byte)1, true)]
    [InlineData((byte)2, false)]
    [InlineData((byte)255, false)]
    public void IsValidType_AcceptsDeleteAndPutOnly(byte type, bool expected) =>
        Assert.Equal(expected, InternalKey.IsValidType((EntryType)type));

    [Fact]
    public void Encode_ValidatesArguments()
    {
        byte[] large = new byte[5000];

        Assert.Throws<ArgumentException>("userKey", () => InternalKey.Encode(large, [], 1, EntryType.Put));
        Assert.Throws<ArgumentException>("userKey", () => InternalKey.Encode(large, new byte[4097], 1, EntryType.Put));
        Assert.Throws<ArgumentException>("destination", () => InternalKey.Encode(new byte[8], [1], 1, EntryType.Put));
        Assert.Throws<ArgumentOutOfRangeException>("type", () => InternalKey.Encode(large, [1], 1, (EntryType)9));
        Assert.Throws<ArgumentNullException>("writer", () => InternalKey.Write(null!, [1], 1, EntryType.Put));
        Assert.Throws<ArgumentException>("userKey", () => InternalKey.Write(new ArrayBufferWriter<byte>(), [], 0x101));

        Assert.Equal(4096 + 8, InternalKey.Encode(large, new byte[4096], InternalKey.MaxSequenceTrailer));
    }

    [Fact]
    public void Write_WithPackedTrailerAppendsSeparatorKey()
    {
        var writer = new ArrayBufferWriter<byte>();
        InternalKey.Write(writer, "b"u8, InternalKey.MaxSequenceTrailer);

        Assert.Equal(Hex.Parse("62 01 ff ff ff ff ff ff ff"), writer.WrittenSpan.ToArray());
    }

    [Theory]
    [InlineData("", (int)InternalKeyStatus.TooShort)]
    [InlineData("01 01 00 00 00 00 00 00", (int)InternalKeyStatus.TooShort)]
    [InlineData("61 01 00 00 00 00 00 00 00", (int)InternalKeyStatus.InvalidSequence)]
    [InlineData("61 00 00 00 00 00 00 00 00", (int)InternalKeyStatus.InvalidSequence)]
    [InlineData("61 02 01 00 00 00 00 00 00", (int)InternalKeyStatus.InvalidType)]
    [InlineData("61 ff ff ff ff ff ff ff ff", (int)InternalKeyStatus.InvalidType)]
    public void TryParse_RejectsMalformedKeys(string hex, int expected)
    {
        InternalKeyStatus status = InternalKey.TryParse(Hex.Parse(hex), out ReadOnlySpan<byte> userKey, out ulong sequence, out EntryType type);

        Assert.Equal((InternalKeyStatus)expected, status);
        Assert.True(userKey.IsEmpty);
        Assert.Equal(0UL, sequence);
        Assert.Equal(EntryType.Delete, type);
    }

    [Fact]
    public void TryParse_EnforcesUserKeyLengthLimit()
    {
        byte[] longest = new byte[4096 + 8];
        InternalKey.Encode(longest, new byte[4096], 3, EntryType.Put);
        Assert.Equal(InternalKeyStatus.Valid, InternalKey.TryParse(longest, out ReadOnlySpan<byte> userKey, out _, out _));
        Assert.Equal(4096, userKey.Length);

        byte[] tooLong = new byte[4097 + 8];
        longest.AsSpan(4096).CopyTo(tooLong.AsSpan(4097));
        Assert.Equal(InternalKeyStatus.UserKeyTooLong, InternalKey.TryParse(tooLong, out _, out _, out _));
    }

    [Fact]
    public void Parse_ReturnsUserKeyOrThrowsCorruption()
    {
        byte[] encoded = Hex.Parse("61 70 70 6c 65 01 01 00 00 00 00 00 00");
        Assert.Equal("apple"u8.ToArray(), InternalKey.Parse(encoded, out ulong sequence, out EntryType type).ToArray());
        Assert.Equal(1UL, sequence);
        Assert.Equal(EntryType.Put, type);

        StratumCorruptionException error = Assert.Throws<StratumCorruptionException>(
            () => InternalKey.Parse(Hex.Parse("61 02 01 00 00 00 00 00 00"), out _, out _));
        Assert.Equal("Invalid internal key of 9 byte(s): undefined value type.", error.Message);
        Assert.Null(error.FileName);
    }

    [Fact]
    public void Extract_RejectsKeysShorterThanTrailer()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => InternalKey.ExtractUserKey(new byte[7]));
        Assert.Throws<ArgumentOutOfRangeException>(() => InternalKey.ExtractTrailer(new byte[7]));
        Assert.True(InternalKey.ExtractUserKey(new byte[8]).IsEmpty);
    }

    [Fact]
    public void CompareTrailers_IsDescending()
    {
        Assert.True(InternalKey.CompareTrailers(0x201, 0x101) < 0);
        Assert.True(InternalKey.CompareTrailers(0x101, 0x100) < 0);
        Assert.True(InternalKey.CompareTrailers(0x100, 0x101) > 0);
        Assert.Equal(0, InternalKey.CompareTrailers(0x101, 0x101));
        Assert.True(InternalKey.CompareTrailers(ulong.MaxValue, 0) < 0);
    }

    [Theory]
    [InlineData((int)InternalKeyStatus.Valid, "valid")]
    [InlineData((int)InternalKeyStatus.TooShort, "shorter than a one-byte user key plus the 8-byte trailer")]
    [InlineData((int)InternalKeyStatus.UserKeyTooLong, "user key longer than 4096 bytes")]
    [InlineData((int)InternalKeyStatus.InvalidSequence, "sequence number 0")]
    [InlineData((int)InternalKeyStatus.InvalidType, "undefined value type")]
    public void Describe_NamesEveryStatus(int status, string expected) =>
        Assert.Equal(expected, InternalKey.Describe((InternalKeyStatus)status));

    [Fact]
    public void Describe_RejectsUndefinedStatus() =>
        Assert.Throws<ArgumentOutOfRangeException>("status", () => InternalKey.Describe((InternalKeyStatus)42));
}
