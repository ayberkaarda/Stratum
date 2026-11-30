using System.Buffers;
using Stratum.Engine.Primitives;

namespace Stratum.Engine.Tests.Primitives;

public sealed class VarintTests
{
    private const int Seed = 20261130;

    public static TheoryData<ulong, string> Golden64 => new()
    {
        { 0UL, "00" },
        { 1UL, "01" },
        { 127UL, "7f" },
        { 128UL, "80 01" },
        { 300UL, "ac 02" },
        { 1234UL, "d2 09" },
        { 4200UL, "e8 20" },
        { 4266UL, "aa 21" },
        { 16383UL, "ff 7f" },
        { 16384UL, "80 80 01" },
        { uint.MaxValue, "ff ff ff ff 0f" },
        { 1UL << 32, "80 80 80 80 10" },
        { 1UL << 63, "80 80 80 80 80 80 80 80 80 01" },
        { ulong.MaxValue, "ff ff ff ff ff ff ff ff ff 01" },
    };

    public static TheoryData<uint, string> Golden32 => new()
    {
        { 0U, "00" },
        { 127U, "7f" },
        { 128U, "80 01" },
        { 300U, "ac 02" },
        { 4266U, "aa 21" },
        { 1U << 28, "80 80 80 80 01" },
        { uint.MaxValue, "ff ff ff ff 0f" },
    };

    [Theory]
    [MemberData(nameof(Golden32))]
    public void Write32_EmitsMinimalGoldenEncoding(uint value, string hex)
    {
        byte[] expected = Hex.Parse(hex);
        Span<byte> buffer = stackalloc byte[Varint.MaxLength32];

        int written = Varint.Write(buffer, value);

        Assert.Equal(expected, buffer[..written].ToArray());
        Assert.Equal(expected.Length, Varint.GetLength(value));

        var writer = new ArrayBufferWriter<byte>();
        Varint.Write(writer, value);
        Assert.Equal(expected, writer.WrittenSpan.ToArray());
    }

    [Theory]
    [MemberData(nameof(Golden64))]
    public void Write64_EmitsMinimalGoldenEncoding(ulong value, string hex)
    {
        byte[] expected = Hex.Parse(hex);
        Span<byte> buffer = stackalloc byte[Varint.MaxLength64];

        int written = Varint.Write(buffer, value);

        Assert.Equal(expected, buffer[..written].ToArray());
        Assert.Equal(expected.Length, Varint.GetLength(value));

        var writer = new ArrayBufferWriter<byte>();
        Varint.Write(writer, value);
        Assert.Equal(expected, writer.WrittenSpan.ToArray());
    }

    [Theory]
    [MemberData(nameof(Golden32))]
    public void Read32_DecodesGoldenEncoding(uint expected, string hex)
    {
        byte[] encoded = Hex.Parse(hex);

        Assert.Equal(VarintStatus.Success, Varint.TryRead(encoded, out uint value, out int consumed));
        Assert.Equal(expected, value);
        Assert.Equal(encoded.Length, consumed);
    }

    [Theory]
    [MemberData(nameof(Golden64))]
    public void Read64_DecodesGoldenEncoding(ulong expected, string hex)
    {
        byte[] encoded = Hex.Parse(hex);

        Assert.Equal(VarintStatus.Success, Varint.TryRead(encoded, out ulong value, out int consumed));
        Assert.Equal(expected, value);
        Assert.Equal(encoded.Length, consumed);
    }

    [Fact]
    public void Read_StopsAtTheFirstTerminalByte()
    {
        byte[] encoded = Hex.Parse("ac 02 ff ff");

        Assert.Equal(VarintStatus.Success, Varint.TryRead(encoded, out uint value32, out int consumed32));
        Assert.Equal(VarintStatus.Success, Varint.TryRead(encoded, out ulong value64, out int consumed64));
        Assert.Equal(300U, value32);
        Assert.Equal(300UL, value64);
        Assert.Equal(2, consumed32);
        Assert.Equal(2, consumed64);
    }

    [Theory]
    [InlineData("80 00", 0U, 2)]
    [InlineData("ff 00", 127U, 2)]
    [InlineData("80 80 80 80 00", 0U, 5)]
    [InlineData("81 80 80 80 00", 1U, 5)]
    [InlineData("ff ff ff ff 00", 0x0FFFFFFFU, 5)]
    public void Read32_AcceptsNonMinimalEncodingsWithinLimits(string hex, uint expected, int length)
    {
        Assert.Equal(VarintStatus.Success, Varint.TryRead(Hex.Parse(hex), out uint value, out int consumed));
        Assert.Equal(expected, value);
        Assert.Equal(length, consumed);
    }

