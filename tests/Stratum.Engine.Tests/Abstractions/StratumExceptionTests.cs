namespace Stratum.Engine.Tests.Abstractions;

public sealed class StratumExceptionTests
{
    [Theory]
    [InlineData(StratumErrorCode.Io)]
    [InlineData(StratumErrorCode.IdentityMismatch)]
    [InlineData(StratumErrorCode.BackgroundFailure)]
    [InlineData(StratumErrorCode.SequenceExhausted)]
    [InlineData(StratumErrorCode.ReadOnly)]
    [InlineData(StratumErrorCode.Disposed)]
    public void Base_CarriesGeneralCodes(StratumErrorCode code)
    {
        IOException cause = new("device error");
        StratumException error = new(code, "failure", cause);

        Assert.Equal(code, error.Code);
        Assert.Equal("failure", error.Message);
        Assert.Same(cause, error.InnerException);
    }

    [Theory]
    [InlineData(StratumErrorCode.Locked)]
    [InlineData(StratumErrorCode.Corruption)]
    [InlineData((StratumErrorCode)99)]
    public void Base_RejectsSpecializedAndUndefinedCodes(StratumErrorCode code)
    {
        Assert.Throws<ArgumentOutOfRangeException>(nameof(code), () => new StratumException(code, "failure"));
    }

    [Fact]
    public void Codes_AreStable()
    {
        Assert.Equal(
            ["Locked", "Corruption", "Io", "IdentityMismatch", "BackgroundFailure", "SequenceExhausted", "ReadOnly", "Disposed"],
            Enum.GetNames<StratumErrorCode>());
    }

    [Fact]
    public void DatabaseLocked_SpecializesTheBase()
    {
        DatabaseLockedException error = new("held by another process");

        StratumException general = Assert.IsAssignableFrom<StratumException>(error);
        Assert.Equal(StratumErrorCode.Locked, general.Code);
        Assert.Null(error.InnerException);
    }

    [Fact]
    public void Corruption_CarriesRelativeFileNameAndOffset()
    {
        StratumCorruptionException error = new("checksum mismatch", "000007.sst", 4096);

        Assert.Equal(StratumErrorCode.Corruption, ((StratumException)error).Code);
        Assert.Equal("000007.sst", error.FileName);
        Assert.Equal(4096, error.Offset);
    }

    [Fact]
    public void Corruption_AllowsUnknownLocation()
    {
        StratumCorruptionException error = new("malformed compressed block");

        Assert.Null(error.FileName);
        Assert.Null(error.Offset);
    }

    [Fact]
    public void Corruption_RejectsRootedOrEmptyFileNames()
    {
        string rooted = Path.Combine(Path.GetPathRoot(Environment.CurrentDirectory)!, "db", "000001.log");

        Assert.Throws<ArgumentException>("fileName", () => new StratumCorruptionException("bad", rooted, 0));
        Assert.Throws<ArgumentException>("fileName", () => new StratumCorruptionException("bad", string.Empty, 0));
    }

    [Fact]
    public void Corruption_RejectsNegativeOffset()
    {
        Assert.Throws<ArgumentOutOfRangeException>("offset", () => new StratumCorruptionException("bad", "CURRENT", -1));
    }
}
