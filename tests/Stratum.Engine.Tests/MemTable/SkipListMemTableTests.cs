using System.Buffers;
using System.Text;
using Stratum.Engine.MemTable;
using Stratum.Engine.Primitives;
using Stratum.Engine.Primitives.Comparers;

namespace Stratum.Engine.Tests.MemTable;

[Collection(AllocationTestGroup.Name)]
public sealed class SkipListMemTableTests
{
    private const int Seed = 2201;

    [Fact]
    public void Constructor_rejects_a_null_comparer() =>
        Assert.Throws<ArgumentNullException>("comparer", () => new SkipListMemTable(null!, 1));

    [Fact]
    public void Empty_table_has_no_entries()
    {
        var table = new SkipListMemTable(InternalKeyComparer.Bytewise, 0);

        Assert.Same(InternalKeyComparer.Bytewise, table.Comparer);
        Assert.Equal(0, table.EntryCount);
        Assert.True(table.ApproximateMemoryUsage > 0);
        Assert.Equal(MemTableLookupResult.NotFound, table.Get("a"u8, InternalKey.MaxSequence, out ReadOnlySpan<byte> value));
        Assert.True(value.IsEmpty);

        MemTableIterator cursor = table.CreateIterator();
        Assert.False(cursor.IsValid);
        cursor.SeekToFirst();
        Assert.False(cursor.IsValid);
        cursor.SeekToLast();
        Assert.False(cursor.IsValid);
        cursor.Seek("a"u8, 0);
        Assert.False(cursor.IsValid);
        cursor.SeekForPrev("z"u8, 0);
        Assert.False(cursor.IsValid);
    }

    [Fact]
    public void Random_inserts_iterate_in_internal_key_order_forward_and_backward()
    {
        var random = new Random(Seed);
        (SkipListMemTable table, MemTableModel model) = BuildShuffled(random, 4000);
        List<ModelEntry> sorted = model.SortedEntries();

        Assert.Equal(sorted.Count, table.EntryCount);
        MemTableIterator cursor = table.CreateIterator();
        cursor.SeekToFirst();
        for (int i = 0; i < sorted.Count; i++)
        {
            AssertAt(cursor, sorted[i], $"seed {Seed}, forward index {i}");
            cursor.Next();
        }

        Assert.False(cursor.IsValid);

        cursor.SeekToLast();
        for (int i = sorted.Count - 1; i >= 0; i--)
        {
            AssertAt(cursor, sorted[i], $"seed {Seed}, backward index {i}");
            cursor.Prev();
        }

        Assert.False(cursor.IsValid);
        cursor.Next();
        Assert.False(cursor.IsValid);
        cursor.Prev();
        Assert.False(cursor.IsValid);
    }

    [Fact]
    public void Seek_and_SeekForPrev_find_present_and_absent_internal_keys()
    {
        var random = new Random(Seed + 1);
        (SkipListMemTable table, MemTableModel model) = BuildShuffled(random, 1500);
        List<ModelEntry> sorted = model.SortedEntries();
        MemTableIterator cursor = table.CreateIterator();

        for (int round = 0; round < 3000; round++)
        {
            byte[] key;
            ulong trailer;
            if (round % 2 == 0)
            {
                ModelEntry present = sorted[random.Next(sorted.Count)];
                key = present.Key;
                trailer = present.Trailer;
            }
            else
            {
                key = MemTableData.SmallKey(random);
                trailer = round % 3 == 0 ? ulong.MaxValue : round % 5 == 0 ? 0 : (ulong)random.NextInt64(0, 4000) << 8;
            }

            int first = sorted.FindIndex(e => InternalKeyComparer.Bytewise.Compare(e.Key, e.Trailer, key, trailer) >= 0);
            cursor.Seek(key, trailer);
            string context = $"seed {Seed + 1}, round {round}, {MemTableData.Text(key)}/{trailer:X}";
            if (first < 0)
            {
                Assert.False(cursor.IsValid, context);
            }
            else
            {
                AssertAt(cursor, sorted[first], context);
            }

            int last = sorted.FindLastIndex(e => InternalKeyComparer.Bytewise.Compare(e.Key, e.Trailer, key, trailer) <= 0);
            cursor.SeekForPrev(key, trailer);
            if (last < 0)
            {
                Assert.False(cursor.IsValid, context);
            }
            else
            {
                AssertAt(cursor, sorted[last], context);
            }
        }
    }

