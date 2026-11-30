using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using Stratum.Engine.Primitives;
using Stratum.Engine.Primitives.Comparers;
using Stratum.Engine.SSTable;
using static Stratum.Engine.Tests.SSTable.TableTestSupport;

namespace Stratum.Engine.Tests.SSTable;

public sealed class BlockCodecTests(ITestOutputHelper output)
{
    [Fact]
    public void Golden_data_and_footer_match_normative_bytes()
    {
        var builder = new BlockBuilder(16);
        builder.Add(Key("apple"), "red"u8);
        builder.Add(Key("apricot", 2), "amber"u8);
        byte[] expected = Convert.FromHexString("000d036170706c650101000000000000726564020d057269636f740102000000000000616d6265720000000001000000");
        Assert.Equal(48, builder.CurrentSize);
        Assert.Equal(expected, builder.Finish().ToArray());
        Assert.Equal(expected, builder.Finish().ToArray());
        Span<byte> trailer = stackalloc byte[5];
        BlockTrailer.Write(trailer, expected, BlockCompression.None);
        Assert.Equal(Convert.FromHexString("0072c12c8b"), trailer.ToArray());
        Assert.Equal(BlockTrailerStatus.Valid, BlockTrailer.Verify(expected, trailer, out BlockCompression compression));
        Assert.Equal(BlockCompression.None, compression);
        var block = BlockReader.Open(expected, FileName, 0);
        block.Validate(InternalKeyComparer.Bytewise);
        Assert.Equal(2, block.CountEntries());
        var iterator = new BlockIterator(InternalKeyComparer.Bytewise);
        iterator.Reset(block);
        iterator.SeekToFirst();
        Assert.Equal(Key("apple"), iterator.Key.ToArray());
        Assert.Equal("red"u8.ToArray(), iterator.Value.ToArray());
        iterator.Next();
        Assert.Equal(Key("apricot", 2), iterator.Key.ToArray());
        byte[] footer = new byte[52], footerExpected = new byte[52];
        Convert.FromHexString("e8203daa2119").CopyTo(footerExpected, 0);
        footerExpected[40] = 1;
        "STRATSST"u8.CopyTo(footerExpected.AsSpan(44));
        var value = new TableFooter(new(4200, 61), new(4266, 25));
        value.Encode(footer);
        Assert.Equal(footerExpected, footer);
        Assert.Equal(value, TableFooter.Decode(footer, 4348, FileName));
    }
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(16)]
    public void Random_blocks_round_trip_in_both_directions_and_seek(int interval)
    {
        const int Seed = 384119;
        output.WriteLine($"Seed: {Seed}; interval: {interval}");
        var random = new Random(Seed);
        foreach (int count in new[]
{
 1, 2, 17, 2000
}
)
        {
            var builder = new BlockBuilder(interval);
            var keys = new List<byte[]>();
            var values = new List<byte[]>();
            for (int i = 0; i < count; i++)
            {
                byte[] key = Encoding.ASCII.GetBytes($"key-{i * 2:D6}"), value = new byte[random.Next(0, 80)];
                random.NextBytes(value);
                keys.Add(key);
                values.Add(value);
                long size = builder.GetSizeWithEntry(key, value.Length);
                builder.Add(key, value);
                Assert.Equal(size, builder.CurrentSize);
                Assert.Equal(key, builder.LastKey.ToArray());
            }
            byte[] bytes = builder.Finish().ToArray();
            Assert.Equal(bytes.Length, builder.CurrentSize);
            var block = BlockReader.Open(bytes, FileName, 17);
            block.Validate(null);
            Assert.Equal(count, block.CountEntries());
            var iterator = new BlockIterator(null);
            iterator.Reset(block);
            int index = 0;
            for (iterator.SeekToFirst(); iterator.IsValid; iterator.Next(), index++)
            {
                Assert.Equal(keys[index], iterator.Key.ToArray());
                Assert.Equal(values[index], iterator.Value.ToArray());
            }
            Assert.Equal(count, index);
            index = count - 1;
            for (iterator.SeekToLast(); iterator.IsValid; iterator.Prev(), index--)
            {
                Assert.Equal(keys[index], iterator.Key.ToArray());
                Assert.Equal(values[index], iterator.Value.ToArray());
            }
            Assert.Equal(-1, index);
            for (int i = 0; i < count; i++)
            {
                iterator.Seek(keys[i]);
                Assert.Equal(keys[i], iterator.Key.ToArray());
                iterator.SeekForPrev(keys[i]);
                Assert.Equal(keys[i], iterator.Key.ToArray());
                byte[] absent = Encoding.ASCII.GetBytes($"key-{i * 2 + 1:D6}");
                iterator.Seek(absent);
                Assert.Equal(i + 1 < count, iterator.IsValid);
                if (iterator.IsValid)
                {
                    Assert.Equal(keys[i + 1], iterator.Key.ToArray());
                }
                iterator.SeekForPrev(absent);
                Assert.Equal(keys[i], iterator.Key.ToArray());
                if (i > 0)
                {
                    iterator.Prev();
                    iterator.Next();
                    Assert.Equal(keys[i], iterator.Key.ToArray());
                }
            }
            iterator.Seek([]);
            Assert.Equal(keys[0], iterator.Key.ToArray());
            iterator.SeekForPrev([]);
            Assert.False(iterator.IsValid);
            Assert.Throws<InvalidOperationException>(() => iterator.Key.ToArray());
            Assert.Throws<InvalidOperationException>(() => iterator.Value.ToArray());
            Assert.Throws<InvalidOperationException>(iterator.Next);
            iterator.Clear();
            Assert.False(iterator.IsValid);
            builder.Reset();
            Assert.True(builder.IsEmpty);
            Assert.True(builder.LastKey.IsEmpty);
            Assert.Equal(8, builder.CurrentSize);
        }
    }
    [Fact]
    public void Malformed_blocks_report_the_block_location()
    {
        byte[][] invalid =
        [
            [], new byte[4], new byte[8], WrapEntries([0, 1, 0, 97], 1), WrapEntries([0, 1, 0, 97], 0, 0),
            WrapEntries([0, 1, 0, 97], 0, 4), WrapEntries([1, 1, 0, 97], 0), WrapEntries([0x80], 0),
            WrapEntries([0, 10, 0, 97], 0), WrapEntries([0, 1, 0, 97, 2, 1, 0, 98], 0),
            WrapEntries([0, 1, 0, 97, 1, 1, 0, 98], 0, 4), WrapEntries([0, 1, 0, 98, 0, 1, 0, 97], 0),
            WrapEntries([0, 1, 0, 97], 0, 2), WrapEntries([0, 1, 0, 97, 0, 1, 0, 98], 0, 7),
            WrapEntries([0, 0x89, 0x20, 0], 0), WrapEntries([0, 1, 0, 97, 0x80], 0),
            WrapEntries([0, 1, 0, 97], -1), WrapEntries([0, 1, 0, 97, 0, 1, 0, 97], 0),
        ];
        foreach (byte[] bytes in invalid)
        {
            AssertCorrupt(() => BlockReader.Open(bytes, FileName, 123).Validate(null), 123);
        }
        AssertCorrupt(() => BlockReader.Open(WrapEntries([0, 1, 0, 97], 0), FileName, 123).Validate(InternalKeyComparer.Bytewise), 123);
        var oversized = new BlockBuilder(1);
        oversized.Add(new byte[4105], []);
        AssertCorrupt(() => BlockReader.Open(oversized.Finish().ToArray(), FileName, 123).Validate(null), 123);
    }
    [Fact]
    public void Footer_and_trailer_reject_invalid_fields()
    {
        byte[] footer = new byte[52];
        new TableFooter(new(0, 4), new(9, 4)).Encode(footer);
        for (int length = 0; length < 52; length++)
        {
            int size = length;
            AssertCorrupt(() => TableFooter.Decode(footer.AsSpan(0, size), size, FileName), 0);
        }
        byte[] changed = footer.ToArray();
        changed[44] ^= 1;
        AssertCorrupt(() => TableFooter.Decode(changed, 100, FileName), 92);
        changed = footer.ToArray();
        changed[40] = 2;
        AssertCorrupt(() => TableFooter.Decode(changed, 100, FileName), 88);
        changed = footer.ToArray();
        changed[10] = 1;
        AssertCorrupt(() => TableFooter.Decode(changed, 100, FileName), 58);
        changed = footer.ToArray();
        changed[0] = 100;
        AssertCorrupt(() => TableFooter.Decode(changed, 100, FileName), 48);
        changed = footer.ToArray();
        changed[2] = 100;
        AssertCorrupt(() => TableFooter.Decode(changed, 100, FileName), 50);
        changed = footer.ToArray();
        changed.AsSpan(0, 40).Fill(0x80);
        AssertCorrupt(() => TableFooter.Decode(changed, 100, FileName), 48);
        Assert.Throws<ArgumentException>(() => new TableFooter().Encode(new byte[51]));
        Assert.Throws<ArgumentException>(() => BlockTrailer.Write(new byte[4], [], BlockCompression.None));
        Assert.Throws<ArgumentOutOfRangeException>(() => BlockTrailer.Write(new byte[5], [], (BlockCompression)3));
        Assert.Equal(BlockTrailerStatus.ChecksumMismatch, BlockTrailer.Verify([], [], out _));
        Assert.Equal(BlockTrailerStatus.UnknownCompression, BlockTrailer.Verify([], new byte[]
{
 255, 0, 0, 0, 0
}
, out _));
        Assert.Equal(BlockTrailerStatus.ChecksumMismatch, BlockTrailer.Verify([], new byte[5], out _));
    }
    [Fact]
    public void Index_shortening_preserves_versions_prefixes_and_custom_ordering()
    {
        void Separator(byte[] last, byte[] next, byte[] expected, InternalKeyComparer? comparer = null)
        {
            var writer = new ArrayBufferWriter<byte>();
            IndexKeys.WriteSeparator(comparer ?? InternalKeyComparer.Bytewise, last, next, writer);
            Assert.Equal(expected, writer.WrittenSpan.ToArray());
        }
        void Successor(byte[] last, byte[] expected, InternalKeyComparer? comparer = null)
        {
            var writer = new ArrayBufferWriter<byte>();
            IndexKeys.WriteSuccessor(comparer ?? InternalKeyComparer.Bytewise, last, writer);
            Assert.Equal(expected, writer.WrittenSpan.ToArray());
        }
        Separator(Key("apple"), Key("carrot"), Key("b", InternalKey.MaxSequence));
        Separator(Key("same", 3), Key("same", 2), Key("same", 3));
        Separator(Key("a"), Key("aa"), Key("a"));
        Separator(Key("ab"), Key("ac"), Key("ab"));
        Successor(Key("apple"), Key("b", InternalKey.MaxSequence));
        Successor(Key("a"), Key("a"));
        var custom = new InternalKeyComparer(new UnchangedComparer());
        Separator(Key("apple"), Key("carrot"), Key("apple"), custom);
        Successor(Key("apple"), Key("apple"), custom);
        byte[] ff = new byte[10];
        ff[0] = 255;
        ff[1] = 255;
        BinaryPrimitives.WriteUInt64LittleEndian(ff.AsSpan(2), 257);
        Successor(ff, ff);
        Assert.Throws<ArgumentOutOfRangeException>(() => new BlockBuilder(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => BlockBuilder.GetFreshBlockSize(-1, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => BlockBuilder.GetFreshBlockSize(1, -1));
        var builder = new BlockBuilder(1);
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.GetSizeWithEntry([], -1));
        builder.Add("a"u8, []);
        Assert.Equal(BlockBuilder.GetFreshBlockSize(1, 0), builder.CurrentSize);
        builder.Finish();
        Assert.Throws<InvalidOperationException>(() => builder.Add("b"u8, []));
    }
}
