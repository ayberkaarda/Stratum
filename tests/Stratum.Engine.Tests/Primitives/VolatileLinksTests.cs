using Stratum.Engine.Primitives;

namespace Stratum.Engine.Tests.Primitives;

public sealed class VolatileLinksTests
{
    private int[][] _directory = [new int[4]];

    [Fact]
    public void Null_IsZero() => Assert.Equal(0, VolatileLinks.Null);

    [Fact]
    public void StoreAndLoad_RoundTripLinkSlots()
    {
        int[] links = new int[12];

        VolatileLinks.Store(links, 3, 42);
        VolatileLinks.Store(links, 11, int.MaxValue);

        Assert.Equal(42, VolatileLinks.Load(links, 3));
        Assert.Equal(int.MaxValue, VolatileLinks.Load(links, 11));
        Assert.Equal(VolatileLinks.Null, VolatileLinks.Load(links, 0));
        Assert.Equal(42, links[3]);
    }

    [Fact]
    public void StoreAndLoad_RejectInvalidSlots()
    {
        int[] links = new int[2];

        Assert.Throws<IndexOutOfRangeException>(() => VolatileLinks.Load(links, 2));
        Assert.Throws<IndexOutOfRangeException>(() => VolatileLinks.Store(links, -1, 1));
        Assert.Throws<NullReferenceException>(() => VolatileLinks.Load(null!, 0));
    }

    [Fact]
    public void PublishDirectory_ReplacesTheVisibleDirectory()
    {
        int[][] original = VolatileLinks.LoadDirectory(ref _directory);
        int[][] grown = [original[0], new int[4]];

        VolatileLinks.PublishDirectory(ref _directory, grown);

        Assert.Same(grown, VolatileLinks.LoadDirectory(ref _directory));
        Assert.Same(original[0], _directory[0]);
    }

    [Fact]
    public void PublishDirectory_RejectsNull()
    {
        Assert.Throws<ArgumentNullException>("directory", () => VolatileLinks.PublishDirectory(ref _directory, null!));
        Assert.NotNull(_directory);
    }

    [Fact]
    public async Task Readers_NeverObserveUninitializedNodes()
    {
        // A single writer appends nodes to a sorted singly linked list whose slabs grow through directory
        // publication; readers traverse concurrently and check that every reachable node is fully initialized.
        // The partial point of each stage is the first node of a new slab, so readers traverse through a freshly
        // published directory while the stage is still in progress.
        const int SlabSize = 64;
        const int Count = 5_000;
        const int StageSize = 500;
        var list = new SlabList(SlabSize);
        var stages = new List<(int Partial, int End)>();
        for (int start = 0; start < Count; start += StageSize)
        {
            stages.Add((((start / SlabSize) + 2) * SlabSize, start + StageSize));
        }

        int next = 1;

        await StagedPublication.RunAsync(
            readerCount: 3,
            stages,
            publishThrough: through =>
            {
                for (; next <= through; next++)
                {
                    list.Append(next);
                }
            },
            observe: () =>
            {
                int seen = list.Traverse();
                if (list.SlabCount < (seen / SlabSize) + 1)
                {
                    throw new InvalidOperationException($"{seen} nodes were reachable through {list.SlabCount} slabs.");
                }

                return seen;
            });

        Assert.Equal(Count, list.Traverse());
        Assert.Equal((Count / SlabSize) + 1, list.SlabCount);
    }

    private sealed class SlabList
    {
        private readonly int _slabSize;
        private int[][] _next;
        private int[][] _payload;
        private int _tail;

        public SlabList(int slabSize)
        {
            _slabSize = slabSize;
            _next = [new int[slabSize]];
            _payload = [new int[slabSize]];
        }

        public int SlabCount => VolatileLinks.LoadDirectory(ref _next).Length;

        public void Append(int id)
        {
            int slab = id / _slabSize;
            if (slab == _next.Length)
            {
                int[][] next = new int[_next.Length + 1][];
                int[][] payload = new int[_payload.Length + 1][];
                Array.Copy(_next, next, _next.Length);
                Array.Copy(_payload, payload, _payload.Length);
                next[slab] = new int[_slabSize];
                payload[slab] = new int[_slabSize];
                VolatileLinks.PublishDirectory(ref _payload, payload);
                VolatileLinks.PublishDirectory(ref _next, next);
            }

            _payload[slab][id % _slabSize] = (id * 7) + 1;
            VolatileLinks.Store(_next[_tail / _slabSize], _tail % _slabSize, id);
            _tail = id;
        }

        public int Traverse()
        {
            int count = 0;
            int previous = 0;
            int current = VolatileLinks.Load(VolatileLinks.LoadDirectory(ref _next)[0], 0);
            while (current != VolatileLinks.Null)
            {
                int[][] payload = VolatileLinks.LoadDirectory(ref _payload);
                int value = payload[current / _slabSize][current % _slabSize];
                if (value != (current * 7) + 1 || current <= previous)
                {
                    throw new InvalidOperationException($"Node {current} was reachable before it was initialized.");
                }

                count++;
                previous = current;
                current = VolatileLinks.Load(VolatileLinks.LoadDirectory(ref _next)[current / _slabSize], current % _slabSize);
            }

            return count;
        }
    }
}