    [Fact]
    public void Equal_internal_key_throws_and_leaves_the_table_unchanged()
    {
        var table = new SkipListMemTable(InternalKeyComparer.Bytewise, 7);
        table.Add(5, EntryType.Put, "key"u8, "v1"u8);
        table.Add(5, EntryType.Delete, "key"u8, default);
        table.Add(4, EntryType.Put, "key"u8, "old"u8);
        long memory = table.ApproximateMemoryUsage;

        Assert.Throws<InvalidOperationException>(() => table.Add(5, EntryType.Put, "key"u8.ToArray(), "v2"u8.ToArray()));
        Assert.Throws<InvalidOperationException>(() => table.Add(5, EntryType.Delete, "key"u8.ToArray(), []));

        Assert.Equal(3, table.EntryCount);
        Assert.Equal(memory, table.ApproximateMemoryUsage);
        Assert.Equal(MemTableLookupResult.Found, table.Get("key"u8, 5, out ReadOnlySpan<byte> value));
        Assert.Equal("v1"u8, value);
        MemTableIterator cursor = table.CreateIterator();
        cursor.SeekToFirst();
        Assert.Equal((5UL << 8) | 1, cursor.Trailer);
        cursor.Next();
        Assert.Equal(5UL << 8, cursor.Trailer);
        cursor.Next();
        Assert.Equal(4UL << 8 | 1, cursor.Trailer);
        Assert.Equal("old"u8, cursor.Value);
        cursor.Next();
        Assert.False(cursor.IsValid);
    }

    [Fact]
    public void Add_rejects_invalid_arguments_without_changing_the_table()
    {
        var table = new SkipListMemTable(InternalKeyComparer.Bytewise, 9);
        table.Add(1, EntryType.Put, "a"u8, "x"u8);
        long memory = table.ApproximateMemoryUsage;

        Assert.Throws<ArgumentOutOfRangeException>("sequence", () => table.Add(0, EntryType.Put, [1], []));
        Assert.Throws<ArgumentOutOfRangeException>(
            "sequence",
            () => table.Add(InternalKey.MaxSequence + 1, EntryType.Put, [1], []));
        Assert.Throws<ArgumentOutOfRangeException>("type", () => table.Add(2, (EntryType)2, [1], []));
        Assert.Throws<ArgumentOutOfRangeException>("userKey", () => table.Add(2, EntryType.Put, [], []));
        Assert.Throws<ArgumentOutOfRangeException>(
            "userKey",
            () => table.Add(2, EntryType.Put, new byte[InternalKey.MaxUserKeyLength + 1], []));
        Assert.Throws<ArgumentOutOfRangeException>(
            "value",
            () => table.Add(2, EntryType.Put, [1], new byte[(4 * 1024 * 1024) + 1]));
        Assert.Throws<ArgumentException>("value", () => table.Add(2, EntryType.Delete, [1], [1]));

        Assert.Equal(1, table.EntryCount);
        Assert.Equal(memory, table.ApproximateMemoryUsage);

        table.Add(InternalKey.MaxSequence, EntryType.Delete, new byte[InternalKey.MaxUserKeyLength], []);
        Assert.Equal(2, table.EntryCount);
        Assert.Equal(
            MemTableLookupResult.Deleted,
            table.Get(new byte[InternalKey.MaxUserKeyLength], ulong.MaxValue, out _));
    }

    [Theory]
    [InlineData(2301)]
    [InlineData(2302)]
    [InlineData(2303)]
    public void Get_matches_the_model_at_many_sequence_ceilings(int seed)
    {
        var random = new Random(seed);
        (SkipListMemTable table, MemTableModel model) = MemTableData.Build(random, 600);
        var keys = new List<byte[]>();
        foreach (ModelEntry entry in model.Entries)
        {
            keys.Add(entry.Key);
        }

        keys.Add("zz"u8.ToArray());
        keys.Add("aaaa"u8.ToArray());

        ulong[] ceilings = [0, 1, 2, 50, 299, 300, 301, 599, 600, 601, InternalKey.MaxSequence, ulong.MaxValue];
        foreach (ulong ceiling in ceilings)
        {
            foreach (byte[] key in keys)
            {
                ModelEntry? expected = model.Newest(key, ceiling);
                MemTableLookupResult result = table.Get(key, ceiling, out ReadOnlySpan<byte> value);
                string context = $"seed {seed}, key {MemTableData.Text(key)}, ceiling {ceiling}";
                if (expected is null)
                {
                    Assert.True(result == MemTableLookupResult.NotFound, context);
                }
                else if (expected.Type == EntryType.Delete)
                {
                    Assert.True(result == MemTableLookupResult.Deleted, context);
                    Assert.True(value.IsEmpty, context);
                }
                else
                {
                    Assert.True(result == MemTableLookupResult.Found, context);
                    Assert.True(value.SequenceEqual(expected.Value), context);
                }
            }
        }
    }

