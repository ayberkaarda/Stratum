using System.IO.Hashing;
using Stratum.Engine.Primitives;

namespace Stratum.Engine.Tests.Primitives;

public sealed class HashingTests
{
    [Theory]
    [InlineData("apple", 0x517A430DCF1F8A00UL, 0xCF1F8A00U, 0x517A430DU)]
    [InlineData("apricot", 0xCAB92FF236779243UL, 0x36779243U, 0xCAB92FF2U)]
    public void BloomHash_SplitsGoldenXxHash3(string key, ulong hash, uint expectedH1, uint expectedH2)
    {
        byte[] bytes = System.Text.Encoding.ASCII.GetBytes(key);

        Assert.Equal(hash, Hashing.Hash64(bytes));
        Hashing.BloomHash(bytes, out uint h1, out uint h2);
        Assert.Equal(expectedH1, h1);
        Assert.Equal(expectedH2, h2);
    }

    [Theory]
    [InlineData("apple", new ulong[] { 0, 13, 26, 39, 52, 1, 14 })]
    [InlineData("apricot", new ulong[] { 3, 53, 39, 25, 11, 61, 47 })]
    public void ProbeBit_MatchesGoldenBitPositions(string key, ulong[] expected)
    {
        Hashing.BloomHash(System.Text.Encoding.ASCII.GetBytes(key), out uint h1, out uint h2);

        ulong[] positions = new ulong[expected.Length];
        for (uint probe = 0; probe < positions.Length; probe++)
        {
            positions[probe] = Hashing.ProbeBit(h1, h2, probe, 64);
        }

        Assert.Equal(expected, positions);
    }

    [Fact]
    public void ProbeBits_ReproduceGoldenFilterBlock()
    {
        const int ProbeCount = 7;
        const ulong BitCount = 64;
        byte[] block = new byte[(BitCount / 8) + 1];
        foreach (string key in new[] { "apple", "apricot" })
        {
            Hashing.BloomHash(System.Text.Encoding.ASCII.GetBytes(key), out uint h1, out uint h2);
            for (uint probe = 0; probe < ProbeCount; probe++)
            {
                ulong bit = Hashing.ProbeBit(h1, h2, probe, BitCount);
                block[bit >> 3] |= (byte)(1 << (int)(bit & 7));
            }
        }

        block[^1] = ProbeCount;

        Assert.Equal(Hex.Parse("0b 68 00 06 80 80 30 20 07"), block);
        Assert.Equal(0xEF7D800DU, Checksum.Compute(block, (byte)0x00));
    }

    [Fact]
    public void ProbeBit_UsesWrapping32BitArithmetic()
    {
        Assert.Equal((ulong)(unchecked(0xFFFFFFF0U + (3U * 0x80000001U)) % 1000U), Hashing.ProbeBit(0xFFFFFFF0U, 0x80000001U, 3, 1000));
        Assert.Equal(5UL, Hashing.ProbeBit(uint.MaxValue, 6, 1, uint.MaxValue));
        Assert.Equal(0UL, Hashing.ProbeBit(10, 10, 0, 10));
    }

    [Fact]
    public void ProbeBit_SupportsBitCountsAtAndAbove2To32()
    {
        // FORMAT.md 10 allows filter blocks up to 1 GiB, i.e. up to 8 * (2^30 - 1) bits, which exceeds 2^32.
        const ulong TwoTo32 = 1UL << 32;
        const ulong MaxFilterBits = 8UL * ((1UL << 30) - 1);

        // The probe value is wrapped to 32 bits before the 64-bit modulo, so it is returned unchanged.
        Assert.Equal(0xFFFFFFFFUL, Hashing.ProbeBit(uint.MaxValue, 0, 0, TwoTo32));
        Assert.Equal(4UL, Hashing.ProbeBit(uint.MaxValue, 5, 1, TwoTo32));
        Assert.Equal(0xFFFFFFFFUL, Hashing.ProbeBit(uint.MaxValue, 0, 5, TwoTo32 + 1));
        Assert.Equal(4UL, Hashing.ProbeBit(uint.MaxValue, 5, 1, MaxFilterBits));
        Assert.Equal(unchecked(0x12345678U + (29U * 0x9ABCDEF0U)), (uint)Hashing.ProbeBit(0x12345678U, 0x9ABCDEF0U, 29, MaxFilterBits));

        // Just below 2^32 the modulo still reduces the wrapped value.
        Assert.Equal(0UL, Hashing.ProbeBit(uint.MaxValue, 0, 0, uint.MaxValue));
        Assert.Equal(1UL, Hashing.ProbeBit(0, 1, 1, TwoTo32 - 1));
    }

    [Fact]
    public void Hash64_UsesSeedZero()
    {
        byte[] data = [1, 2, 3, 4, 5];

        Assert.Equal(XxHash3.HashToUInt64(data, 0), Hashing.Hash64(data));
        Assert.Equal(0x2D06800538D394C2UL, Hashing.Hash64([]));
    }
}
