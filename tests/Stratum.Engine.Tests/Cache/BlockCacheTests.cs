using Stratum.Engine.Cache;
using Stratum.Engine.SSTable;

namespace Stratum.Engine.Tests.Cache;

[Collection(AllocationTestGroup.Name)]
public sealed class BlockCacheTests
{
    private const int Overhead = BlockCache.EntryOverheadBytes;

    private static BlockBuffer Block(int length, byte fill = 7)
    {
        var buffer = BlockBuffer.Rent(length);
        buffer.GetWritableSpan().Fill(fill);
        return buffer;
    }

    [Fact]
    public void Constructor_RejectsInvalidArguments()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new BlockCache(-1, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new BlockCache(10, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new BlockCache(10, 3));
        var cache = new BlockCache(100, 4);
        Assert.Equal(100, cache.CapacityBytes);
        Assert.Equal(4, cache.ShardCount);
    }

    [Fact]
    public void InsertNull_Throws()
    {
        var cache = new BlockCache(1000, 1);
        Assert.Throws<ArgumentNullException>(() => cache.TryInsert(1, 0, null!));
    }

    [Fact]
    public void HitAndMissCounters_TrackLookups()
    {
        var cache = new BlockCache(10_000, 1);
        BlockBuffer block = Block(100);

        Assert.False(cache.TryGet(1, 0, out BlockBuffer? none));
        Assert.Null(none);
        Assert.True(cache.TryInsert(1, 0, block));
        Assert.True(cache.TryGet(1, 0, out BlockBuffer? pin));
        Assert.Same(block, pin);
        Assert.True(cache.TryGet(1, 0, out BlockBuffer? pin2));
        Assert.False(cache.TryGet(1, 4096, out _));
        Assert.False(cache.TryGet(2, 0, out _));

        Assert.Equal(2, cache.Hits);
        Assert.Equal(3, cache.Misses);
        Assert.Equal(5, cache.Requests);
        Assert.Equal(1, cache.EntryCount);
        Assert.Equal(100 + Overhead, cache.ResidentBytes);
        Assert.Equal(4, block.ReferenceCount);
        pin.Release();
        pin2.Release();
        block.Release();
        Assert.Equal(1, block.ReferenceCount);
    }

    [Fact]
    public void Insert_TakesItsOwnReferenceAndLeavesTheCallersAlone()
    {
        var cache = new BlockCache(10_000, 1);
        BlockBuffer block = Block(10);
        Assert.True(cache.TryInsert(1, 0, block));
        Assert.Equal(2, block.ReferenceCount);
        block.Release();
        Assert.Equal(1, block.ReferenceCount);
        Assert.True(cache.TryGet(1, 0, out BlockBuffer? pin));
        Assert.Equal(10, pin.Span.Length);
        pin.Release();
    }

    [Fact]
    public void DuplicateInsert_ReturnsFalseAndTakesNoReference()
    {
        var cache = new BlockCache(10_000, 1);
        BlockBuffer first = Block(10);
        BlockBuffer second = Block(10, 9);
        Assert.True(cache.TryInsert(1, 0, first));
        Assert.False(cache.TryInsert(1, 0, second));
        Assert.Equal(2, first.ReferenceCount);
        Assert.Equal(1, second.ReferenceCount);
        Assert.Equal(1, cache.EntryCount);
        Assert.True(cache.TryGet(1, 0, out BlockBuffer? pin));
        Assert.Same(first, pin);
        pin.Release();
    }

    [Fact]
    public void InsertingAReleasedBuffer_IsRefused()
    {
        var cache = new BlockCache(10_000, 1);
        BlockBuffer block = Block(10);
        block.Release();
        Assert.False(cache.TryInsert(1, 0, block));
        Assert.Equal(0, cache.EntryCount);
    }

