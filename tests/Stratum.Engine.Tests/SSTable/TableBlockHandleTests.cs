using System.Buffers;
using Stratum.Engine.Primitives;
using Stratum.Engine.SSTable;
using Stratum.Engine.Tests.Primitives;

namespace Stratum.Engine.Tests.SSTable;

public sealed class TableBlockHandleTests
{
    [Fact]
    public void Encode_MatchesFooterGoldenHandles()
    {
        // FORMAT 9.5: metaindex (4200, 61) and index (4266, 25) encode as e8 20 3d aa 21 19.
        byte[] buffer = new byte[2 * TableBlockHandle.MaxEncodedLength];
        int written = new TableBlockHandle(4200, 61).Encode(buffer);
        written += new TableBlockHandle(4266, 25).Encode(buffer.AsSpan(written));

        Assert.Equal(Hex.Parse("e8 20 3d aa 21 19"), buffer.AsSpan(0, written).ToArray());
    }

    [Theory]
    [InlineData(0UL, 0UL, 2)]
    [InlineData(127UL, 128UL, 3)]
    [InlineData(4266UL, 25UL, 3)]
    [InlineData(ulong.MaxValue, ulong.MaxValue, 20)]
    [InlineData(ulong.MaxValue, 0UL, 11)]
    public void RoundTrip_PreservesValuesAndLength(ulong offset, ulong size, int expectedLength)
    {
        var handle = new TableBlockHandle(offset, size);
        Assert.Equal(expectedLength, handle.EncodedLength);

        byte[] buffer = new byte[TableBlockHandle.MaxEncodedLength];
        Assert.Equal(expectedLength, handle.Encode(buffer));

        Assert.Equal(VarintStatus.Success, TableBlockHandle.TryDecode(buffer, out TableBlockHandle decoded, out int consumed));
        Assert.Equal(handle, decoded);
        Assert.Equal(expectedLength, consumed);

        int position = 0;
        Assert.Equal(handle, TableBlockHandle.Decode(buffer, ref position, "000005.sst", 100));
        Assert.Equal(expectedLength, position);
    }

    [Fact]
    public void Encode_ShortDestination_ThrowsAndWritesNothing()
    {
        var handle = new TableBlockHandle(300, 300);
        byte[] buffer = new byte[3];
        Assert.Throws<ArgumentException>(() => handle.Encode(buffer));
        Assert.Equal(new byte[3], buffer);
    }

    [Fact]
    public void Write_AppendsEncoding()
    {
        var writer = new ArrayBufferWriter<byte>();
        new TableBlockHandle(4200, 61).Write(writer);
        new TableBlockHandle(4266, 25).Write(writer);
        Assert.Equal(Hex.Parse("e8 20 3d aa 21 19"), writer.WrittenSpan.ToArray());
        Assert.Throws<ArgumentNullException>(() => default(TableBlockHandle).Write(null!));
    }

    [Theory]
    [InlineData("", (int)VarintStatus.Truncated, 0)]
    [InlineData("80", (int)VarintStatus.Truncated, 1)]
    [InlineData("05", (int)VarintStatus.Truncated, 1)]
    [InlineData("05 80 80", (int)VarintStatus.Truncated, 3)]
    [InlineData("ff ff ff ff ff ff ff ff ff 02 00", (int)VarintStatus.Overflow, 10)]
    [InlineData("00 ff ff ff ff ff ff ff ff ff 80", (int)VarintStatus.TooLong, 11)]
    public void TryDecode_ReportsMalformedEncodings(string dump, int expected, int expectedConsumed)
    {
        Assert.Equal((VarintStatus)expected, TableBlockHandle.TryDecode(Hex.Parse(dump), out TableBlockHandle handle, out int consumed));
        Assert.Equal(default, handle);
        Assert.Equal(expectedConsumed, consumed);
    }

