using Stratum.Engine.Primitives;
using Stratum.Engine.Tests.Primitives;
using Stratum.Engine.Write;

namespace Stratum.Engine.Tests.Write;

public sealed class WriteBatchFormatTests
{
    private const string GoldenPayload =
        "01 00 00 00 00 00 00 00 02 00 00 00 01 05 61 70 70 6c 65 03 72 65 64 00 04 70 65 61 72";

    private const string Header = "01 00 00 00 00 00 00 00 01 00 00 00 ";

    public static TheoryData<string, string> Corrupt => new()
    {
        { "", nameof(WriteBatchStatus.TooShort) },
        { "01 00 00 00 00 00 00 00 01 00 00", nameof(WriteBatchStatus.TooShort) },
        { "01 00 00 00 00 00 00 00 00 00 00 00", nameof(WriteBatchStatus.ZeroCount) },
        { "00 00 00 00 00 00 00 00 01 00 00 00 00 01 61", nameof(WriteBatchStatus.InvalidSequence) },
        { "ff ff ff ff ff ff ff 00 01 00 00 00 00 01 61", nameof(WriteBatchStatus.Valid) },
        { "ff ff ff ff ff ff ff 00 02 00 00 00 00 01 61 00 01 62", nameof(WriteBatchStatus.SequenceOverflow) },
        { "00 00 00 00 00 00 00 01 01 00 00 00 00 01 61", nameof(WriteBatchStatus.InvalidSequence) },
        { Header + "02 01 61", nameof(WriteBatchStatus.InvalidTag) },
        { Header + "00 00", nameof(WriteBatchStatus.InvalidKeyLength) },
        { Header + "00 81 20", nameof(WriteBatchStatus.InvalidKeyLength) },
        { Header + "00 80 80 80 80 80 01", nameof(WriteBatchStatus.MalformedLength) },
        { Header + "00 80 80 80 80 10", nameof(WriteBatchStatus.MalformedLength) },
        { Header + "00 05 61", nameof(WriteBatchStatus.Truncated) },
        { Header + "00", nameof(WriteBatchStatus.Truncated) },
        { Header + "01 01 61", nameof(WriteBatchStatus.Truncated) },
        { Header + "01 01 61 81 80 80 02", nameof(WriteBatchStatus.InvalidValueLength) },
        { Header, nameof(WriteBatchStatus.MissingEntries) },
        { Header + "00 01 61 00", nameof(WriteBatchStatus.TrailingBytes) },
        { "01 00 00 00 00 00 00 00 02 00 00 00 00 01 61", nameof(WriteBatchStatus.MissingEntries) },
    };

    [Fact]
    public void Golden_payload_is_valid()
    {
        Assert.Equal(WriteBatchStatus.Valid, WriteBatchFormat.Validate(Hex.Parse(GoldenPayload), out ulong first, out uint count));
        Assert.Equal((1UL, 2U), (first, count));
    }

    [Theory]
    [MemberData(nameof(Corrupt))]
    public void Validation_reports_each_violation(string payload, string expected)
    {
        Assert.Equal(Enum.Parse<WriteBatchStatus>(expected), WriteBatchFormat.Validate(Hex.Parse(payload), out _, out _));
    }

    [Fact]
    public void Value_of_exactly_four_mebibytes_is_valid()
    {
        byte[] payload = Hex.Parse(Header + "01 01 61 80 80 80 02");
        Array.Resize(ref payload, payload.Length + WriteBatchFormat.MaxValueLength);

        Assert.Equal(WriteBatchStatus.Valid, WriteBatchFormat.Validate(payload, out _, out _));
    }

    [Fact]
    public void Payload_above_64_mebibytes_is_too_large()
    {
        byte[] payload = new byte[WriteBatchFormat.MaxRepresentationLength + 1];
        WriteBatchFormat.WriteHeader(payload, 1, 1);

        Assert.Equal(WriteBatchStatus.TooLarge, WriteBatchFormat.Validate(payload, out ulong first, out uint count));
        Assert.Equal((1UL, 1U), (first, count));
    }