    [Fact]
    public void Get_distinguishes_an_empty_value_from_a_deletion()
    {
        var table = new SkipListMemTable(InternalKeyComparer.Bytewise, 3);
        table.Add(1, EntryType.Put, "k"u8, "first"u8);
        table.Add(2, EntryType.Put, "k"u8, default);
        table.Add(3, EntryType.Delete, "k"u8, default);
        table.Add(4, EntryType.Put, "k"u8, "again"u8);

        Assert.Equal(MemTableLookupResult.NotFound, table.Get("k"u8, 0, out _));
        Assert.Equal(MemTableLookupResult.Found, table.Get("k"u8, 1, out ReadOnlySpan<byte> value));
        Assert.Equal("first"u8, value);
        Assert.Equal(MemTableLookupResult.Found, table.Get("k"u8, 2, out value));
        Assert.True(value.IsEmpty);
        Assert.Equal(MemTableLookupResult.Deleted, table.Get("k"u8, 3, out _));
        Assert.Equal(MemTableLookupResult.Found, table.Get("k"u8, 4, out value));
        Assert.Equal("again"u8, value);
        Assert.Equal(MemTableLookupResult.NotFound, table.Get("j"u8, 4, out _));
        Assert.Equal(MemTableLookupResult.NotFound, table.Get("kk"u8, 4, out _));
    }

    [Fact]
    public void Get_allocates_nothing()
    {
        var random = new Random(Seed + 2);
        (SkipListMemTable table, MemTableModel model) = MemTableData.Build(random, 2000);
        byte[][] keys = new byte[64][];
        for (int i = 0; i < keys.Length; i++)
        {
            keys[i] = model.Entries[random.Next(model.Entries.Count)].Key;
        }

        byte[] missing = "absent-key"u8.ToArray();
        long found = 0;
        long allocated = AllocationMeter.MeasureSteadyState(i =>
        {
            found += (int)table.Get(keys[i % keys.Length], (ulong)(i % 2100), out ReadOnlySpan<byte> value);
            found += value.Length;
            found += (int)table.Get(missing, (ulong)(i % 2100), out _);
        }, 10_000);

        Assert.Equal(0, allocated);
        Assert.True(found > 0);
    }

    [Fact]
    public void Reserve_then_Add_grows_nothing_and_allocates_nothing()
    {
        const int Count = 6000;
        byte[][] keys = new byte[Count][];
        byte[] value = new byte[24];
        long payload = 0;
        for (int i = 0; i < Count; i++)
        {
            keys[i] = Encoding.ASCII.GetBytes($"key{i:D6}");
            payload += keys[i].Length + value.Length;
        }

        // Every pass fills a fresh table through the same loop; only the last pass is measured.
        SkipListMemTable table = null!;
        long memory = 0;
        long allocated = AllocationMeter.MeasureSteadyState(_ =>
        {
            var current = new SkipListMemTable(InternalKeyComparer.Bytewise, 11);
            current.Add(1, EntryType.Put, "warm"u8, "up"u8);
            current.Reserve(Count, payload);
            memory = current.ReservedMemory;
            table = current;
            return i => current.Add((ulong)i + 2, EntryType.Put, keys[i], value);
        }, Count);

        Assert.Equal(0, allocated);
        Assert.Equal(memory, table.ReservedMemory);
        Assert.Equal(Count + 1, table.EntryCount);
        Assert.Equal(MemTableLookupResult.Found, table.Get(keys[4321], ulong.MaxValue, out ReadOnlySpan<byte> found));
        Assert.Equal(value, found.ToArray());
    }

