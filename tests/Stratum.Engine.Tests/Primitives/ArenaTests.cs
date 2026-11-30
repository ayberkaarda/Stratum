using Stratum.Engine.Primitives;

namespace Stratum.Engine.Tests.Primitives;

public sealed class ArenaTests
{
    private const int Seed = 777;

    [Fact]
    public void DefaultChunkSize_IsOneMebibyte()
    {
        var arena = new Arena();

        Assert.Equal(1 << 20, Arena.DefaultChunkSize);
        Assert.Equal(Arena.DefaultChunkSize, arena.ChunkSize);
        Assert.Equal(0, arena.ChunkCount);
        Assert.Equal(0, arena.ReservedBytes);
        Assert.Equal(0, arena.AllocatedBytes);
    }

    [Fact]
    public void Constructor_RejectsNonPositiveChunkSize()
    {
        Assert.Throws<ArgumentOutOfRangeException>("chunkSize", () => new Arena(0));
        Assert.Throws<ArgumentOutOfRangeException>("chunkSize", () => new Arena(-1));
    }

    [Fact]
    public void Allocate_EmptyYieldsDefaultSlotWithoutReservingMemory()
    {
        var arena = new Arena(16);

        ArenaSlot slot = arena.Allocate(0, out Span<byte> destination);

        Assert.True(destination.IsEmpty);
        Assert.Equal(0, slot.Chunk);
        Assert.Equal(0, slot.Offset);
        Assert.Equal(0, slot.Length);
        Assert.True(arena.Read(slot).IsEmpty);
        Assert.True(arena.Read(default).IsEmpty);
        Assert.Equal(0, arena.ChunkCount);
        Assert.Equal(0, arena.ReservedBytes);
    }

    [Fact]
    public void Allocate_PacksSmallAllocationsIntoOneChunk()
    {
        var arena = new Arena(16);

        ArenaSlot first = arena.Allocate("apple"u8);
        ArenaSlot second = arena.Allocate("red"u8);
        ArenaSlot third = arena.Allocate(8, out Span<byte> destination);
        destination.Fill(0x5A);

        Assert.Equal((0, 0, 5), (first.Chunk, first.Offset, first.Length));
        Assert.Equal((0, 5, 3), (second.Chunk, second.Offset, second.Length));
        Assert.Equal((0, 8, 8), (third.Chunk, third.Offset, third.Length));
        Assert.Equal("apple"u8.ToArray(), arena.Read(first).ToArray());
        Assert.Equal("red"u8.ToArray(), arena.Read(second.Chunk, second.Offset, second.Length).ToArray());
        Assert.All(arena.Read(third).ToArray(), b => Assert.Equal(0x5A, b));
        Assert.Equal(1, arena.ChunkCount);
        Assert.Equal(16, arena.ReservedBytes);
        Assert.Equal(16, arena.AllocatedBytes);
    }

    [Fact]
    public void Allocate_OpensNewChunkWhenTheRestDoesNotFit()
    {
        var arena = new Arena(16);

        arena.Allocate(new byte[10]);
        ArenaSlot next = arena.Allocate(new byte[7]);
        ArenaSlot fill = arena.Allocate(new byte[9]);

        Assert.Equal((1, 0), (next.Chunk, next.Offset));
        Assert.Equal((1, 7), (fill.Chunk, fill.Offset));
        Assert.Equal(2, arena.ChunkCount);
        Assert.Equal(32, arena.ReservedBytes);
        Assert.Equal(26, arena.AllocatedBytes);
    }

    [Fact]
    public void Allocate_GivesOversizedEntriesADedicatedChunk()
    {
        var arena = new Arena(16);
        ArenaSlot small = arena.Allocate("ab"u8);

        byte[] large = new byte[40];
        new Random(Seed).NextBytes(large);
        ArenaSlot oversized = arena.Allocate(large);
        ArenaSlot afterwards = arena.Allocate("cd"u8);

        Assert.Equal((1, 0, 40), (oversized.Chunk, oversized.Offset, oversized.Length));
        Assert.Equal((0, 2), (afterwards.Chunk, afterwards.Offset));
        Assert.Equal(large, arena.Read(oversized).ToArray());
        Assert.Equal("ab"u8.ToArray(), arena.Read(small).ToArray());
        Assert.Equal(16 + 40, arena.ReservedBytes);
        Assert.Equal(44, arena.AllocatedBytes);
    }

    [Fact]
    public void Allocate_ExactChunkSizeUsesARegularChunk()
    {
        var arena = new Arena(16);

        ArenaSlot exact = arena.Allocate(new byte[16]);

        Assert.Equal((0, 0, 16), (exact.Chunk, exact.Offset, exact.Length));
        Assert.Equal(16, arena.ReservedBytes);
    }

    [Fact]
    public void Allocate_RejectsNegativeLength() =>
        Assert.Throws<ArgumentOutOfRangeException>("length", () => new Arena(16).Allocate(-1, out _));

