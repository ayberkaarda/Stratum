using System.Buffers;
using System.Buffers.Binary;
using Stratum.Engine.Cache;
using Stratum.Engine.Primitives;
using Stratum.Engine.Primitives.Comparers;
using Stratum.Engine.SSTable;
using static Stratum.Engine.Tests.SSTable.TableTestSupport;

namespace Stratum.Engine.Tests.SSTable;

public sealed class TableCorruptionTests
{
    private static byte[] Example() => Build([new(Key("apple"), "red"u8.ToArray()), new(Key("pear"), "green"u8.ToArray())], Options(1, prefix: new Prefix()));
    [Fact]
    public void Every_block_kind_rejects_bit_flips_truncation_and_unknown_types()
    {
        byte[] original = Example();
        using TableReader intact = Open(original, prefix: new Prefix());
        BlockIterator index = intact.CreateIndexIterator();
        index.SeekToFirst();
        TableBlockHandle data = Handle(index.Value);
        TableBlockHandle[] handles = [data, intact.KeyFilterHandle!.Value, intact.PrefixFilterHandle!.Value, intact.PropertiesHandle, intact.Footer.Metaindex, intact.Footer.Index];
        foreach (TableBlockHandle handle in handles)
        {
            byte[] bytes = original.ToArray();
            bytes[(int)handle.Offset] ^= 0x40;
            if (handle == data)
            {
                using var cache = new BlockCache(1024 * 1024, 1);
                using TableReader reader = Open(bytes, cache, new Prefix());
                Assert.Equal(BlockTrailerStatus.ChecksumMismatch, reader.CheckBlock(handle).Status);
                AssertCorrupt(() => reader.Get("apple"u8, 1, new ArrayBufferWriter<byte>()), (long)(handle.Offset + handle.Size));
                using TableIterator iterator = reader.CreateIterator();
                AssertCorrupt(iterator.SeekToFirst, (long)(handle.Offset + handle.Size));
                Assert.Equal(0, cache.EntryCount);
            }
            else
            {
                AssertCorrupt(() => Open(bytes, prefix: new Prefix()), (long)(handle.Offset + handle.Size));
            }
            using TableReader valid = Open(original, prefix: new Prefix());
            AssertCorrupt(() => valid.ReadBlock(handle with
            {
                Size = handle.Size - 1
            }
, handle == data, false), (long)(handle.Offset + handle.Size - 1));
            bytes = original.ToArray();
            bytes[(int)(handle.Offset + handle.Size)] = 255;
            if (handle == data)
            {
                using TableReader reader = Open(bytes, prefix: new Prefix());
                Assert.Equal(BlockTrailerStatus.UnknownCompression, reader.CheckBlock(handle).Status);
                AssertCorrupt(() => reader.ReadBlock(handle, true, false), (long)(handle.Offset + handle.Size));
            }
            else
            {
                AssertCorrupt(() => Open(bytes, prefix: new Prefix()), (long)(handle.Offset + handle.Size));
            }
        }
    }
    [Fact]
    public void Footer_truncations_magic_version_padding_and_handles_are_typed()
    {
        byte[] bytes = Example();
        for (int removed = 1; removed <= 52; removed++)
        {
            byte[] cut = bytes[..^removed];
            AssertCorrupt(() => Open(cut));
        }
        AssertCorrupt(() => Open(new byte[51]), 0);
        foreach (int field in new[]
{
 44, 40, 35
}
)
        {
            byte[] changed = bytes.ToArray();
            changed[bytes.Length - 52 + field] ^= 1;
            AssertCorrupt(() => Open(changed), bytes.Length - 52 + field);
        }
        byte[] invalid = bytes.ToArray();
        invalid.AsSpan(bytes.Length - 52, 40).Fill(0xff);
        AssertCorrupt(() => Open(invalid), bytes.Length - 52);
        using TableReader reader = Open(bytes);
        AssertCorrupt(() => reader.ReadBlock(new(ulong.MaxValue, 1), true, true), long.MaxValue);
        Assert.Equal(BlockTrailerStatus.ChecksumMismatch, reader.CheckBlock(new(ulong.MaxValue, 1)).Status);
        Assert.Equal(-1, reader.CheckBlock(new(0, (ulong)TableFormat.MaxMetaBlockContents + 1)).UncompressedLength);
        AssertCorrupt(() => reader.ReadBlock(new(0, (ulong)TableFormat.MaxDataBlockContents + 1), true, false), 0);
    }
    [Fact]
    public void Metadata_names_values_handles_and_identities_are_checked()
    {
        byte[] original = Example();
        using TableReader intact = Open(original);
        byte[] changed = original.ToArray();
        var meta = BlockReader.Open(original.AsMemory((int)intact.Footer.Metaindex.Offset, (int)intact.Footer.Metaindex.Size), FileName, (long)intact.Footer.Metaindex.Offset);
        var cursor = new BlockIterator(null);
        cursor.Reset(meta);
        cursor.SeekToLast();
        int nameOffset = (int)intact.Footer.Metaindex.Offset + cursor.ValueOffset - cursor.Key.Length;
        changed[nameOffset + 9] = (byte)'z';
        RepairTrailer(changed, intact.Footer.Metaindex);
        AssertCorrupt(() => Open(changed), (long)intact.Footer.Metaindex.Offset);
        // Unknown metadata is ignored while the required properties remain usable.
        changed = original.ToArray();
        cursor.SeekToFirst();
        int filterName = (int)intact.Footer.Metaindex.Offset + cursor.ValueOffset - cursor.Key.Length;
        changed[filterName] = (byte)'e';
        RepairTrailer(changed, intact.Footer.Metaindex);
        using (TableReader unknown = Open(changed))
        {
            Assert.Null(unknown.KeyFilter);
        }
        // A malformed encoded data handle is rejected before any data read.
        changed = original.ToArray();
        BlockIterator index = intact.CreateIndexIterator();
        index.SeekToFirst();
        int handleOffset = (int)intact.Footer.Index.Offset + index.ValueOffset;
        changed.AsSpan(handleOffset, index.Value.Length).Fill(0xff);
        RepairTrailer(changed, intact.Footer.Index);
        AssertCorrupt(() => Open(changed), handleOffset);
        changed = original.ToArray();
        cursor.SeekToLast();
        int propertyHandle = (int)intact.Footer.Metaindex.Offset + cursor.ValueOffset;
        changed.AsSpan(propertyHandle, cursor.Value.Length).Fill(0xff);
        RepairTrailer(changed, intact.Footer.Metaindex);
        AssertCorrupt(() => Open(changed), propertyHandle);
        var different = new InternalKeyComparer(new UnchangedComparer("different"));
        Assert.Equal(StratumErrorCode.IdentityMismatch, Assert.Throws<StratumException>(() => Open(original, comparer: different)).Code);
        Assert.Equal(StratumErrorCode.IdentityMismatch, Assert.Throws<StratumException>(() => Open(original, prefix: new Prefix("different"))).Code);
        changed = original.ToArray();
        changed[(int)intact.KeyFilterHandle!.Value.Offset + (int)intact.KeyFilterHandle.Value.Size - 1] = 0;
        RepairTrailer(changed, intact.KeyFilterHandle.Value);
        AssertCorrupt(() => Open(changed), (long)intact.KeyFilterHandle.Value.Offset);
        changed = original.ToArray();
        changed[(int)(intact.PropertiesHandle.Offset + intact.PropertiesHandle.Size)] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(changed.AsSpan((int)(intact.PropertiesHandle.Offset + intact.PropertiesHandle.Size + 1)), Checksum.Compute(changed.AsSpan((int)intact.PropertiesHandle.Offset, (int)intact.PropertiesHandle.Size), (byte)1));
        AssertCorrupt(() => Open(changed), (long)(intact.PropertiesHandle.Offset + intact.PropertiesHandle.Size));
    }
    [Theory]
    [InlineData(BlockCompression.Deflate)]
    [InlineData(BlockCompression.Zstd)]
    public void Compressed_size_prefix_and_payload_defects_are_typed(BlockCompression compression)
    {
        byte[] original = Build([new(Key("apple"), new byte[8192])], Options(16384, compression));
        using TableReader intact = Open(original);
        BlockIterator index = intact.CreateIndexIterator();
        index.SeekToFirst();
        TableBlockHandle handle = Handle(index.Value);
        TableBlockCheck check = intact.CheckBlock(handle);
        Assert.Equal((byte)compression, check.CompressionByte);
        Assert.True(check.UncompressedLength > 8192);
        foreach (bool malformed in new[]
{
 true, false
}
)
        {
            byte[] changed = original.ToArray();
            if (malformed)
            {
                changed.AsSpan((int)handle.Offset, (int)handle.Size).Fill(0xff);
            }
            else
            {
                changed[(int)handle.Offset] = 1;
            }
            BlockTrailer.Write(changed.AsSpan((int)(handle.Offset + handle.Size), 5), changed.AsSpan((int)handle.Offset, (int)handle.Size), compression);
            using TableReader reader = Open(changed);
            AssertCorrupt(() => reader.ReadBlock(handle, true, false), (long)handle.Offset);
            Assert.Equal(malformed ? -1 : 1, reader.CheckBlock(handle).UncompressedLength);
        }
    }
    [Fact]
    public void Data_structure_type_and_value_defects_are_not_cached()
    {
        byte[] original = Example();
        using TableReader intact = Open(original);
        BlockIterator index = intact.CreateIndexIterator();
        index.SeekToFirst();
        TableBlockHandle handle = Handle(index.Value);
        var block = BlockReader.Open(original.AsMemory((int)handle.Offset, (int)handle.Size), FileName, (long)handle.Offset);
        var cursor = new BlockIterator(InternalKeyComparer.Bytewise);
        cursor.Reset(block);
        cursor.SeekToFirst();
        foreach (int mutation in new[]
{
 0, 1, 2
}
)
        {
            byte[] changed = original.ToArray();
            if (mutation == 0)
            {
                changed[(int)handle.Offset] = 1;
            }
            else
            {
                int trailer = (int)handle.Offset + cursor.ValueOffset - 8;
                changed[trailer] = mutation == 1 ? (byte)7 : (byte)0;
            }
            RepairTrailer(changed, handle);
            using var cache = new BlockCache(1024 * 1024, 1);
            using TableReader reader = Open(changed, cache);
            AssertCorrupt(() => reader.ReadBlock(handle, true, true), (long)handle.Offset);
            Assert.Equal(0, cache.EntryCount);
        }
    }
}
