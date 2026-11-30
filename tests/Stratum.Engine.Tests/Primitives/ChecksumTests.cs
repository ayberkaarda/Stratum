using System.IO.Hashing;
using Stratum.Engine.Primitives;

namespace Stratum.Engine.Tests.Primitives;

public sealed class ChecksumTests
{
    private const int Seed = 4004;

    private const string DataBlockContents =
        "00 0d 03 61 70 70 6c 65 01 01 00 00 00 00 00 00 72 65 64 "
        + "02 0d 05 72 69 63 6f 74 01 02 00 00 00 00 00 00 61 6d 62 65 72 "
        + "00 00 00 00 01 00 00 00";

    private const string WalPayload =
        "01 00 00 00 00 00 00 00 02 00 00 00 01 05 61 70 70 6c 65 03 72 65 64 00 04 70 65 61 72";

    private const string FilterContents = "0b 68 00 06 80 80 30 20 07";

    [Fact]
    public void Size_IsFixed32() => Assert.Equal(4, Checksum.Size);

    [Fact]
    public void Compute_MatchesFormatReferenceValues()
    {
        Assert.Equal(0x2D06800538D394C2UL, XxHash3.HashToUInt64([], 0));
        Assert.Equal(0x38D394C2U, Checksum.Compute([]));
        Assert.Equal(0x78AF5F94892F3950UL, XxHash3.HashToUInt64("abc"u8, 0));
        Assert.Equal(0x892F3950U, Checksum.Compute("abc"u8));

        byte[] stored = new byte[4];
        FixedWidth.WriteUInt32(stored, Checksum.Compute("abc"u8));
        Assert.Equal(Hex.Parse("50 39 2f 89"), stored);
        FixedWidth.WriteUInt32(stored, Checksum.Compute([]));
        Assert.Equal(Hex.Parse("c2 94 d3 38"), stored);
    }

    [Fact]
    public void Compute_GoldenDataBlockTrailer()
    {
        byte[] contents = Hex.Parse(DataBlockContents);
        Assert.Equal(48, contents.Length);

        Assert.Equal(0x8B2CC172U, Checksum.Compute(contents, (byte)0x00));
        Assert.Equal(0x8B2CC172U, Checksum.Compute(contents, [0x00]));
        Assert.Equal(0x8B2CC172U, Checksum.Compute([.. contents, 0x00]));
    }

    [Fact]
    public void Compute_GoldenWalFragment()
    {
        byte[] payload = Hex.Parse(WalPayload);
        Assert.Equal(29, payload.Length);

        Assert.Equal(0x2D087FEFU, Checksum.Compute((byte)0x01, payload));
        Assert.Equal(0x2D087FEFU, Checksum.Compute([0x01], payload));
        Assert.Equal(0x2D087FEFU, Checksum.Compute([0x01], payload.AsSpan(0, 12), payload.AsSpan(12)));
    }

    [Fact]
    public void Compute_GoldenFilterBlockTrailer()
    {
        byte[] contents = Hex.Parse(FilterContents);

        Assert.Equal(0xEF7D800DU, Checksum.Compute(contents, (byte)0x00));
    }

    [Fact]
    public void Compute_MultiRegionEqualsConcatenationForRandomSplits()
    {
        var random = new Random(Seed);
        for (int iteration = 0; iteration < 500; iteration++)
        {
            byte[] data = new byte[random.Next(0, 3000)];
            random.NextBytes(data);
            int first = random.Next(0, data.Length + 1);
            int second = random.Next(first, data.Length + 1);
            uint expected = (uint)XxHash3.HashToUInt64(data, 0);

            uint two = Checksum.Compute(data.AsSpan(0, first), data.AsSpan(first));
            uint three = Checksum.Compute(data.AsSpan(0, first), data.AsSpan(first, second - first), data.AsSpan(second));
            uint one = Checksum.Compute(data);

            Assert.True(
                one == expected && two == expected && three == expected,
                $"seed {Seed}, iteration {iteration}: length {data.Length}, splits {first}/{second}.");
        }
    }

    [Fact]
    public void Compute_IsConsistentAcrossThreads()
    {
        byte[] payload = Hex.Parse(WalPayload);
        byte[] contents = Hex.Parse(DataBlockContents);
        uint[] results = new uint[8 * 2000];

        Parallel.For(0, results.Length, index =>
        {
            results[index] = index % 2 == 0
                ? Checksum.Compute((byte)0x01, payload)
                : Checksum.Compute(contents, (byte)0x00);
        });

        for (int index = 0; index < results.Length; index++)
        {
            Assert.Equal(index % 2 == 0 ? 0x2D087FEFU : 0x8B2CC172U, results[index]);
        }
    }
}