    [Fact]
    public void Read_RejectsLocationsOutsideTheArena()
    {
        var arena = new Arena(16);
        arena.Allocate(new byte[4]);

        Assert.Throws<ArgumentOutOfRangeException>("chunk", () => arena.Read(1, 0, 1));
        Assert.Throws<ArgumentOutOfRangeException>("chunk", () => arena.Read(-1, 0, 1));
        Assert.Throws<ArgumentOutOfRangeException>("chunk", () => arena.Read(100, 0, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => arena.Read(0, 10, 7));
        Assert.Throws<ArgumentOutOfRangeException>(() => arena.Read(0, -1, 2));
    }

    [Fact]
    public void Allocate_RandomSizesStayIntactAcrossDirectoryGrowth()
    {
        var random = new Random(Seed);
        var arena = new Arena(64);
        var expected = new List<(ArenaSlot Slot, byte[] Bytes)>();
        long total = 0;

        for (int index = 0; index < 2000; index++)
        {
            byte[] bytes = new byte[random.Next(0, 100)];
            random.NextBytes(bytes);
            expected.Add((arena.Allocate(bytes), bytes));
            total += bytes.Length;
        }

        Assert.True(arena.ChunkCount > 100, $"seed {Seed}: only {arena.ChunkCount} chunks.");
        Assert.Equal(total, arena.AllocatedBytes);
        Assert.True(arena.ReservedBytes >= total);
        for (int index = 0; index < expected.Count; index++)
        {
            Assert.True(
                arena.Read(expected[index].Slot).SequenceEqual(expected[index].Bytes),
                $"seed {Seed}: allocation {index} changed.");
        }
    }

    [Fact]
    public async Task Read_ObservesPayloadsPublishedThroughVolatileLinks()
    {
        // 4-byte payloads in 256-byte chunks: 64 payloads per chunk, so payload id lives in chunk (id - 1) / 64.
        // The partial point of each stage is the first payload of chunk 4, 8, ..., 256, which forces a directory
        // growth (initial capacity 4, doubling); readers must observe it while the stage is still in progress.
        const int PerChunk = 64;
        const int Count = 20_000;
        var stages = new List<(int Partial, int End)>();
        for (int capacity = 4; capacity <= 256; capacity *= 2)
        {
            stages.Add(((PerChunk * capacity) + 1, (PerChunk * capacity) + 33));
        }

        stages.Add((19_000, Count));
        var arena = new Arena(PerChunk * 4);
        int[] chunk = new int[Count + 1];
        int[] offset = new int[Count + 1];
        int[] published = new int[1];
        int next = 1;

        await StagedPublication.RunAsync(
            readerCount: 3,
            stages,
            publishThrough: through =>
            {
                for (; next <= through; next++)
                {
                    ArenaSlot slot = arena.Allocate(4, out Span<byte> destination);
                    BitConverter.TryWriteBytes(destination, next);
                    chunk[next] = slot.Chunk;
                    offset[next] = slot.Offset;
                    VolatileLinks.Store(published, 0, next);
                }

                Assert.Equal(((through - 1) / PerChunk) + 1, arena.ChunkCount);
            },
            observe: () =>
            {
                int last = VolatileLinks.Load(published, 0);
                for (int id = Math.Max(1, last - 8); id <= last; id++)
                {
                    int slotChunk = Volatile.Read(ref chunk[id]);
                    ReadOnlySpan<byte> bytes = arena.Read(slotChunk, Volatile.Read(ref offset[id]), 4);
                    if (BitConverter.ToInt32(bytes) != id || slotChunk != (id - 1) / PerChunk)
                    {
                        throw new InvalidOperationException($"Node {id} was visible before its payload.");
                    }
                }

                return last;
            });

        Assert.Equal(Count * 4L, arena.AllocatedBytes);
    }

    [Fact]
    public void GetWritable_FillsAReservedRegionInSteps()
    {
        var arena = new Arena(16);
        ArenaSlot region = arena.Allocate(10, out _);

        "abc"u8.CopyTo(arena.GetWritable(region.Chunk, region.Offset, 3));
        "defg"u8.CopyTo(arena.GetWritable(region.Chunk, region.Offset + 3, 4));

        Assert.Equal("abcdefg"u8.ToArray(), arena.Read(region.Chunk, region.Offset, 7).ToArray());
        Assert.True(arena.GetWritable(region.Chunk, region.Offset, 0).IsEmpty);
    }

    [Fact]
    public void GetWritable_RejectsLocationsOutsideTheArena()
    {
        var arena = new Arena(16);

        Assert.Throws<ArgumentOutOfRangeException>("chunk", () => arena.GetWritable(0, 0, 1));
        arena.Allocate(4, out _);
        Assert.Throws<ArgumentOutOfRangeException>("chunk", () => arena.GetWritable(1, 0, 1));
        Assert.Throws<ArgumentOutOfRangeException>("chunk", () => arena.GetWritable(-1, 0, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => arena.GetWritable(0, 10, 7));
    }
}
