using System.Buffers.Binary;
using System.Text;
using Stratum.Engine.Primitives;
using Stratum.Engine.SSTable.Filters;
using Stratum.Engine.Tests.Database;

namespace Stratum.Engine.Tests.SSTable.Filters;

[Collection(AllocationTestGroup.Name)]
public sealed class BloomFilterTests
{
    [Fact]
    public void GoldenVector_TwoKeys_MatchesFormat94()
    {
        Assert.Equal(0x517A430DCF1F8A00UL, Hashing.Hash64("apple"u8));
        Assert.Equal(0xCAB92FF236779243UL, Hashing.Hash64("apricot"u8));
        AssertProbeBits("apple"u8, [0, 13, 26, 39, 52, 1, 14]);
        AssertProbeBits("apricot"u8, [3, 53, 39, 25, 11, 61, 47]);

        var builder = new BloomFilterBuilder(10);
        builder.Add("apple"u8);
        builder.Add("apricot"u8);
        Assert.Equal(2, builder.KeyCount);
        Assert.Equal(9, builder.GetEncodedLength());

        byte[] contents = new byte[9];
        builder.WriteTo(contents);
        Assert.Equal(Convert.FromHexString("0b6800068080302007"), contents);
        Assert.Equal(0xEF7D800Du, Checksum.Compute(contents, 0));

        Assert.Equal(BloomFilterStatus.Valid, BloomFilterReader.TryOpen(contents, out BloomFilterReader? reader));
        Assert.NotNull(reader);
        Assert.Equal(64, reader.BitCount);
        Assert.Equal(7, reader.ProbeCount);
        Assert.False(reader.IsReserved);
        Assert.True(reader.MayContain("apple"u8));
        Assert.True(reader.MayContain("apricot"u8));
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 1)]
    [InlineData(3, 2)]
    [InlineData(5, 3)]
    [InlineData(10, 7)]
    [InlineData(16, 11)]
    [InlineData(20, 14)]
    [InlineData(32, 22)]
    public void GetProbeCount_FollowsFormula(int bitsPerKey, int expected) =>
        Assert.Equal(expected, BloomFilterPolicy.GetProbeCount(bitsPerKey));

    [Fact]
    public void GetProbeCount_AllSettings_MatchClampedFormula()
    {
        for (int bitsPerKey = BloomFilterPolicy.MinBitsPerKey; bitsPerKey <= BloomFilterPolicy.MaxBitsPerKey; bitsPerKey++)
        {
            int expected = Math.Clamp(((bitsPerKey * 69) + 50) / 100, 1, 30);
            Assert.Equal(expected, BloomFilterPolicy.GetProbeCount(bitsPerKey));
            Assert.Equal(expected, new BloomFilterBuilder(bitsPerKey).ProbeCount);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(33)]
    [InlineData(-1)]
    public void InvalidBitsPerKey_Throws(int bitsPerKey)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => BloomFilterPolicy.GetProbeCount(bitsPerKey));
        Assert.Throws<ArgumentOutOfRangeException>(() => BloomFilterPolicy.GetBitArrayBytes(1, bitsPerKey));
        Assert.Throws<ArgumentOutOfRangeException>(() => new BloomFilterBuilder(bitsPerKey));
    }

    [Theory]
    [InlineData(0L, 10, 8L)]
    [InlineData(1L, 1, 8L)]
    [InlineData(6L, 10, 8L)]
    [InlineData(7L, 10, 9L)]
    [InlineData(64L, 1, 8L)]
    [InlineData(65L, 1, 9L)]
    [InlineData(1_000_000L, 10, 1_250_000L)]
    [InlineData(3L, 32, 12L)]
    [InlineData(1L << 30, 32, 1L << 32)]
    public void GetBitArrayBytes_UsesSixtyFourBitMinimum(long keyCount, int bitsPerKey, long expected) =>
        Assert.Equal(expected, BloomFilterPolicy.GetBitArrayBytes(keyCount, bitsPerKey));

    [Fact]
    public void GetBitArrayBytes_InvalidKeyCount_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => BloomFilterPolicy.GetBitArrayBytes(-1, 10));
        Assert.Throws<ArgumentOutOfRangeException>(() => BloomFilterPolicy.GetBitArrayBytes(long.MaxValue, 10));
    }

    [Fact]
    public void EmptyBuilder_WritesMinimumArrayAndProbeCount()
    {
        var builder = new BloomFilterBuilder(10);
        Assert.Equal(0, builder.KeyCount);
        Assert.Equal(10, builder.BitsPerKey);
        Assert.Equal(9, builder.GetEncodedLength());

        byte[] contents = new byte[9];
        contents.AsSpan().Fill(0xAA);
        builder.WriteTo(contents);
        Assert.Equal(new byte[] { 0, 0, 0, 0, 0, 0, 0, 0, 7 }, contents);

        Assert.Equal(BloomFilterStatus.Valid, BloomFilterReader.TryOpen(contents, out BloomFilterReader? reader));
        Assert.False(reader!.MayContain("apple"u8));
        Assert.False(reader.MayContain(ReadOnlySpan<byte>.Empty));
    }

    [Fact]
    public void WriteTo_WrongLength_ThrowsAndWritesNothing()
    {
        var builder = new BloomFilterBuilder(10);
        builder.Add("a"u8);
        byte[] tooShort = new byte[8];
        byte[] tooLong = new byte[10];
        tooLong.AsSpan().Fill(0x55);
        Assert.Throws<ArgumentException>(() => builder.WriteTo(tooShort));
        Assert.Throws<ArgumentException>(() => builder.WriteTo(tooLong));
        Assert.All(tooLong, value => Assert.Equal(0x55, value));
    }

    [Fact]
    public void Add_SkipsOnlyConsecutiveDuplicates()
    {
        var builder = new BloomFilterBuilder(10);
        builder.Add(ReadOnlySpan<byte>.Empty);
        builder.Add(ReadOnlySpan<byte>.Empty);
        builder.Add("a"u8);
        builder.Add("a"u8);
        builder.Add("b"u8);
        builder.Add("a"u8);
        builder.Add("ab"u8);
        builder.Add("ab"u8);
        builder.Add("a"u8);
        Assert.Equal(6, builder.KeyCount);

        byte[] longKey = new byte[5000];
        longKey[^1] = 1;
        builder.Add(longKey);
        builder.Add(longKey);
        builder.Add(longKey.AsSpan(0, 4999));
        Assert.Equal(8, builder.KeyCount);

        byte[] contents = new byte[builder.GetEncodedLength()];
        builder.WriteTo(contents);
        Assert.Equal(BloomFilterStatus.Valid, BloomFilterReader.TryOpen(contents, out BloomFilterReader? reader));
        Assert.True(reader!.MayContain(ReadOnlySpan<byte>.Empty));
        Assert.True(reader.MayContain("ab"u8));
        Assert.True(reader.MayContain(longKey));
        Assert.True(reader.MayContain(longKey.AsSpan(0, 4999)));
    }

    [Fact]
    public void DuplicateKeys_ProduceSameBlockAsDistinctKeys()
    {
        var withDuplicates = new BloomFilterBuilder(10);
        var distinct = new BloomFilterBuilder(10);
        for (int index = 0; index < 100; index++)
        {
            byte[] key = Encoding.ASCII.GetBytes($"key{index:D4}");
            withDuplicates.Add(key);
            withDuplicates.Add(key);
            withDuplicates.Add(key);
            distinct.Add(key);
        }

        Assert.Equal(distinct.KeyCount, withDuplicates.KeyCount);
        Assert.Equal(Encode(distinct), Encode(withDuplicates));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(7)]
    public void TryOpen_ShortBitArray_IsCorrupt(int bitArrayBytes)
    {
        byte[] contents = new byte[bitArrayBytes + 1];
        contents[^1] = 7;
        Assert.Equal(BloomFilterStatus.BitArrayTooShort, BloomFilterReader.TryOpen(contents, out BloomFilterReader? reader));
        Assert.Null(reader);
    }

    [Fact]
    public void TryOpen_EmptyContents_IsTooShort()
    {
        Assert.Equal(BloomFilterStatus.BitArrayTooShort, BloomFilterReader.TryOpen(ReadOnlyMemory<byte>.Empty, out BloomFilterReader? reader));
        Assert.Null(reader);
    }

    [Fact]
    public void TryOpen_ZeroProbes_IsCorrupt()
    {
        byte[] contents = new byte[9];
        Assert.Equal(BloomFilterStatus.ZeroProbes, BloomFilterReader.TryOpen(contents, out BloomFilterReader? reader));
        Assert.Null(reader);
    }

    [Theory]
    [InlineData(31)]
    [InlineData(255)]
    public void TryOpen_ReservedProbeCount_AlwaysMayContain(int probeCount)
    {
        byte[] contents = new byte[17];
        contents[^1] = (byte)probeCount;
        Assert.Equal(BloomFilterStatus.Valid, BloomFilterReader.TryOpen(contents, out BloomFilterReader? reader));
        Assert.NotNull(reader);
        Assert.True(reader.IsReserved);
        Assert.Equal(probeCount, reader.ProbeCount);
        Assert.Equal(128, reader.BitCount);
        Assert.True(reader.MayContain("anything"u8));
        Assert.True(reader.MayContain(ReadOnlySpan<byte>.Empty));
    }

    [Fact]
    public void TryOpen_ThirtyProbes_IsNotReserved()
    {
        byte[] contents = new byte[9];
        contents[^1] = 30;
        Assert.Equal(BloomFilterStatus.Valid, BloomFilterReader.TryOpen(contents, out BloomFilterReader? reader));
        Assert.False(reader!.IsReserved);
        Assert.False(reader.MayContain("anything"u8));
    }

    [Fact]
    public void TryOpen_DoesNotCopyContents()
    {
        var builder = new BloomFilterBuilder(10);
        builder.Add("apple"u8);
        byte[] contents = Encode(builder);
        Assert.Equal(BloomFilterStatus.Valid, BloomFilterReader.TryOpen(contents, out BloomFilterReader? reader));
        Assert.True(reader!.MayContain("apple"u8));
        contents.AsSpan(0, contents.Length - 1).Clear();
        Assert.False(reader.MayContain("apple"u8));
    }

    [Fact]
    public void HundredThousandKeys_NoFalseNegatives_AndLowFalsePositiveRate()
    {
        const int KeyCount = 100_000;
        var random = new Random(20260301);
        var builder = new BloomFilterBuilder(10);
        var present = new HashSet<ulong>();
        byte[] key = new byte[8];
        while (present.Count < KeyCount)
        {
            ulong value = NextUInt64(random);
            if (present.Add(value))
            {
                BinaryPrimitives.WriteUInt64BigEndian(key, value);
                builder.Add(key);
            }
        }

        Assert.Equal(KeyCount, builder.KeyCount);
        byte[] contents = Encode(builder);
        Assert.Equal(125_001, contents.Length);
        Assert.Equal(BloomFilterStatus.Valid, BloomFilterReader.TryOpen(contents, out BloomFilterReader? reader));

        foreach (ulong value in present)
        {
            BinaryPrimitives.WriteUInt64BigEndian(key, value);
            Assert.True(reader!.MayContain(key));
        }

        int falsePositives = 0;
        int absent = 0;
        while (absent < KeyCount)
        {
            ulong value = NextUInt64(random);
            if (present.Contains(value))
            {
                continue;
            }

            absent++;
            BinaryPrimitives.WriteUInt64BigEndian(key, value);
            if (reader!.MayContain(key))
            {
                falsePositives++;
            }
        }

        // The theoretical rate at 10 bits per key and 7 probes is about 0.82 percent.
        double rate = (double)falsePositives / absent;
        Assert.InRange(rate, 0.002, 0.02);
    }

    [Fact]
    public void Property_NoFalseNegatives_ForEveryBitsPerKey()
    {
        var random = new Random(4242);
        for (int bitsPerKey = BloomFilterPolicy.MinBitsPerKey; bitsPerKey <= BloomFilterPolicy.MaxBitsPerKey; bitsPerKey++)
        {
            for (int round = 0; round < 4; round++)
            {
                int count = random.Next(0, 3000);
                var builder = new BloomFilterBuilder(bitsPerKey);
                var keys = new List<byte[]>(count);
                for (int index = 0; index < count; index++)
                {
                    byte[] key = new byte[random.Next(0, 40)];
                    random.NextBytes(key);
                    keys.Add(key);
                    builder.Add(key);
                }

                byte[] contents = Encode(builder);
                Assert.Equal(BloomFilterPolicy.GetBitArrayBytes(builder.KeyCount, bitsPerKey) + 1, contents.Length);
                Assert.Equal(BloomFilterPolicy.GetProbeCount(bitsPerKey), contents[^1]);
                Assert.Equal(BloomFilterStatus.Valid, BloomFilterReader.TryOpen(contents, out BloomFilterReader? reader));
                foreach (byte[] key in keys)
                {
                    Assert.True(reader!.MayContain(key));
                }
            }
        }
    }

    [Fact]
    public void PrefixFilter_WithExtractor_ContainsEveryPrefixOfInDomainKeys()
    {
        var extractor = new TwoBytePrefixExtractor();
        var builder = new BloomFilterBuilder(10);
        var prefixes = new HashSet<string>(StringComparer.Ordinal);
        var keys = new List<byte[]> { "a"u8.ToArray() };
        for (int first = 'a'; first <= 'z'; first++)
        {
            for (int second = 'a'; second <= 'm'; second++)
            {
                for (int suffix = 0; suffix < 5; suffix++)
                {
                    keys.Add(Encoding.ASCII.GetBytes($"{(char)first}{(char)second}{suffix}"));
                }
            }
        }

        foreach (byte[] key in keys)
        {
            if (extractor.InDomain(key))
            {
                ReadOnlySpan<byte> prefix = extractor.ExtractPrefix(key);
                builder.Add(prefix);
                prefixes.Add(Encoding.ASCII.GetString(prefix));
            }
        }

        Assert.Equal(26 * 13, builder.KeyCount);
        Assert.Equal(prefixes.Count, builder.KeyCount);
        byte[] contents = Encode(builder);
        Assert.Equal(BloomFilterStatus.Valid, BloomFilterReader.TryOpen(contents, out BloomFilterReader? reader));

        int falsePositives = 0;
        for (int first = 'a'; first <= 'z'; first++)
        {
            for (int second = 'a'; second <= 'z'; second++)
            {
                byte[] prefix = [(byte)first, (byte)second];
                bool mayContain = reader!.MayContain(prefix);
                if (second <= 'm')
                {
                    Assert.True(mayContain);
                }
                else if (mayContain)
                {
                    falsePositives++;
                }
            }
        }

        Assert.InRange(falsePositives, 0, 26 * 13 / 10);
    }

    [Fact]
    public void ProbeBit_LargeBitCounts_UseSixtyFourBitModulo()
    {
        ulong hash = (0x9E3779B9UL << 32) | 0xFFFFFFF0UL;
        for (int probe = 0; probe < 30; probe++)
        {
            uint g = unchecked(0xFFFFFFF0u + ((uint)probe * 0x9E3779B9u));

            // Above 2^32 bits every 32-bit probe value is its own bit index.
            Assert.Equal(g, BloomFilterPolicy.GetProbeBit(hash, probe, 1UL << 35));
            Assert.Equal((ulong)g % ((1UL << 32) + 1), BloomFilterPolicy.GetProbeBit(hash, probe, (1UL << 32) + 1));
            Assert.Equal((ulong)g % ((1UL << 33) + 7), BloomFilterPolicy.GetProbeBit(hash, probe, (1UL << 33) + 7));
            Assert.Equal((ulong)g % 64, BloomFilterPolicy.GetProbeBit(hash, probe, 64));
        }

        // A truncated 32-bit bit count of 2^32 + 1 would be 1 and select bit 0.
        Assert.Equal(0xFFFFFFF0UL, BloomFilterPolicy.GetProbeBit(hash, 0, (1UL << 32) + 1));
        Assert.Equal(0xFFFFFFF0UL, BloomFilterPolicy.GetProbeBit(hash, 0, 1UL << 40));
    }

    [Fact]
    public void GetHash_PacksBloomHashHalves()
    {
        Hashing.BloomHash("apple"u8, out uint h1, out uint h2);
        ulong packed = BloomFilterPolicy.GetHash("apple"u8);
        Assert.Equal(h1, (uint)packed);
        Assert.Equal(h2, (uint)(packed >> 32));
        Assert.Equal(Hashing.Hash64("apple"u8), packed);
    }

    [Fact]
    public void MayContain_AllocatesNothing()
    {
        var builder = new BloomFilterBuilder(10);
        for (int index = 0; index < 1000; index++)
        {
            builder.Add(BitConverter.GetBytes(index));
        }

        byte[] contents = Encode(builder);
        Assert.Equal(BloomFilterStatus.Valid, BloomFilterReader.TryOpen(contents, out BloomFilterReader? reader));
        byte[] probe = new byte[4];
        int hits = 0;
        long allocated = AllocationMeter.MeasureSteadyState(
            index =>
            {
                BinaryPrimitives.WriteInt32LittleEndian(probe, index);
                if (reader!.MayContain(probe))
                {
                    hits++;
                }
            },
            10_000);
        Assert.Equal(0, allocated);
        Assert.True(hits >= 1000);
    }

    private static void AssertProbeBits(ReadOnlySpan<byte> key, int[] expected)
    {
        ulong hash = BloomFilterPolicy.GetHash(key);
        for (int probe = 0; probe < expected.Length; probe++)
        {
            Assert.Equal((ulong)expected[probe], BloomFilterPolicy.GetProbeBit(hash, probe, 64));
        }
    }

    private static byte[] Encode(BloomFilterBuilder builder)
    {
        byte[] contents = new byte[builder.GetEncodedLength()];
        builder.WriteTo(contents);
        return contents;
    }

    private static ulong NextUInt64(Random random) => unchecked((ulong)random.NextInt64(long.MinValue, long.MaxValue));
}
