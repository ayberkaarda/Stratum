using Stratum.Studio.Services.Formatting;

namespace Stratum.Studio.Tests.Formatting;

public sealed class DisplayFormatTests
{
    [Theory]
    [InlineData(0L, "0")]
    [InlineData(999L, "999")]
    [InlineData(18_442_907L, "18,442,907")]
    [InlineData(-1_234L, "-1,234")]
    public void Count_uses_invariant_group_separators(long value, string expected) =>
        Assert.Equal(expected, DisplayFormat.Count(value));

    [Fact]
    public void Unsigned_count_uses_invariant_group_separators() =>
        Assert.Equal("18,446,744,073,709,551,615", DisplayFormat.Count(ulong.MaxValue));

    [Theory]
    [InlineData(0L, "0 B")]
    [InlineData(412L, "412 B")]
    [InlineData(1023L, "1023 B")]
    [InlineData(1024L, "1 KiB")]
    [InlineData(1229L, "1.2 KiB")]
    [InlineData(22_439_526L, "21.4 MiB")]
    [InlineData(412L * 1024 * 1024, "412 MiB")]
    [InlineData(2_684_354_560L, "2.5 GiB")]
    [InlineData(27_487_790_694_400L, "25 TiB")]
    public void Bytes_use_binary_units_with_one_decimal(long bytes, string expected) =>
        Assert.Equal(expected, DisplayFormat.Bytes(bytes));

    [Fact]
    public void Bytes_of_uses_the_unit_of_the_total()
    {
        Assert.Equal(("21.4", "/32 MiB"), DisplayFormat.BytesOf(22_439_526, 32L * 1024 * 1024));
        Assert.Equal(("0", "/32 MiB"), DisplayFormat.BytesOf(0, 32L * 1024 * 1024));
        Assert.Equal(("0.5", "/1 KiB"), DisplayFormat.BytesOf(512, 1024));
        Assert.Equal(("412", "/1023 B"), DisplayFormat.BytesOf(412, 1023));
    }
}
