using System.Buffers;

namespace Stratum.Engine.Tests.Abstractions;

public sealed class BytewiseKeyComparerTests
{
    private static readonly BytewiseKeyComparer Comparer = BytewiseKeyComparer.Instance;

    [Fact]
    public void Name_IsStratumBytewise()
    {
        Assert.Equal("stratum.bytewise", Comparer.Name);
        Assert.Equal(BytewiseKeyComparer.ComparerName, Comparer.Name);
        Assert.Same(Comparer, BytewiseKeyComparer.Instance);
    }

    [Theory]
    [InlineData(new byte[] { 0x01 }, new byte[] { 0x01 }, 0)]
    [InlineData(new byte[] { 0x01 }, new byte[] { 0x02 }, -1)]
    [InlineData(new byte[] { 0x02 }, new byte[] { 0x01 }, 1)]
    [InlineData(new byte[] { 0x01 }, new byte[] { 0x01, 0x00 }, -1)]
    [InlineData(new byte[] { 0x01, 0x00 }, new byte[] { 0x01 }, 1)]
    [InlineData(new byte[] { 0x7F }, new byte[] { 0x80 }, -1)]
    [InlineData(new byte[] { 0xFF }, new byte[] { 0x00, 0xFF }, 1)]
    [InlineData(new byte[] { }, new byte[] { 0x00 }, -1)]
    public void Compare_OrdersUnsignedBytesLexicographically(byte[] left, byte[] right, int expectedSign)
    {
        Assert.Equal(expectedSign, Math.Sign(Comparer.Compare(left, right)));
        Assert.Equal(-expectedSign, Math.Sign(Comparer.Compare(right, left)));
    }

    [Theory]
    [InlineData("abc1", "abc9", "abc2")]
    [InlineData("a", "c", "b")]
    [InlineData("abcdef", "abzz", "abd")]
    [InlineData("abc", "abd", "abc")]
    [InlineData("abc", "abcd", "abc")]
    [InlineData("ab", "b", "ab")]
    public void FindShortestSeparator_FollowsTheFormatRule(string start, string limit, string expected)
    {
        byte[] startBytes = Ascii(start);
        byte[] limitBytes = Ascii(limit);

        byte[] separator = Separator(startBytes, limitBytes);

        Assert.Equal(Ascii(expected), separator);
        Assert.True(Comparer.Compare(startBytes, separator) <= 0);
        Assert.True(Comparer.Compare(separator, limitBytes) < 0);
    }

    [Fact]
    public void FindShortestSeparator_DoesNotIncrementAnFfByte()
    {
        byte[] start = [0x10, 0xFF, 0x01];
        byte[] limit = [0x11];

        Assert.Equal(new byte[] { 0x10, 0xFF, 0x01 }, Separator(start, limit));
    }

    [Fact]
    public void FindShortestSeparator_HandlesDivergenceAtFirstByte()
    {
        Assert.Equal(new byte[] { 0x02 }, Separator([0x01, 0x55, 0x66], [0x05]));
    }

    [Fact]
    public void FindShortestSeparator_WritesStartForEqualKeys()
    {
        byte[] key = [0x01, 0x02];
        Assert.Equal(key, Separator(key, key));
    }

    [Theory]
    [InlineData(new byte[] { 0x61, 0x62, 0x63 }, new byte[] { 0x62 })]
    [InlineData(new byte[] { 0xFF, 0xFF, 0x01, 0x05 }, new byte[] { 0xFF, 0xFF, 0x02 })]
    [InlineData(new byte[] { 0xFE }, new byte[] { 0xFF })]
    [InlineData(new byte[] { 0xFF, 0xFF }, new byte[] { 0xFF, 0xFF })]
    [InlineData(new byte[] { }, new byte[] { })]
    public void FindShortSuccessor_FollowsTheFormatRule(byte[] key, byte[] expected)
    {
        byte[] successor = Successor(key);

        Assert.Equal(expected, successor);
        Assert.True(Comparer.Compare(successor, key) >= 0);
    }

    [Fact]
    public void ShorteningFunctions_AppendToExistingWriterContent()
    {
        ArrayBufferWriter<byte> writer = new();
        writer.Write(new byte[] { 0xAA });

        Comparer.FindShortestSeparator([0x01, 0x05], [0x01, 0x09], writer);
        Comparer.FindShortSuccessor([0x07], writer);

        Assert.Equal(new byte[] { 0xAA, 0x01, 0x06, 0x08 }, writer.WrittenSpan.ToArray());
    }

    [Fact]
    public void ShorteningFunctions_RejectNullDestination()
    {
        Assert.Throws<ArgumentNullException>("destination", () => Comparer.FindShortestSeparator([0x01], [0x03], null!));
        Assert.Throws<ArgumentNullException>("destination", () => Comparer.FindShortSuccessor([0x01], null!));
    }

    [Fact]
    public void ShorteningFunctions_SatisfyTheContractForRandomKeys()
    {
        Random random = new(20261130);
        for (int i = 0; i < 2000; i++)
        {
            byte[] a = RandomKey(random);
            byte[] b = RandomKey(random);
            int order = Comparer.Compare(a, b);
            if (order == 0)
            {
                continue;
            }

            byte[] start = order < 0 ? a : b;
            byte[] limit = order < 0 ? b : a;
            byte[] separator = Separator(start, limit);
            Assert.True(Comparer.Compare(start, separator) <= 0);
            Assert.True(Comparer.Compare(separator, limit) < 0);
            Assert.True(separator.Length <= start.Length);

            byte[] successor = Successor(start);
            Assert.True(Comparer.Compare(successor, start) >= 0);
            Assert.True(successor.Length <= start.Length);
        }
    }

    private static byte[] RandomKey(Random random)
    {
        byte[] key = new byte[random.Next(1, 6)];
        for (int i = 0; i < key.Length; i++)
        {
            // Bias towards boundary bytes so the 0xFF and adjacent-byte branches are exercised.
            key[i] = random.Next(4) switch
            {
                0 => 0xFF,
                1 => 0x00,
                2 => 0x80,
                _ => (byte)random.Next(256),
            };
        }

        return key;
    }

    private static byte[] Separator(byte[] start, byte[] limit)
    {
        ArrayBufferWriter<byte> writer = new();
        Comparer.FindShortestSeparator(start, limit, writer);
        return writer.WrittenSpan.ToArray();
    }

    private static byte[] Successor(byte[] key)
    {
        ArrayBufferWriter<byte> writer = new();
        Comparer.FindShortSuccessor(key, writer);
        return writer.WrittenSpan.ToArray();
    }

    private static byte[] Ascii(string value) => System.Text.Encoding.ASCII.GetBytes(value);
}
