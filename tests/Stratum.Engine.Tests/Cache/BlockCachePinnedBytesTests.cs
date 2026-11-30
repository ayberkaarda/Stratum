using System.Diagnostics.Metrics;
using System.Text;
using Stratum.Engine.Cache;
using Stratum.Engine.Diagnostics;
using Stratum.Engine.SSTable;
using Stratum.Engine.Tests.Diagnostics;
using Stratum.Engine.Tests.SSTable;

namespace Stratum.Engine.Tests.Cache;

public sealed class BlockCachePinnedBytesTests
{
    private static BlockBuffer Block(int length)
    {
        var buffer = BlockBuffer.Rent(length);
        buffer.GetWritableSpan().Fill(1);
        return buffer;
    }

    [Fact]
    public void CacheHitsPinOnceAndReleaseBackToZero()
    {
        var cache = new BlockCache(100_000, 2);
        BlockBuffer block = Block(100);
        Assert.True(cache.TryInsert(1, 0, block));
        Assert.Equal(100, cache.PinnedBytes);

        block.Release();
        Assert.Equal(0, cache.PinnedBytes);
        Assert.True(cache.TryGet(1, 0, out BlockBuffer? first));
        Assert.True(cache.TryGet(1, 0, out BlockBuffer? second));
        Assert.Equal(100, cache.PinnedBytes);
        first.Release();
        Assert.Equal(100, cache.PinnedBytes);
        second.Release();
        Assert.Equal(0, cache.PinnedBytes);
        Assert.Equal(100 + BlockCache.EntryOverheadBytes, cache.ResidentBytes);
    }

    [Fact]
    public void EvictedButPinnedBlocksStayCountedUntilReleased()
    {
        var cache = new BlockCache(100_000, 1);
        BlockBuffer block = Block(200);
        cache.TryInsert(5, 0, block);
        block.Release();
        Assert.True(cache.TryGet(5, 0, out BlockBuffer? pin));

        cache.EraseFile(5);
        Assert.Equal(0, cache.ResidentBytes);
        Assert.Equal(200, cache.PinnedBytes);
        pin.Release();
        Assert.Equal(0, cache.PinnedBytes);

        BlockBuffer other = Block(50);
        cache.TryInsert(6, 0, other);
        cache.Dispose();
        Assert.Equal(50, cache.PinnedBytes);
        other.Release();
        Assert.Equal(0, cache.PinnedBytes);
    }

    [Fact]
    public void CapacityEvictionDoesNotChangePinnedBytesOfOtherHolders()
    {
        var cache = new BlockCache(2 * (100 + BlockCache.EntryOverheadBytes), 1);
        BlockBuffer a = Block(100), b = Block(100), c = Block(100);
        cache.TryInsert(1, 0, a);
        cache.TryInsert(2, 0, b);
        Assert.Equal(200, cache.PinnedBytes);
        cache.TryInsert(3, 0, c);

        Assert.Equal(300, cache.PinnedBytes);
        a.Release();
        b.Release();
        c.Release();
        Assert.Equal(0, cache.PinnedBytes);
    }

    [Fact]
    public void TransientBlocksAreCountedWhileHeld()
    {
        var cache = new BlockCache(100_000, 1);
        BlockBuffer transient = Block(300);

        cache.TrackPinnedBlock(transient);
        cache.TrackPinnedBlock(transient);
        Assert.Equal(300, cache.PinnedBytes);
        transient.Release();
        Assert.Equal(0, cache.PinnedBytes);
    }

    [Fact]
    public void ABlockTrackedByAnotherCacheIsNotCountedTwice()
    {
        var first = new BlockCache(100_000, 1);
        var second = new BlockCache(100_000, 1);
        BlockBuffer block = Block(10);

        first.TrackPinnedBlock(block);
        second.TrackPinnedBlock(block);

        Assert.Equal(10, first.PinnedBytes);
        Assert.Equal(0, second.PinnedBytes);
        block.Release();
        Assert.Equal(0, first.PinnedBytes);
    }

    [Fact]
    public void ReleasedBuffersAreNotTrackedAndOverReleaseThrows()
    {
        var cache = new BlockCache(100_000, 1);
        BlockBuffer block = Block(10);
        block.Release();

        cache.TrackPinnedBlock(block);

        Assert.Equal(0, cache.PinnedBytes);
        Assert.False(cache.TryInsert(1, 0, block));
        Assert.Throws<InvalidOperationException>(block.Release);

        BlockBuffer mapped = Block(10);
        cache.TryInsert(2, 0, mapped);
        mapped.Release();
        Assert.Throws<InvalidOperationException>(mapped.Release);
        Assert.Equal(0, cache.PinnedBytes);
    }