    [Theory]
    [InlineData("80 00", 0UL, 2)]
    [InlineData("80 80 80 80 80 80 80 80 80 00", 0UL, 10)]
    [InlineData("ff ff ff ff ff ff ff ff ff 00", 0x7FFFFFFFFFFFFFFFUL, 10)]
    public void Read64_AcceptsNonMinimalEncodingsWithinLimits(string hex, ulong expected, int length)
    {
        Assert.Equal(VarintStatus.Success, Varint.TryRead(Hex.Parse(hex), out ulong value, out int consumed));
        Assert.Equal(expected, value);
        Assert.Equal(length, consumed);
    }

    [Theory]
    [InlineData("", (int)VarintStatus.Truncated, 0)]
    [InlineData("80", (int)VarintStatus.Truncated, 1)]
    [InlineData("ff ff", (int)VarintStatus.Truncated, 2)]
    [InlineData("80 80 80 80", (int)VarintStatus.Truncated, 4)]
    [InlineData("80 80 80 80 80", (int)VarintStatus.TooLong, 5)]
    [InlineData("80 80 80 80 80 00", (int)VarintStatus.TooLong, 5)]
    [InlineData("ff ff ff ff 8f 01", (int)VarintStatus.TooLong, 5)]
    [InlineData("ff ff ff ff 10", (int)VarintStatus.Overflow, 5)]
    [InlineData("80 80 80 80 10", (int)VarintStatus.Overflow, 5)]
    [InlineData("ff ff ff ff 7f", (int)VarintStatus.Overflow, 5)]
    public void Read32_RejectsMalformedEncodings(string hex, int expected, int examined)
    {
        Assert.Equal((VarintStatus)expected, Varint.TryRead(Hex.Parse(hex), out uint value, out int consumed));
        Assert.Equal(0U, value);
        Assert.Equal(examined, consumed);
    }

    [Theory]
    [InlineData("", (int)VarintStatus.Truncated, 0)]
    [InlineData("ff", (int)VarintStatus.Truncated, 1)]
    [InlineData("ff ff ff ff ff ff ff ff ff", (int)VarintStatus.Truncated, 9)]
    [InlineData("80 80 80 80 80 80 80 80 80 80", (int)VarintStatus.TooLong, 10)]
    [InlineData("ff ff ff ff ff ff ff ff ff 81 00", (int)VarintStatus.TooLong, 10)]
    [InlineData("ff ff ff ff ff ff ff ff ff 02", (int)VarintStatus.Overflow, 10)]
    [InlineData("80 80 80 80 80 80 80 80 80 7f", (int)VarintStatus.Overflow, 10)]
    public void Read64_RejectsMalformedEncodings(string hex, int expected, int examined)
    {
        Assert.Equal((VarintStatus)expected, Varint.TryRead(Hex.Parse(hex), out ulong value, out int consumed));
        Assert.Equal(0UL, value);
        Assert.Equal(examined, consumed);
    }

    [Fact]
    public void TryWrite_LeavesShortDestinationUntouched()
    {
        byte[] buffer = [0xAA, 0xAA, 0xAA, 0xAA];

        Assert.False(Varint.TryWrite(buffer, uint.MaxValue, out int written32));
        Assert.False(Varint.TryWrite(buffer.AsSpan(0, 1), 128UL, out int written64));

        Assert.Equal(0, written32);
        Assert.Equal(0, written64);
        Assert.All(buffer, b => Assert.Equal(0xAA, b));
        Assert.True(Varint.TryWrite(buffer.AsSpan(0, 2), 128U, out int written));
        Assert.Equal(2, written);
    }

    [Fact]
    public void Write_ThrowsWhenDestinationIsTooShort()
    {
        Assert.Throws<ArgumentException>("destination", () => Varint.Write(new byte[4], uint.MaxValue));
        Assert.Throws<ArgumentException>("destination", () => Varint.Write(new byte[9], ulong.MaxValue));
        Assert.Throws<ArgumentException>("destination", () => Varint.Write(Span<byte>.Empty, 0U));
    }

    [Fact]
    public void Write_RejectsNullWriter()
    {
        Assert.Throws<ArgumentNullException>("writer", () => Varint.Write((IBufferWriter<byte>)null!, 1U));
        Assert.Throws<ArgumentNullException>("writer", () => Varint.Write((IBufferWriter<byte>)null!, 1UL));
        Assert.Throws<ArgumentNullException>("writer", () => Varint.WriteSlice((IBufferWriter<byte>)null!, [1]));
    }