    [Fact]
    public void ZeroCapacity_NeverInserts()
    {
        var cache = new BlockCache(0, 4);
        BlockBuffer block = Block(0);
        Assert.False(cache.TryInsert(1, 0, block));
        Assert.Equal(1, block.ReferenceCount);
        Assert.Equal(0, cache.ResidentBytes);
        Assert.False(cache.TryGet(1, 0, out _));
    }

    [Fact]
    public void OversizedBlock_IsNotInserted()
    {
        var cache = new BlockCache(4 * (500 + Overhead), 4);
        BlockBuffer fits = Block(500);
        BlockBuffer tooBig = Block(501);
        Assert.True(cache.TryInsert(1, 0, fits));
        Assert.False(cache.TryInsert(1, 8, tooBig));
        Assert.Equal(1, tooBig.ReferenceCount);
        Assert.Equal(1, cache.EntryCount);
    }

    [Fact]
    public void ShardCapacity_RoundsUp()
    {
        // 3 bytes over 2 shards: the ceiling is 2 per shard, so no block fits (the charge is at least 96).
        var tiny = new BlockCache(3, 2);
        Assert.False(tiny.TryInsert(1, 0, Block(0)));

        // 2 * 97 + 1 bytes over 2 shards: the ceiling is 98, so a block of 2 bytes (charge 98) fits.
        var cache = new BlockCache((2 * (Overhead + 1)) + 1, 2);
        Assert.True(cache.TryInsert(1, 0, Block(2)));
    }

    [Fact]
    public void Eviction_FollowsLeastRecentlyUsedOrder()
    {
        int charge = 100 + Overhead;
        var cache = new BlockCache(3L * charge, 1);
        BlockBuffer[] blocks = [Block(100), Block(100), Block(100), Block(100)];
        for (ulong index = 0; index < 3; index++)
        {
            Assert.True(cache.TryInsert(1, index, blocks[index]));
        }

        // Touch 0 so that 1 becomes the least recently used entry.
        Assert.True(cache.TryGet(1, 0, out BlockBuffer? pin));
        pin.Release();
        Assert.True(cache.TryInsert(1, 3, blocks[3]));

        Assert.True(cache.TryGet(1, 0, out pin));
        pin.Release();
        Assert.False(cache.TryGet(1, 1, out _));
        Assert.True(cache.TryGet(1, 2, out pin));
        pin.Release();
        Assert.True(cache.TryGet(1, 3, out pin));
        pin.Release();
        Assert.Equal(3, cache.EntryCount);
        Assert.Equal(3L * charge, cache.ResidentBytes);
        Assert.Equal(1, blocks[1].ReferenceCount);
        Assert.Equal(2, blocks[0].ReferenceCount);
    }

    [Fact]
    public void Eviction_EvictsSeveralEntriesForOneLargeInsert()
    {
        var cache = new BlockCache(1000, 1);
        BlockBuffer[] small = [Block(100), Block(100), Block(100)];
        for (ulong index = 0; index < 3; index++)
        {
            Assert.True(cache.TryInsert(1, index, small[index]));
        }

        BlockBuffer large = Block(1000 - Overhead);
        Assert.True(cache.TryInsert(1, 99, large));
        Assert.Equal(1, cache.EntryCount);
        Assert.Equal(1000, cache.ResidentBytes);
        foreach (BlockBuffer block in small)
        {
            Assert.Equal(1, block.ReferenceCount);
        }
    }

    [Fact]
    public void UnpinnedResidentBytes_NeverExceedCapacity()
    {
        var cache = new BlockCache(5000, 4);
        var random = new Random(11);
        for (ulong index = 0; index < 2000; index++)
        {
            BlockBuffer block = Block(random.Next(0, 300));
            _ = cache.TryInsert(index % 7, index, block);
            block.Release();
            Assert.True(cache.ResidentBytes <= 5000);
        }
    }

