using System.Text;
using Stratum.Engine.IO;

namespace Stratum.Engine.Tests.IO;

public sealed class DatabaseFileNamesTests
{
    [Theory]
    [InlineData("LOCK", DatabaseFileKind.Lock, 0)]
    [InlineData("CURRENT", DatabaseFileKind.Current, 0)]
    [InlineData("000001.log", DatabaseFileKind.Log, 1)]
    [InlineData("1234567.sst", DatabaseFileKind.Table, 1234567)]
    [InlineData("MANIFEST-9223372036854775807", DatabaseFileKind.Manifest, long.MaxValue)]
    [InlineData("0000000000000000000000001.dbtmp", DatabaseFileKind.Temporary, 1)]
    public void Recognizes_exact_names(string name, object expectedKind, long expectedNumber)
    {
        Assert.True(DatabaseFileNames.TryParse(name, out DatabaseFileKind kind, out long number));
        Assert.Equal((DatabaseFileKind)expectedKind, kind);
        Assert.Equal(expectedNumber, number);
    }

    [Theory]
    [InlineData("lock")]
    [InlineData("CURRENT\n")]
    [InlineData("000000.log")]
    [InlineData("00001.log")]
    [InlineData("+000001.log")]
    [InlineData("000001.LOG")]
    [InlineData("000001.sst.extra")]
    [InlineData("MANIFEST-9223372036854775808")]
    [InlineData("MANIFEST-00000\u0661")]
    [InlineData("dir/000001.log")]
    [InlineData("000001.dbtmp/")]
    public void Rejects_unrecognized_names(string name)
    {
        Assert.False(DatabaseFileNames.TryParse(name, out DatabaseFileKind kind, out long number));
        Assert.Equal(DatabaseFileKind.Unknown, kind);
        Assert.Equal(0, number);
    }

    [Fact]
    public void Formats_numbers_without_truncation()
    {
        Assert.Equal("000001.log", DatabaseFileNames.Log(1));
        Assert.Equal("1234567.sst", DatabaseFileNames.Table(1234567));
        Assert.Equal("MANIFEST-000001", DatabaseFileNames.Manifest(1));
        Assert.Equal("9223372036854775807.dbtmp", DatabaseFileNames.Temporary(long.MaxValue));
        Assert.Throws<ArgumentOutOfRangeException>(() => DatabaseFileNames.Log(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => DatabaseFileNames.Table(-1));
    }

}
