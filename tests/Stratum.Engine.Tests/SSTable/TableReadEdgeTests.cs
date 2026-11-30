using System.Buffers;
using Stratum.Engine.Cache;
using Stratum.Engine.IO;
using Stratum.Engine.Primitives;
using Stratum.Engine.Primitives.Comparers;
using Stratum.Engine.SSTable;
using static Stratum.Engine.Tests.SSTable.TableTestSupport;

namespace Stratum.Engine.Tests.SSTable;

public sealed class TableReadEdgeTests
{
    [Fact]
    public void Separator_gaps_seek_to_the_next_block_and_point_reads_preserve_the_destination()
    {
        byte[] bytes = Build([new(Key("apple"), [1]), new(Key("carrot"), [2])], Options(1, bits: 0));
        using var cache = new BlockCache(1024 * 1024, 1);
        using TableReader reader = Open(bytes, cache);
        using TableIterator iterator = reader.CreateIterator(false);
        iterator.Seek("azure"u8, InternalKey.MaxSequenceTrailer);
        Assert.Equal(Key("carrot"), iterator.Key.ToArray());
        iterator.SeekForPrev("azure"u8, InternalKey.MaxSequenceTrailer);
        Assert.Equal(Key("apple"), iterator.Key.ToArray());
        Assert.Equal(0, cache.EntryCount);
        var writer = new ArrayBufferWriter<byte>();
        writer.Write(new byte[] { 9 });
        Assert.Equal(TableLookupResult.NotFound, reader.Get("azure"u8, 1, writer, false));
        Assert.Equal(TableLookupResult.NotFound, reader.Get("berry"u8, 1, writer, false));
        Assert.Equal(TableLookupResult.NotFound, reader.Get("z"u8, 1, writer, false));
        Assert.Equal(new byte[] { 9 }, writer.WrittenSpan.ToArray());
        Assert.Equal(0, cache.EntryCount);
        Assert.Throws<ArgumentException>(() => reader.Get([], 1, writer));
        Assert.Throws<ArgumentException>(() => reader.Get(new byte[4097], 1, writer));
        Assert.Throws<ArgumentOutOfRangeException>(() => reader.Get("a"u8, ulong.MaxValue, writer));
        Assert.Throws<ArgumentNullException>(() => reader.Get("a"u8, 1, null!));
        using TableReader other = Open(bytes, comparer: new InternalKeyComparer(BytewiseKeyComparer.Instance));
        Assert.Equal(TableLookupResult.Found, other.Get("apple"u8, 1, writer));
    }

    [Fact]
    public void Short_reads_are_corruption_and_io_failures_propagate()
    {
        byte[] bytes = Build([new(Key("apple"), [1])]);
        using IRandomAccessFile file = File(bytes);
        using var reader = TableReader.Open(file, FileName, 7, InternalKeyComparer.Bytewise, null, null);
        BlockIterator index = reader.CreateIndexIterator();
        index.SeekToFirst();
        TableBlockHandle handle = Handle(index.Value);
        file.SetLength((long)handle.Size);
        AssertCorrupt(() => reader.ReadBlock(handle, true, false), 0);
        Assert.Equal(BlockTrailerStatus.ChecksumMismatch, reader.CheckBlock(handle).Status);
        var fs = new InMemoryFileSystem();
        fs.CreateDirectory("read-errors");
        using IRandomAccessFile faulty = fs.CreateFile(Path.Combine("read-errors", FileName));
        faulty.Write(bytes, 0);
        fs.InjectFault(FileSystemOperation.Read);
        Assert.Throws<IOException>(() => TableReader.Open(faulty, FileName, 7, InternalKeyComparer.Bytewise, null, null));
        Assert.Equal(bytes.Length, faulty.Length);
        using var intact = TableReader.Open(faulty, FileName, 7, InternalKeyComparer.Bytewise, null, null);
        fs.InjectFault(FileSystemOperation.Read);
        Assert.Throws<IOException>(() => intact.ReadBlock(handle, true, false));
        fs.InjectFault(FileSystemOperation.Read);
        Assert.Throws<IOException>(() => intact.CheckBlock(handle));
    }

    [Fact]
    public void Missing_prefix_identity_is_rejected_and_internal_key_corruption_is_typed()
    {
        byte[] bytes = Build([new(Key("apple"), [1])], Options(prefix: new Prefix()));
        using TableReader intact = Open(bytes);
        var properties = BlockReader.Open(bytes.AsMemory((int)intact.PropertiesHandle.Offset, (int)intact.PropertiesHandle.Size), FileName, (long)intact.PropertiesHandle.Offset);
        var cursor = new BlockIterator(null);
        cursor.Reset(properties);
        cursor.Seek("stratum.prefix.extractor"u8);
        int name = (int)intact.PropertiesHandle.Offset + cursor.ValueOffset - cursor.Key.Length;
        bytes[name + cursor.Key.Length - 1] = (byte)'s';
        RepairTrailer(bytes, intact.PropertiesHandle);
        AssertCorrupt(() => Open(bytes), (long)intact.PropertiesHandle.Offset);
        byte[] broken = WrapEntries([0, 1, 0, 97, 0, 3, 0, 98, 99, 100], 0, 9);
        AssertCorrupt(() => BlockReader.Open(broken, FileName, 87).Validate(null), 87);
        byte[] duplicateEmpty = WrapEntries([0, 0, 0, 0, 0, 0], 0);
        AssertCorrupt(() => BlockReader.Open(duplicateEmpty, FileName, 87).Validate(null), 87);
    }
}