    [Fact]
    public void Every_strict_prefix_of_the_golden_payload_is_invalid()
    {
        byte[] payload = Hex.Parse(GoldenPayload);
        for (int length = 0; length < payload.Length; length++)
        {
            Assert.NotEqual(WriteBatchStatus.Valid, WriteBatchFormat.Validate(payload.AsSpan(0, length), out _, out _));
        }
    }

    [Fact]
    public void Every_single_byte_change_is_either_rejected_or_decodes_within_limits()
    {
        byte[] golden = Hex.Parse(GoldenPayload);
        for (int index = 0; index < golden.Length; index++)
        {
            for (int bit = 0; bit < 8; bit++)
            {
                byte[] payload = (byte[])golden.Clone();
                payload[index] ^= (byte)(1 << bit);
                WriteBatchStatus status = WriteBatchFormat.Validate(payload, out ulong first, out uint count);
                if (status == WriteBatchStatus.Valid)
                {
                    Assert.InRange(first, 1UL, InternalKey.MaxSequence - count + 1);
                    var reader = new WriteBatchReader(payload);
                    int decoded = 0;
                    while (reader.TryReadNext(out EntryType type, out ReadOnlySpan<byte> key, out _))
                    {
                        Assert.True(InternalKey.IsValidType(type));
                        Assert.InRange(key.Length, 1, InternalKey.MaxUserKeyLength);
                        decoded++;
                    }

                    Assert.Equal((int)count, decoded);
                }
            }
        }
    }

    [Fact]
    public void Reader_stops_after_a_violation()
    {
        var reader = new WriteBatchReader(Hex.Parse(Header + "02 01 61"));

        Assert.False(reader.TryReadNext(out _, out _, out _));
        Assert.Equal(WriteBatchStatus.InvalidTag, reader.Status);
        Assert.False(reader.TryReadNext(out _, out _, out _));
        Assert.Equal(0U, reader.Index);
    }

    [Fact]
    public void Header_codecs_reject_short_buffers()
    {
        Assert.Throws<ArgumentException>(() => WriteBatchFormat.WriteHeader(new byte[11], 1, 1));
        Assert.Throws<ArgumentException>(() => WriteBatchFormat.ReadHeader(new byte[11], out _, out _));
        Assert.Throws<ArgumentException>(() => new WriteBatchReader(new byte[11]));
    }

    [Fact]
    public void Header_round_trips()
    {
        byte[] buffer = new byte[WriteBatchFormat.HeaderLength];

        WriteBatchFormat.WriteHeader(buffer, InternalKey.MaxSequence, uint.MaxValue);
        WriteBatchFormat.ReadHeader(buffer, out ulong first, out uint count);

        Assert.Equal("ffffffffffffff00ffffffff", Hex.Format(buffer));
        Assert.Equal((InternalKey.MaxSequence, uint.MaxValue), (first, count));
    }

    [Theory]
    [InlineData(EntryType.Put, 5, 3, 11)]
    [InlineData(EntryType.Delete, 4, 99, 6)]
    [InlineData(EntryType.Put, 4096, 4194304, 4198407)]
    public void Entry_length_counts_tag_and_slices(EntryType type, int keyLength, int valueLength, int expected)
    {
        Assert.Equal(expected, WriteBatchFormat.GetEntryLength(type, keyLength, valueLength));
    }

    [Fact]
    public void Entry_length_rejects_unknown_types()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => WriteBatchFormat.GetEntryLength((EntryType)2, 1, 0));
    }

    [Fact]
    public void Every_status_has_a_description()
    {
        foreach (WriteBatchStatus status in Enum.GetValues<WriteBatchStatus>())
        {
            Assert.False(string.IsNullOrWhiteSpace(WriteBatchFormat.Describe(status)));
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => WriteBatchFormat.Describe((WriteBatchStatus)99));
    }
}