    [Fact]
    public void ResizingATrackedBufferKeepsTheChargeExact()
    {
        var cache = new BlockCache(100_000, 1);
        BlockBuffer shrunk = Block(100);
        cache.TrackPinnedBlock(shrunk);
        Assert.Equal(100, cache.PinnedBytes);
        shrunk.Shrink(40);
        Assert.Equal(40, cache.PinnedBytes);
        shrunk.Release();
        Assert.Equal(0, cache.PinnedBytes);

        BlockBuffer replaced = Block(100);
        cache.TrackPinnedBlock(replaced);
        replaced.ReplaceContents(System.Buffers.ArrayPool<byte>.Shared.Rent(250), 250);
        Assert.Equal(250, cache.PinnedBytes);
        replaced.Release();
        Assert.Equal(0, cache.PinnedBytes);
    }

    [Fact]
    public void ReferenceCountSaturatesInsteadOfCarryingIntoTheFlags()
    {
        BlockBuffer block = Block(10);
        typeof(BlockBuffer).GetField("_state", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(block, 0x0FFFFFFF);

        Assert.False(block.TryAddReference());
        Assert.Equal(0x0FFFFFFF, block.ReferenceCount);
        Assert.Throws<ObjectDisposedException>(block.AddReference);
        block.Release();
        Assert.Equal(0x0FFFFFFE, block.ReferenceCount);
    }

    [Fact]
    public void ReaderCountsIteratorPositionsAndTransientReads()
    {
        var entries = new List<KeyValuePair<byte[], byte[]>>();
        for (int index = 0; index < 60; index++)
        {
            entries.Add(new(TableTestSupport.Key($"k{index:D3}", (ulong)index + 1), Encoding.ASCII.GetBytes($"value-{index}")));
        }

        byte[] bytes = TableTestSupport.Build(entries, TableTestSupport.Options(target: 128, bits: 0));
        var cache = new BlockCache(1_000_000, 1);
        using TableReader reader = TableTestSupport.Open(bytes, cache);

        TableIterator cached = reader.CreateIterator(fillCache: true);
        cached.SeekToFirst();
        Assert.True(cached.IsValid);
        long held = cache.PinnedBytes;
        Assert.True(held > 0);
        cached.Dispose();
        Assert.Equal(0, cache.PinnedBytes);
        Assert.True(cache.EntryCount > 0);

        TableIterator hit = reader.CreateIterator(fillCache: true);
        hit.SeekToFirst();
        Assert.Equal(held, cache.PinnedBytes);
        hit.Dispose();
        Assert.Equal(0, cache.PinnedBytes);

        var transientCache = new BlockCache(1_000_000, 1);
        using TableReader transientReader = TableTestSupport.Open(bytes, transientCache);
        TableIterator transient = transientReader.CreateIterator(fillCache: false);
        transient.SeekToLast();
        Assert.True(transientCache.PinnedBytes > 0);
        Assert.Equal(0, transientCache.EntryCount);
        transient.Dispose();
        Assert.Equal(0, transientCache.PinnedBytes);
    }

    [Fact]
    public async Task ConcurrentPinsReturnToZeroAndAreVisibleThroughTheGauge()
    {
        var cache = new BlockCache(10_000_000, 4);
        for (int index = 0; index < 16; index++)
        {
            BlockBuffer block = Block(64 + index);
            Assert.True(cache.TryInsert(1, (ulong)index * 4096, block));
            block.Release();
        }

        using var metrics = new EngineMetrics("pins", new NullMetricsSource(() => cache.PinnedBytes));
        using var reader = new GaugeReader(metrics.Meter);
        Assert.Equal(0, reader.ReadPinned());

        using var start = new Barrier(8);
        Task[] workers = Enumerable.Range(0, 8).Select(worker => Task.Run(() =>
        {
            var random = new Random(worker);
            start.SignalAndWait();
            var held = new List<BlockBuffer>();
            for (int step = 0; step < 20_000; step++)
            {
                if (held.Count < 4 && random.Next(2) == 0)
                {
                    if (cache.TryGet(1, (ulong)random.Next(16) * 4096, out BlockBuffer? pin))
                    {
                        held.Add(pin);
                    }
                }
                else if (held.Count > 0)
                {
                    int at = random.Next(held.Count);
                    held[at].Release();
                    held.RemoveAt(at);
                }
            }

            foreach (BlockBuffer pin in held)
            {
                pin.Release();
            }
        })).ToArray();
        await Task.WhenAll(workers);

        Assert.Equal(0, cache.PinnedBytes);
        Assert.Equal(0, reader.ReadPinned());

        Assert.True(cache.TryGet(1, 0, out BlockBuffer? one));
        Assert.True(cache.TryGet(1, 4096, out BlockBuffer? two));
        Assert.Equal(64 + 65, cache.PinnedBytes);
        Assert.Equal(64 + 65, reader.ReadPinned());
        one.Release();
        two.Release();
        Assert.Equal(0, reader.ReadPinned());
    }

    private sealed class GaugeReader : IDisposable
    {
        private readonly MeterListener _listener = new();
        private long _value = -1;

        public GaugeReader(Meter meter)
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (ReferenceEquals(instrument.Meter, meter) && instrument.Name == "stratum.cache.pinned.bytes")
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((_, value, _, _) => _value = value);
            _listener.Start();
        }

        public long ReadPinned()
        {
            _listener.RecordObservableInstruments();
            return _value;
        }

        public void Dispose() => _listener.Dispose();
    }
}