    [Fact]
    public void Reserve_covers_large_values_and_maximum_keys()
    {
        byte[] bigKey = new byte[InternalKey.MaxUserKeyLength];
        bigKey.AsSpan().Fill(0x42);
        byte[] mediumValue = new byte[(1 << 20) + 512];
        byte[] maximumValue = new byte[4 * 1024 * 1024];
        new Random(Seed + 3).NextBytes(mediumValue);
        new Random(Seed + 4).NextBytes(maximumValue);

        long payload = bigKey.Length + mediumValue.Length + 1 + maximumValue.Length + bigKey.Length;
        SkipListMemTable table = null!;
        long memory = 0;
        long allocated = AllocationMeter.MeasureSteadyState(_ =>
        {
            var current = new SkipListMemTable(InternalKeyComparer.Bytewise, 12);
            current.Add(1, EntryType.Put, "warm"u8, "up"u8);
            current.Reserve(3, payload + 64);
            memory = current.ReservedMemory;
            table = current;
            return step =>
            {
                switch (step)
                {
                    case 0:
                        current.Add(2, EntryType.Put, bigKey, mediumValue);
                        break;
                    case 1:
                        current.Add(3, EntryType.Put, "m"u8, maximumValue);
                        break;
                    default:
                        current.Add(4, EntryType.Delete, bigKey, default);
                        break;
                }
            };
        }, 3);

        Assert.Equal(0, allocated);
        Assert.Equal(memory, table.ReservedMemory);
        Assert.True(memory > maximumValue.Length + mediumValue.Length);
        Assert.Equal(MemTableLookupResult.Found, table.Get(bigKey, 3, out ReadOnlySpan<byte> value));
        Assert.True(value.SequenceEqual(mediumValue));
        Assert.Equal(MemTableLookupResult.Deleted, table.Get(bigKey, 4, out _));
        Assert.Equal(MemTableLookupResult.Found, table.Get("m"u8, 4, out value));
        Assert.True(value.SequenceEqual(maximumValue));

        // The rest of the region serves later entries without growth.
        table.Add(5, EntryType.Put, "n"u8, "rest"u8);
        Assert.Equal(memory, table.ReservedMemory);
    }

    [Fact]
    public void Large_values_without_reserve_receive_dedicated_storage()
    {
        var table = new SkipListMemTable(InternalKeyComparer.Bytewise, 13);
        long empty = table.ApproximateMemoryUsage;
        byte[] value = new byte[(3 * 1024 * 1024) + 7];
        value[^1] = 9;

        table.Add(1, EntryType.Put, "large"u8, value);

        Assert.True(table.ApproximateMemoryUsage - empty >= value.Length + 5);
        Assert.Equal(MemTableLookupResult.Found, table.Get("large"u8, 1, out ReadOnlySpan<byte> found));
        Assert.Equal(value.Length, found.Length);
        Assert.Equal(9, found[^1]);
    }

    [Fact]
    public void Reserve_validates_arguments_and_capacity()
    {
        var table = new SkipListMemTable(InternalKeyComparer.Bytewise, 14);
        long memory = table.ApproximateMemoryUsage;

        Assert.Throws<ArgumentOutOfRangeException>("entryCount", () => table.Reserve(-1, 0));
        Assert.Throws<ArgumentOutOfRangeException>("payloadBytes", () => table.Reserve(0, -1));
        Assert.Throws<ArgumentOutOfRangeException>("payloadBytes", () => table.Reserve(0, (long)Array.MaxLength + 1));
        Assert.Throws<InvalidOperationException>(() => table.Reserve(int.MaxValue, 0));
        table.Reserve(0, 0);

        Assert.Equal(memory, table.ApproximateMemoryUsage);
        Assert.Equal(0, table.EntryCount);
    }

    [Fact]
    public void Memory_usage_is_monotonic_and_covers_payload_and_nodes()
    {
        var random = new Random(Seed + 5);
        var table = new SkipListMemTable(InternalKeyComparer.Bytewise, 15);
        long previous = table.ApproximateMemoryUsage;
        long payload = 0;

        // Enough entries to fill several node slabs and grow the slab directory.
        for (int i = 1; i <= 40_000; i++)
        {
            byte[] key = Encoding.ASCII.GetBytes($"m{random.Next(1_000_000):D7}.{i}");
            byte[] value = new byte[random.Next(0, 64)];
            table.Add((ulong)i, EntryType.Put, key, value);
            payload += key.Length + value.Length;

            long current = table.ApproximateMemoryUsage;
            Assert.True(current >= previous, $"seed {Seed + 5}: usage decreased at entry {i}");
            previous = current;
        }

        long nodes = 40_000L * 8 * sizeof(int);
        Assert.True(previous >= payload + nodes, $"usage {previous} below payload {payload} plus nodes {nodes}");
        Assert.True(previous < (payload + nodes) * 3, $"usage {previous} is not an estimate of {payload + nodes}");
        Assert.True(table.ReservedMemory > SkipListMemTable.SlabInts * sizeof(int) * 4L);

        // Reserved capacity grows, but only used bytes count as usage.
        long reserved = table.ReservedMemory;
        table.Reserve(100_000, 1 << 22);
        Assert.True(table.ReservedMemory > reserved);
        Assert.Equal(previous, table.ApproximateMemoryUsage);
    }

