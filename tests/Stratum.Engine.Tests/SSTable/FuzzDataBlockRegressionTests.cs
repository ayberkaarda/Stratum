using Stratum.Engine.Primitives;
using Stratum.Engine.SSTable;

namespace Stratum.Engine.Tests.SSTable;

public sealed class FuzzDataBlockRegressionTests
{
    [Fact]
    public void Validate_RejectsShortInternalKeyWithTypedCorruption()
    {
        byte[] input = Convert.FromHexString("000505627261766F010200004000000076616C75650000000001000000");

        StratumCorruptionException error = Assert.Throws<StratumCorruptionException>(() =>
            BlockReader.Open(input, "fuzz-data-block", 0).Validate(null, true));

        Assert.Equal("fuzz-data-block", error.FileName);
    }
}
