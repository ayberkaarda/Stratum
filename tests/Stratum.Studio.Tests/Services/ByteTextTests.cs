using Stratum.Studio.Services.Encoding;
using Stratum.Studio.Tests.Infrastructure;
using Xunit;

namespace Stratum.Studio.Tests.Services;

public sealed class ByteTextTests
{
    [Fact]
    public Task Formats_binary_controls_and_previews() => Headless.RunAsync(() =>
    {
        Assert.False(ByteText.IsValidUtf8([0xc3, 0x28]));
        Assert.Equal("c328", ByteText.Format([0xc3, 0x28], ByteEncoding.Utf8));
        Assert.Equal("a\\x00\\x0ab", ByteText.Format([97, 0, 10, 98], ByteEncoding.Utf8));
        Assert.Equal("abc…", ByteText.Preview("abcdef"u8, ByteEncoding.Utf8, 3));
        HexDumpLine line = Assert.Single(ByteText.HexDump([0, 32, 65, 66, 67, 68, 69, 70, 71, 255]));
        Assert.Equal("00 20 41 42 43 44 45 46  47 ff", line.Hex);
        Assert.Equal(". ABCDEFG.", line.Ascii);
        Assert.Equal(0, line.Offset);
        Assert.Single(ByteText.HexDump(new byte[50], 16));
    });

    [Theory]
    [InlineData("0", "Odd number of hex digits")]
    [InlineData("00 11 2g", "Invalid hex digit 'g' at position 7")]
    public Task Reports_hex_errors(string input, string expected) => Headless.RunAsync(() =>
    {
        Assert.False(ByteText.TryParse(input, ByteEncoding.Hex, out byte[] bytes, out string? error));
        Assert.Empty(bytes); Assert.Equal(expected, error);
    });

    [Fact]
    public Task Parses_hex_and_formats_json() => Headless.RunAsync(() =>
    {
        Assert.True(ByteText.TryParse("7b 22\t61 22 3a 31 7d", ByteEncoding.Hex, out byte[] bytes, out string? error));
        Assert.Null(error); Assert.Equal("{\"a\":1}"u8.ToArray(), bytes);
        Assert.True(ByteText.TryFormatJson(bytes, out string json));
        Assert.Equal("{\n  \"a\": 1\n}", json.Replace("\r\n", "\n", StringComparison.Ordinal));
        Assert.False(ByteText.TryFormatJson("no"u8, out _));
        Assert.False(ByteText.TryFormatJson([255], out _));
        Assert.True(ByteText.TryParse("é", ByteEncoding.Utf8, out bytes, out error));
        Assert.Equal("é"u8.ToArray(), bytes);
    });
}
