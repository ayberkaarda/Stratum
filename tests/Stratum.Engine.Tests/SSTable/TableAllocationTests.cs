using System.Buffers;
using Stratum.Engine.Cache;
using Stratum.Engine.IO;
using Stratum.Engine.Primitives.Comparers;
using Stratum.Engine.SSTable;
using Stratum.Engine.Tests.SSTable.Golden;
using static Stratum.Engine.Tests.SSTable.TableTestSupport;

namespace Stratum.Engine.Tests.SSTable;

[Collection(AllocationTestGroup.Name)]
public sealed class TableAllocationTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(false, BlockCompression.None)]
    [InlineData(false, BlockCompression.Deflate)]
    [InlineData(false, BlockCompression.Zstd)]
    [InlineData(true, BlockCompression.None)]
    public void Cache_miss_get_allocates_only_one_block_buffer(bool physical, BlockCompression compression)
    {
        string path = Path.Combine(GoldenTables.FindGoldenDirectory() ?? Path.Combine(AppContext.BaseDirectory, "SSTable", "Golden"), "two-entries.sst");
        using TableReader reader = physical
            ? TableReader.Open(new PhysicalFileSystem().OpenFile(path), "two-entries.sst", 0, InternalKeyComparer.Bytewise, null, null)
            : Open(Build([new(Key("apple"), compression == BlockCompression.None ? [1] : new byte[512])], Options(compression: compression, bits: 0)));
        BlockIterator index = reader.CreateIndexIterator();
        index.SeekToFirst();
        Assert.Equal((byte)compression, reader.CheckBlock(Handle(index.Value)).CompressionByte);
        var destination = new ArrayBufferWriter<byte>(1024);
        long allocation = AllocationMeter.MeasureSteadyState(_ =>
        {
            destination.Clear();
            if (reader.Get("apple"u8, 1, destination, false) != TableLookupResult.Found)
            {
                throw new InvalidOperationException("Expected the stored value.");
            }
        }, 1000);
        // Fault-injection bookkeeping in InMemoryFileSystem allocates a 32-byte boundary scope per read.
        long limit = physical ? 32000 : 64000;
        output.WriteLine($"Cache-miss allocation ({(physical ? "physical" : "in-memory")}, {compression}): {allocation / 1000.0} bytes/call.");
        Assert.True(allocation <= limit, $"Cache-miss allocation: {allocation / 1000.0} bytes/call; limit: {limit / 1000} bytes/call (one BlockBuffer plus file-system bookkeeping).");
    }
    [Fact]
    public void Alternating_comparers_reuse_lookup_buffers_on_cache_hits()
    {
        byte[] bytes = Build([new(Key("apple"), [1])], Options(bits: 0));
        using var firstCache = new BlockCache(1024 * 1024, 1);
        using var secondCache = new BlockCache(1024 * 1024, 1);
        using TableReader first = Open(bytes, firstCache);
        using TableReader second = Open(bytes, secondCache, comparer: new InternalKeyComparer(BytewiseKeyComparer.Instance));
        var destination = new ArrayBufferWriter<byte>(16);
        long allocation = AllocationMeter.MeasureSteadyState(i =>
        {
            destination.Clear();
            TableReader reader = i % 2 == 0 ? first : second;
            if (reader.Get("apple"u8, 1, destination) != TableLookupResult.Found)
            {
                throw new InvalidOperationException("Expected the stored value.");
            }
        }, 1000);
        Assert.Equal(0, allocation);
    }
}