    [Fact]
    public void ReadAtOffset_AdvancesPastEachValue()
    {
        byte[] encoded = Hex.Parse("02 04 03 06 04 02 07 00 05 d2 09");
        int offset = 0;
        var values = new List<ulong>();
        while (offset < encoded.Length)
        {
            values.Add(Varint.ReadUInt64(encoded, ref offset));
        }

        Assert.Equal([2UL, 4, 3, 6, 4, 2, 7, 0, 5, 1234], values);

        offset = 9;
        Assert.Equal(1234U, Varint.ReadUInt32(encoded, ref offset));
        Assert.Equal(encoded.Length, offset);
    }

    [Fact]
    public void ReadAtOffset_ReportsCorruptionWithBufferOffsetAndKeepsOffset()
    {
        byte[] encoded = Hex.Parse("01 ff ff ff ff 10");
        int offset = 1;

        StratumCorruptionException error32 = Assert.Throws<StratumCorruptionException>(
            () => Varint.ReadUInt32(encoded, ref offset));
        Assert.Equal(1, offset);
        Assert.Contains("varint32", error32.Message, StringComparison.Ordinal);
        Assert.Contains("offset 1", error32.Message, StringComparison.Ordinal);
        Assert.Contains("out of range", error32.Message, StringComparison.Ordinal);
        Assert.Null(error32.FileName);
        Assert.Null(error32.Offset);

        Assert.Equal(0x10FFFFFFFUL, Varint.ReadUInt64(encoded, ref offset));
        Assert.Equal(6, offset);

        encoded = Hex.Parse("01 ff ff");
        offset = 1;
        StratumCorruptionException error64 = Assert.Throws<StratumCorruptionException>(
            () => Varint.ReadUInt64(encoded, ref offset));
        Assert.Equal(1, offset);
        Assert.Contains("varint64", error64.Message, StringComparison.Ordinal);
        Assert.Contains("truncated", error64.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ReadAtOffset_RejectsOffsetOutsideBuffer()
    {
        byte[] encoded = [0x01];
        int beyond = 2;
        int negative = -1;

        Assert.Throws<ArgumentOutOfRangeException>("offset", () => Varint.ReadUInt32(encoded, ref beyond));
        Assert.Throws<ArgumentOutOfRangeException>("offset", () => Varint.ReadUInt64(encoded, ref negative));
        Assert.Throws<ArgumentOutOfRangeException>("offset", () => Varint.ReadSlice(encoded, ref beyond, 10));

        int end = 1;
        Assert.Throws<StratumCorruptionException>(() => Varint.ReadUInt32(encoded, ref end));
    }

    [Fact]
    public void RoundTrip_RandomValuesOfEveryWidth()
    {
        var random = new Random(Seed);
        Span<byte> buffer = stackalloc byte[Varint.MaxLength64];
        for (int iteration = 0; iteration < 20_000; iteration++)
        {
            int bits = random.Next(0, 65);
            ulong value = bits == 0 ? 0 : (ulong)random.NextInt64() >> (64 - bits) | (1UL << (bits - 1));

            int written = Varint.Write(buffer, value);
            VarintStatus status = Varint.TryRead(buffer[..written], out ulong decoded, out int consumed);
            Assert.True(
                status == VarintStatus.Success && decoded == value && consumed == written
                    && written == Varint.GetLength(value) && written == Math.Max(1, (bits + 6) / 7),
                $"seed {Seed}, iteration {iteration}: value {value} encoded as {Hex.Format(buffer[..written])}.");

            uint narrow = (uint)value;
            written = Varint.Write(buffer, narrow);
            status = Varint.TryRead(buffer[..written], out uint decoded32, out consumed);
            Assert.True(
                status == VarintStatus.Success && decoded32 == narrow && consumed == written,
                $"seed {Seed}, iteration {iteration}: value {narrow} encoded as {Hex.Format(buffer[..written])}.");

            Assert.True(
                Varint.TryRead(buffer[..(written - 1)], out uint _, out int _) == VarintStatus.Truncated,
                $"seed {Seed}, iteration {iteration}: truncation of {narrow} not detected.");
        }
    }

    [Fact]
    public void Slice_GoldenComparerNameEncoding()
    {
        byte[] name = "stratum.bytewise"u8.ToArray();
        byte[] expected = Hex.Parse("10 73 74 72 61 74 75 6d 2e 62 79 74 65 77 69 73 65");

        var writer = new ArrayBufferWriter<byte>();
        Varint.WriteSlice(writer, name);
        Assert.Equal(expected, writer.WrittenSpan.ToArray());

        byte[] buffer = new byte[expected.Length];
        Assert.Equal(expected.Length, Varint.WriteSlice(buffer, name));
        Assert.Equal(expected, buffer);
        Assert.Equal(expected.Length, Varint.GetSliceLength(name.Length));

        Assert.Equal(
            VarintStatus.Success,
            Varint.TryReadSlice(expected, 255, out ReadOnlySpan<byte> payload, out int consumed));
        Assert.Equal(name, payload.ToArray());
        Assert.Equal(expected.Length, consumed);
    }

    [Fact]
    public void Slice_EmptyPayloadIsSingleZeroByte()
    {
        var writer = new ArrayBufferWriter<byte>();
        Varint.WriteSlice(writer, []);

        Assert.Equal([0x00], writer.WrittenSpan.ToArray());
        Assert.Equal(VarintStatus.Success, Varint.TryReadSlice([0x00], 0, out ReadOnlySpan<byte> payload, out int consumed));
        Assert.True(payload.IsEmpty);
        Assert.Equal(1, consumed);
    }

    [Theory]
    [InlineData("", 10, (int)VarintStatus.Truncated, 0)]
    [InlineData("03 61 62", 10, (int)VarintStatus.Truncated, 1)]
    [InlineData("03 61 62 63", 2, (int)VarintStatus.LengthOutOfRange, 1)]
    [InlineData("ff ff ff ff 0f", int.MaxValue, (int)VarintStatus.LengthOutOfRange, 5)]
    [InlineData("fe ff ff ff 07", int.MaxValue, (int)VarintStatus.Truncated, 5)]
    [InlineData("ff ff ff ff 8f", 10, (int)VarintStatus.TooLong, 5)]
    [InlineData("ff ff ff ff 10", 10, (int)VarintStatus.Overflow, 5)]
    public void Slice_RejectsMalformedInput(string hex, int maxLength, int expected, int examined)
    {
        VarintStatus status = Varint.TryReadSlice(Hex.Parse(hex), maxLength, out ReadOnlySpan<byte> payload, out int consumed);

        Assert.Equal((VarintStatus)expected, status);
        Assert.True(payload.IsEmpty);
        Assert.Equal(examined, consumed);
    }

    [Fact]
    public void ReadSlice_AdvancesOrReportsCorruption()
    {
        byte[] encoded = Hex.Parse("02 61 62 01 63 05 64");
        int offset = 0;

        Assert.Equal("ab"u8.ToArray(), Varint.ReadSlice(encoded, ref offset, 2).ToArray());
        Assert.Equal("c"u8.ToArray(), Varint.ReadSlice(encoded, ref offset, 2).ToArray());
        Assert.Equal(5, offset);

        StratumCorruptionException error = Assert.Throws<StratumCorruptionException>(
            () => Varint.ReadSlice(encoded, ref offset, 10));
        Assert.Equal(5, offset);
        Assert.Contains("slice at buffer offset 5: truncated", error.Message, StringComparison.Ordinal);

        offset = 0;
        error = Assert.Throws<StratumCorruptionException>(() => Varint.ReadSlice(encoded, ref offset, 1));
        Assert.Contains("length exceeds", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Slice_ValidatesArguments()
    {
        Assert.Throws<ArgumentOutOfRangeException>("payloadLength", () => Varint.GetSliceLength(-1));
        Assert.Throws<ArgumentOutOfRangeException>("maxLength", () => Varint.TryReadSlice([0], -1, out _, out _));
        Assert.Throws<ArgumentException>("destination", () => Varint.WriteSlice(new byte[3], [1, 2, 3]));
        Assert.Equal(int.MaxValue, Varint.GetSliceLength(int.MaxValue - 5));
        Assert.Throws<ArgumentOutOfRangeException>("payloadLength", () => Varint.GetSliceLength(int.MaxValue - 4));
    }

    [Theory]
    [InlineData((int)VarintStatus.Success, "valid")]
    [InlineData((int)VarintStatus.Truncated, "truncated")]
    [InlineData((int)VarintStatus.TooLong, "longer than the maximum encoded length")]
    [InlineData((int)VarintStatus.Overflow, "out of range for its type")]
    [InlineData((int)VarintStatus.LengthOutOfRange, "length exceeds the permitted maximum")]
    public void Describe_NamesEveryStatus(int status, string expected) =>
        Assert.Equal(expected, Varint.Describe((VarintStatus)status));

    [Fact]
    public void Describe_RejectsUndefinedStatus() =>
        Assert.Throws<ArgumentOutOfRangeException>("status", () => Varint.Describe((VarintStatus)99));
}