    [Fact]
    public void Decode_Malformed_ThrowsCorruptionWithFileAndOffset()
    {
        byte[] source = Hex.Parse("00 00 05 80");
        int position = 2;
        StratumCorruptionException error = Assert.Throws<StratumCorruptionException>(
            () => TableBlockHandle.Decode(source, ref position, "000007.sst", 4296));

        Assert.Equal("000007.sst", error.FileName);
        Assert.Equal(4298, error.Offset);
        Assert.Equal(2, position);
    }

    [Fact]
    public void Decode_InvalidArguments_Throw()
    {
        byte[] source = Hex.Parse("01 02");
        int beyond = 3;
        Assert.Throws<ArgumentOutOfRangeException>(() => TableBlockHandle.Decode(source, ref beyond, "000001.sst", 0));
        int negative = -1;
        Assert.Throws<ArgumentOutOfRangeException>(() => TableBlockHandle.Decode(source, ref negative, "000001.sst", 0));
        int start = 0;
        Assert.Throws<ArgumentOutOfRangeException>(() => TableBlockHandle.Decode(source, ref start, "000001.sst", -1));
    }

    [Fact]
    public void Decode_AtEndOfSource_IsTruncatedCorruption()
    {
        byte[] source = Hex.Parse("01 02");
        int end = 2;
        StratumCorruptionException error = Assert.Throws<StratumCorruptionException>(
            () => TableBlockHandle.Decode(source, ref end, "000001.sst", 10));
        Assert.Equal(12, error.Offset);
    }

    [Theory]
    [InlineData(0UL, 0UL, 5L, true)]
    [InlineData(0UL, 0UL, 4L, false)]
    [InlineData(4266UL, 25UL, 4296L, true)]
    [InlineData(4266UL, 26UL, 4296L, false)]
    [InlineData(4267UL, 25UL, 4296L, false)]
    [InlineData(0UL, 4291UL, 4296L, true)]
    [InlineData(ulong.MaxValue, 1UL, long.MaxValue, false)]
    [InlineData(1UL, ulong.MaxValue, long.MaxValue, false)]
    [InlineData(0UL, 0UL, -1L, false)]
    [InlineData(0UL, (ulong)long.MaxValue - 5, long.MaxValue, true)]
    public void IsWithin_AppliesFooterBoundWithoutOverflow(ulong offset, ulong size, long footerOffset, bool expected) =>
        Assert.Equal(expected, new TableBlockHandle(offset, size).IsWithin(footerOffset));

    [Fact]
    public void Format_ConstantsMatchSpecification()
    {
        Assert.Equal(20, TableBlockHandle.MaxEncodedLength);
        Assert.Equal(52, TableFormat.FooterSize);
        Assert.Equal(40, TableFormat.FooterHandlesSize);
        Assert.Equal(5, TableFormat.BlockTrailerSize);
        Assert.Equal(1U, TableFormat.FormatVersion);

        byte[] magic = new byte[8];
        FixedWidth.WriteUInt64(magic, TableFormat.Magic);
        Assert.Equal("STRATSST"u8.ToArray(), magic);

        Assert.Equal(8388608, TableFormat.MaxDataBlockContents);
        Assert.Equal(1073741824, TableFormat.MaxMetaBlockContents);
        Assert.Equal(1073741824, TableFormat.MaxFilterBlockContents);
        Assert.Equal(16, TableFormat.DataRestartInterval);
        Assert.Equal(1, TableFormat.MetaRestartInterval);

        Assert.True(TableFormat.KeyFilterName.SequenceCompareTo(TableFormat.PrefixFilterName) < 0);
        Assert.True(TableFormat.PrefixFilterName.SequenceCompareTo(TableFormat.PropertiesName) < 0);
        Assert.Equal("filter.key.xxh3"u8.ToArray(), TableFormat.KeyFilterName.ToArray());
        Assert.Equal("filter.prefix.xxh3"u8.ToArray(), TableFormat.PrefixFilterName.ToArray());
        Assert.Equal("properties"u8.ToArray(), TableFormat.PropertiesName.ToArray());
    }
}