    [Fact]
    public void PinnedBlock_SurvivesEvictionAndIsFreedOnLastRelease()
    {
        var cache = new BlockCache(100 + Overhead, 1);
        BlockBuffer first = Block(100, 42);
        Assert.True(cache.TryInsert(1, 0, first));
        first.Release();
        Assert.True(cache.TryGet(1, 0, out BlockBuffer? pin));
        Assert.Equal(2, pin.ReferenceCount);

        BlockBuffer second = Block(100, 43);
        Assert.True(cache.TryInsert(1, 1, second));
        Assert.False(cache.TryGet(1, 0, out _));

        Assert.Equal(1, pin.ReferenceCount);
        Assert.All(pin.Span.ToArray(), value => Assert.Equal(42, value));
        pin.Release();
        Assert.Equal(0, pin.ReferenceCount);
        Assert.Throws<ObjectDisposedException>(() => pin.Span.Length);
    }

    [Fact]
    public void EraseFile_DropsOnlyThatFile()
    {
        var cache = new BlockCache(100_000, 4);
        var blocks = new BlockBuffer[30];
        for (int index = 0; index < blocks.Length; index++)
        {
            blocks[index] = Block(10);
            Assert.True(cache.TryInsert((ulong)(index % 3), (ulong)index, blocks[index]));
        }

        Assert.True(cache.TryGet(0, 3, out BlockBuffer? pin));
        cache.EraseFile(0);

        Assert.Equal(20, cache.EntryCount);
        Assert.Equal(20L * (10 + Overhead), cache.ResidentBytes);
        for (int index = 0; index < blocks.Length; index++)
        {
            bool mapped = cache.TryGet((ulong)(index % 3), (ulong)index, out BlockBuffer? again);
            Assert.Equal(index % 3 != 0, mapped);
            if (mapped)
            {
                again!.Release();
            }

            int expected = mapped || index == 3 ? 2 : 1;
            Assert.Equal(expected, blocks[index].ReferenceCount);
        }

        pin.Release();
        Assert.Equal(1, blocks[3].ReferenceCount);
        cache.EraseFile(12345);
        Assert.Equal(20, cache.EntryCount);
    }

    [Fact]
    public void Dispose_DropsMappingsKeepsPinsAndRefusesInserts()
    {
        var cache = new BlockCache(10_000, 2);
        BlockBuffer block = Block(10, 5);
        Assert.True(cache.TryInsert(1, 0, block));
        block.Release();
        Assert.True(cache.TryGet(1, 0, out BlockBuffer? pin));

        cache.Dispose();
        cache.Dispose();

        Assert.Equal(0, cache.EntryCount);
        Assert.Equal(0, cache.ResidentBytes);
        Assert.Equal(1, pin.ReferenceCount);
        Assert.Equal(5, pin.Span[0]);
        BlockBuffer later = Block(10);
        Assert.False(cache.TryInsert(1, 0, later));
        Assert.Equal(1, later.ReferenceCount);
        Assert.False(cache.TryGet(1, 0, out _));
        pin.Release();
    }

    [Fact]
    public void ShardSelection_SpreadsKeysOverAllShards()
    {
        // Every shard can hold exactly one one-byte block; 400 keys must reach all 16 shards.
        var cache = new BlockCache(16L * (Overhead + 1), 16);
        for (ulong index = 0; index < 400; index++)
        {
            BlockBuffer block = Block(1);
            _ = cache.TryInsert(index % 5, index * 4096, block);
            block.Release();
        }

        Assert.Equal(16, cache.EntryCount);
    }

    [Fact]
    public void Hit_AllocatesNothing()
    {
        var cache = new BlockCache(1 << 20, 16);
        for (int index = 0; index < 64; index++)
        {
            BlockBuffer block = Block(100);
            Assert.True(cache.TryInsert(3, (ulong)index * 4096, block));
            block.Release();
        }

        long allocated = AllocationMeter.MeasureSteadyState(
            index =>
            {
                bool hit = cache.TryGet(3, (ulong)(index & 63) * 4096, out BlockBuffer? pin);
                if (!hit)
                {
                    throw new InvalidOperationException("Expected a hit.");
                }

                pin!.Release();
            },
            10_000);

        Assert.Equal(0, allocated);
    }
}
