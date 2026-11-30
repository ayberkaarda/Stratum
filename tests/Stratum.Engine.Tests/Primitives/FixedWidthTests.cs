using System.Buffers;
using Stratum.Engine.Primitives;

namespace Stratum.Engine.Tests.Primitives;

public sealed class FixedWidthTests
{
    [Fact]
    public void Sizes_MatchTheFormat()
    {
        Assert.Equal(2, FixedWidth.Size16);
        Assert.Equal(4, FixedWidth.Size32);
        Assert.Equal(8, FixedWidth.Size64);
    }

    [Theory]
    [InlineData((ushort)29, "1d 00")]
    [InlineData((ushort)0x1234, "34 12")]
    [InlineData(ushort.MaxValue, "ff ff")]
    public void UInt16_IsLittleEndian(ushort value, string hex)
    {
        byte[] expected = Hex.Parse(hex);
        byte[] buffer = new byte[2];
        FixedWidth.WriteUInt16(buffer, value);
        Assert.Equal(expected, buffer);

        var writer = new ArrayBufferWriter<byte>();
        FixedWidth.WriteUInt16(writer, value);
        Assert.Equal(expected, writer.WrittenSpan.ToArray());

        Assert.Equal(value, FixedWidth.ReadUInt16(expected));
    }

    [Theory]
    [InlineData(1U, "01 00 00 00")]
    [InlineData(0x38D394C2U, "c2 94 d3 38")]
    [InlineData(0x8B2CC172U, "72 c1 2c 8b")]
    [InlineData(0x2D087FEFU, "ef 7f 08 2d")]
    public void UInt32_IsLittleEndian(uint value, string hex)
    {
        byte[] expected = Hex.Parse(hex);
        byte[] buffer = new byte[4];
        FixedWidth.WriteUInt32(buffer, value);
        Assert.Equal(expected, buffer);

        var writer = new ArrayBufferWriter<byte>();
        FixedWidth.WriteUInt32(writer, value);
        Assert.Equal(expected, writer.WrittenSpan.ToArray());

        Assert.Equal(value, FixedWidth.ReadUInt32(expected));
    }

    [Theory]
    [InlineData(1UL, "01 00 00 00 00 00 00 00")]
    [InlineData(0x101UL, "01 01 00 00 00 00 00 00")]
    [InlineData(0xFFFFFFFFFFFFFF01UL, "01 ff ff ff ff ff ff ff")]
    [InlineData(0x0102030405060708UL, "08 07 06 05 04 03 02 01")]
    public void UInt64_IsLittleEndian(ulong value, string hex)
    {
        byte[] expected = Hex.Parse(hex);
        byte[] buffer = new byte[8];
        FixedWidth.WriteUInt64(buffer, value);
        Assert.Equal(expected, buffer);

        var writer = new ArrayBufferWriter<byte>();
        FixedWidth.WriteUInt64(writer, value);
        Assert.Equal(expected, writer.WrittenSpan.ToArray());

        Assert.Equal(value, FixedWidth.ReadUInt64(expected));
    }

    [Fact]
    public void ReadAtOffset_DecodesGoldenFragmentHeaderAndRecordPrefix()
    {
        byte[] fragment = Hex.Parse("ef 7f 08 2d 1d 00 01 01 00 00 00 00 00 00 00 02 00 00 00");
        int offset = 0;

        Assert.Equal(0x2D087FEFU, FixedWidth.ReadUInt32(fragment, ref offset));
        Assert.Equal((ushort)29, FixedWidth.ReadUInt16(fragment, ref offset));
        offset++;
        Assert.Equal(1UL, FixedWidth.ReadUInt64(fragment, ref offset));
        Assert.Equal(2U, FixedWidth.ReadUInt32(fragment, ref offset));
        Assert.Equal(fragment.Length, offset);
    }

    [Fact]
    public void ReadAtOffset_ReportsTruncationAsCorruptionAndKeepsOffset()
    {
        byte[] buffer = [1, 2, 3, 4, 5, 6, 7];
        int offset = 6;

        StratumCorruptionException error16 = Assert.Throws<StratumCorruptionException>(
            () => FixedWidth.ReadUInt16(buffer, ref offset));
        Assert.Equal("Truncated fixed16 at buffer offset 6: 1 of 2 byte(s) present.", error16.Message);
        Assert.Equal(6, offset);

        offset = 4;
        StratumCorruptionException error32 = Assert.Throws<StratumCorruptionException>(
            () => FixedWidth.ReadUInt32(buffer, ref offset));
        Assert.Contains("fixed32", error32.Message, StringComparison.Ordinal);

        offset = 0;
        StratumCorruptionException error64 = Assert.Throws<StratumCorruptionException>(
            () => FixedWidth.ReadUInt64(buffer, ref offset));
        Assert.Equal("Truncated fixed64 at buffer offset 0: 7 of 8 byte(s) present.", error64.Message);
        Assert.Equal(0, offset);

        offset = 7;
        Assert.Throws<StratumCorruptionException>(() => FixedWidth.ReadUInt16(buffer, ref offset));
    }

    [Fact]
    public void ReadAtOffset_RejectsOffsetOutsideBuffer()
    {
        byte[] buffer = new byte[8];
        int beyond = 9;
        int negative = -1;

        Assert.Throws<ArgumentOutOfRangeException>("offset", () => FixedWidth.ReadUInt64(buffer, ref beyond));
        Assert.Throws<ArgumentOutOfRangeException>("offset", () => FixedWidth.ReadUInt32(buffer, ref negative));
    }

    [Fact]
    public void DirectAccess_RejectsShortBuffers()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => FixedWidth.ReadUInt16(new byte[1]));
        Assert.Throws<ArgumentOutOfRangeException>(() => FixedWidth.ReadUInt32(new byte[3]));
        Assert.Throws<ArgumentOutOfRangeException>(() => FixedWidth.ReadUInt64(new byte[7]));
        Assert.Throws<ArgumentOutOfRangeException>(() => FixedWidth.WriteUInt16(new byte[1], 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => FixedWidth.WriteUInt32(new byte[3], 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => FixedWidth.WriteUInt64(new byte[7], 1));
    }

    [Fact]
    public void WriterOverloads_RejectNullWriter()
    {
        Assert.Throws<ArgumentNullException>("writer", () => FixedWidth.WriteUInt16((IBufferWriter<byte>)null!, 1));
        Assert.Throws<ArgumentNullException>("writer", () => FixedWidth.WriteUInt32((IBufferWriter<byte>)null!, 1));
        Assert.Throws<ArgumentNullException>("writer", () => FixedWidth.WriteUInt64((IBufferWriter<byte>)null!, 1));
    }

    [Fact]
    public void Fields_AreUnaligned()
    {
        byte[] buffer = new byte[1 + 2 + 4 + 8];
        FixedWidth.WriteUInt16(buffer.AsSpan(1), 0xBEEF);
        FixedWidth.WriteUInt32(buffer.AsSpan(3), 0xDEADBEEF);
        FixedWidth.WriteUInt64(buffer.AsSpan(7), 0x0123456789ABCDEF);

        int offset = 1;
        Assert.Equal((ushort)0xBEEF, FixedWidth.ReadUInt16(buffer, ref offset));
        Assert.Equal(0xDEADBEEFU, FixedWidth.ReadUInt32(buffer, ref offset));
        Assert.Equal(0x0123456789ABCDEFUL, FixedWidth.ReadUInt64(buffer, ref offset));
        Assert.Equal(buffer.Length, offset);
    }
}