    [Fact]
    public void Memory_usage_counts_used_bytes_not_reserved_capacity()
    {
        const long Budget = 8 * 1024;
        var table = new SkipListMemTable(InternalKeyComparer.Bytewise, 17);
        long empty = table.ApproximateMemoryUsage;
        Assert.True(empty < 256, $"empty usage {empty}");

        table.Add(1, EntryType.Put, "k"u8, "v"u8);
        long one = table.ApproximateMemoryUsage - empty;
        Assert.InRange(one, 2 + (8 * sizeof(int)), 2 + (19 * sizeof(int)));
        Assert.True(table.ReservedMemory >= 1 << 20);

        // An 8 KiB write buffer holds many 16-byte entries although a whole arena chunk is reserved.
        int count = 1;
        while (table.ApproximateMemoryUsage < Budget)
        {
            count++;
            table.Add((ulong)count, EntryType.Put, Encoding.ASCII.GetBytes($"key{count:D5}"), new byte[8]);
        }

        Assert.True(count >= 80, $"only {count} entries fit in {Budget} bytes");
        Assert.True(table.ApproximateMemoryUsage < Budget + 128);

        // A large reservation is not usage; consuming it is.
        long before = table.ApproximateMemoryUsage;
        table.Reserve(2, 1 << 21);
        Assert.Equal(before, table.ApproximateMemoryUsage);
        table.Add((ulong)count + 1, EntryType.Delete, "gone"u8, default);
        Assert.InRange(table.ApproximateMemoryUsage - before, 4 + (8 * sizeof(int)), 4 + (19 * sizeof(int)));
    }

    [Fact]
    public void Zero_seed_is_replaced_by_a_nonzero_state()
    {
        var table = new SkipListMemTable(InternalKeyComparer.Bytewise, 0);
        for (int i = 1; i <= 2000; i++)
        {
            table.Add((ulong)i, EntryType.Put, BitConverter.GetBytes(i), default);
        }

        MemTableIterator cursor = table.CreateIterator();
        cursor.SeekToLast();
        int count = 0;
        while (cursor.IsValid)
        {
            count++;
            cursor.Prev();
        }

        Assert.Equal(2000, count);
    }

    [Fact]
    public void Custom_comparer_orders_the_table()
    {
        var table = new SkipListMemTable(new InternalKeyComparer(ReverseComparer.Instance), 16);
        table.Add(1, EntryType.Put, "a"u8, "1"u8);
        table.Add(2, EntryType.Put, "c"u8, "3"u8);
        table.Add(3, EntryType.Put, "b"u8, "2"u8);

        MemTableIterator cursor = table.CreateIterator();
        cursor.SeekToFirst();
        Assert.Equal("c"u8, cursor.UserKey);
        cursor.Next();
        Assert.Equal("b"u8, cursor.UserKey);
        cursor.Next();
        Assert.Equal("a"u8, cursor.UserKey);
        Assert.Equal(MemTableLookupResult.Found, table.Get("b"u8, 3, out ReadOnlySpan<byte> value));
        Assert.Equal("2"u8, value);
    }

    private static (SkipListMemTable Table, MemTableModel Model) BuildShuffled(Random random, int count)
    {
        // Distinct sequences in random order, so that inserts arrive out of internal key order.
        ulong[] sequences = new ulong[count];
        for (int i = 0; i < count; i++)
        {
            sequences[i] = (ulong)i + 1;
        }

        random.Shuffle(sequences);
        var table = new SkipListMemTable(InternalKeyComparer.Bytewise, (uint)random.Next());
        var model = new MemTableModel();
        foreach (ulong sequence in sequences)
        {
            EntryType type = random.Next(4) == 0 ? EntryType.Delete : EntryType.Put;
            byte[] value = type == EntryType.Delete ? [] : MemTableData.SmallValue(random);
            model.Apply(table, new ModelEntry(sequence, type, MemTableData.SmallKey(random), value));
        }

        return (table, model);
    }

    private static void AssertAt(MemTableIterator cursor, ModelEntry expected, string context)
    {
        Assert.True(cursor.IsValid, context);
        Assert.True(cursor.UserKey.SequenceEqual(expected.Key), context);
        Assert.True(cursor.Trailer == expected.Trailer, context);
        Assert.True(cursor.Value.SequenceEqual(expected.Value), context);
    }

    private sealed class ReverseComparer : IKeyComparer
    {
        public static ReverseComparer Instance { get; } = new();

        public string Name => "test.reverse";

        public int Compare(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right) => right.SequenceCompareTo(left);

        public void FindShortestSeparator(
            ReadOnlySpan<byte> start,
            ReadOnlySpan<byte> limit,
            IBufferWriter<byte> destination) => destination.Write(start);

        public void FindShortSuccessor(ReadOnlySpan<byte> key, IBufferWriter<byte> destination) =>
            destination.Write(key);
    }
}
