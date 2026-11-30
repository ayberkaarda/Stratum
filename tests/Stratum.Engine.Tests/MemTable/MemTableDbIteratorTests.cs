using Stratum.Engine.MemTable;
using Stratum.Engine.Primitives;
using Stratum.Engine.Primitives.Comparers;

namespace Stratum.Engine.Tests.MemTable;

public sealed class MemTableDbIteratorTests
{
    private enum Bounds
    {
        None,
        Lower,
        Upper,
        Both,
        Empty,
        Equal,
    }

    public static TheoryData<int> Seeds => [3101, 3102, 3103, 3104];

    [Theory]
    [MemberData(nameof(Seeds))]
    public void Random_movements_match_the_model(int seed)
    {
        var random = new Random(seed);
        (SkipListMemTable table, MemTableModel model) = MemTableData.Build(random, 400);
        ulong[] snapshots = [0, 1, 133, 200, 399, 400, InternalKey.MaxSequence, ulong.MaxValue];

        foreach (ulong snapshot in snapshots)
        {
            foreach (Bounds bounds in Enum.GetValues<Bounds>())
            {
                foreach (bool prefixMode in (bool[])[false, true])
                {
                    (byte[]? lower, byte[]? upper) = MakeBounds(bounds, random);
                    byte[]? prefix = prefixMode ? [(byte)('a' + random.Next(5))] : null;
                    IPrefixExtractor? extractor = prefixMode ? FirstBytePrefixExtractor.Instance : null;
                    List<VisibleEntry> expected = model.Visible(snapshot, lower, upper, extractor, prefix);
                    string context =
                        $"seed {seed}, snapshot {snapshot}, bounds {bounds}, prefix {(prefix is null ? "-" : MemTableData.Text(prefix))}";

                    using var iterator = new MemTableDbIterator(table, snapshot, lower, upper, extractor, prefix, null);
                    Assert.Equal(snapshot, iterator.SnapshotSequence);
                    Walk(iterator, expected, random, 250, context);
                    ChangeDirectionAtEveryPosition(iterator, expected, context);
                }
            }
        }
    }

    [Fact]
    public void Prefix_mode_with_intersected_bounds_matches_the_model()
    {
        const int Seed = 3110;
        var random = new Random(Seed);
        (SkipListMemTable table, MemTableModel model) = MemTableData.Build(random, 500);

        for (byte letter = (byte)'a'; letter <= 'e'; letter++)
        {
            byte[] prefix = [letter];
            PrefixBounds prefixBounds = FirstBytePrefixExtractor.Instance.GetBounds(prefix);
            byte[] lower = prefixBounds.LowerInclusive.ToArray();
            byte[] upper = prefixBounds.UpperExclusive!.Value.ToArray();
            List<VisibleEntry> expected = model.Visible(500, lower, upper, FirstBytePrefixExtractor.Instance, prefix);
            Assert.NotEmpty(expected);

            using var iterator = new MemTableDbIterator(
                table,
                500,
                lower,
                upper,
                FirstBytePrefixExtractor.Instance,
                prefix,
                null);
            Walk(iterator, expected, random, 300, $"seed {Seed}, prefix {(char)letter}");
            ChangeDirectionAtEveryPosition(iterator, expected, $"seed {Seed}, prefix {(char)letter}");

            // Keys outside the extractor domain (one byte) are never returned even inside the bounds.
            iterator.Seek(prefix);
            Assert.True(iterator.Key.Length >= 2);
        }
    }

    [Fact]
    public void Deleted_keys_and_versions_above_the_snapshot_are_hidden()
    {
        var table = new SkipListMemTable(InternalKeyComparer.Bytewise, 1);
        table.Add(1, EntryType.Put, "a"u8, "a1"u8);
        table.Add(2, EntryType.Put, "b"u8, "b2"u8);
        table.Add(3, EntryType.Delete, "a"u8, default);
        table.Add(4, EntryType.Put, "c"u8, default);
        table.Add(5, EntryType.Put, "b"u8, "b5"u8);
        table.Add(6, EntryType.Put, "d"u8, "d6"u8);

        using var iterator = new MemTableDbIterator(table, 4, null, null, null, null, null);
        iterator.SeekToFirst();
        Assert.Equal("b"u8, iterator.Key);
        Assert.Equal("b2"u8, iterator.Value);
        Assert.Equal(2UL, iterator.Sequence);
        iterator.Next();
        Assert.Equal("c"u8, iterator.Key);
        Assert.True(iterator.Value.IsEmpty);
        Assert.Equal(4UL, iterator.Sequence);
        iterator.Next();
        Assert.False(iterator.IsValid);

        iterator.SeekToLast();
        Assert.Equal("c"u8, iterator.Key);
        iterator.Prev();
        Assert.Equal("b"u8, iterator.Key);
        Assert.Equal("b2"u8, iterator.Value);
        iterator.Prev();
        Assert.False(iterator.IsValid);

        // Entries linked after creation carry larger sequences and stay invisible.
        table.Add(7, EntryType.Put, "bb"u8, "new"u8);
        table.Add(8, EntryType.Delete, "c"u8, default);
        iterator.Seek("b"u8);
        iterator.Next();
        Assert.Equal("c"u8, iterator.Key);
        iterator.Prev();
        Assert.Equal("b"u8, iterator.Key);
    }

    [Fact]
    public void Seeks_clamp_to_the_bounds()
    {
        var table = new SkipListMemTable(InternalKeyComparer.Bytewise, 2);
        ulong sequence = 1;
        foreach (string key in (string[])["a", "b", "c", "d", "e"])
        {
            table.Add(sequence++, EntryType.Put, System.Text.Encoding.ASCII.GetBytes(key), [1]);
        }

        using var iterator = new MemTableDbIterator(table, 10, "b"u8.ToArray(), "d"u8.ToArray(), null, null, null);
        iterator.Seek("a"u8);
        Assert.Equal("b"u8, iterator.Key);
        iterator.Seek("d"u8);
        Assert.False(iterator.IsValid);
        iterator.SeekForPrev("z"u8);
        Assert.Equal("c"u8, iterator.Key);
        iterator.SeekForPrev("d"u8);
        Assert.Equal("c"u8, iterator.Key);
        iterator.SeekForPrev("a"u8);
        Assert.False(iterator.IsValid);
        iterator.SeekToLast();
        Assert.Equal("c"u8, iterator.Key);
        iterator.Next();
        Assert.False(iterator.IsValid);
        iterator.SeekToFirst();
        Assert.Equal("b"u8, iterator.Key);
        iterator.Prev();
        Assert.False(iterator.IsValid);
    }

    [Fact]
    public void Accessors_throw_when_invalid()
    {
        var table = new SkipListMemTable(InternalKeyComparer.Bytewise, 3);
        table.Add(1, EntryType.Put, "a"u8, "1"u8);
        using var iterator = new MemTableDbIterator(table, 1, null, null, null, null, null);

        Assert.False(iterator.IsValid);
        Assert.Throws<InvalidOperationException>(() => iterator.Key.Length);
        Assert.Throws<InvalidOperationException>(() => iterator.Value.Length);
        Assert.Throws<InvalidOperationException>(() => iterator.Sequence);
        iterator.Next();
        Assert.False(iterator.IsValid);
        iterator.Prev();
        Assert.False(iterator.IsValid);
    }

    [Fact]
    public void Dispose_releases_once_and_disables_every_member()
    {
        var table = new SkipListMemTable(InternalKeyComparer.Bytewise, 4);
        table.Add(1, EntryType.Put, "a"u8, "1"u8);
        int releases = 0;
        MemTableDbIterator? releasedIterator = null;
        var iterator = new MemTableDbIterator(
            table,
            7,
            null,
            null,
            null,
            null,
            released =>
            {
                releases++;
                releasedIterator = released;
            });
        iterator.SeekToFirst();
        Assert.True(iterator.IsValid);

        iterator.Dispose();
        iterator.Dispose();

        Assert.Equal(1, releases);
        Assert.Same(iterator, releasedIterator);
        Assert.False(iterator.IsValid);
        Assert.Equal(7UL, iterator.SnapshotSequence);
        AssertUnusable(iterator);
    }

    [Fact]
    public void Invalidate_disables_every_member_and_dispose_still_releases()
    {
        var table = new SkipListMemTable(InternalKeyComparer.Bytewise, 5);
        table.Add(1, EntryType.Put, "a"u8, "1"u8);
        int releases = 0;
        var iterator = new MemTableDbIterator(table, 1, null, null, null, null, _ => releases++);
        iterator.SeekToFirst();

        Thread invalidator = new(iterator.Invalidate);
        invalidator.Start();
        invalidator.Join();

        Assert.False(iterator.IsValid);
        Assert.Equal(1UL, iterator.SnapshotSequence);
        AssertUnusable(iterator);
        Assert.Equal(0, releases);
        iterator.Dispose();
        iterator.Dispose();
        Assert.Equal(1, releases);
    }

    [Fact]
    public void Constructor_validates_arguments()
    {
        var table = new SkipListMemTable(InternalKeyComparer.Bytewise, 6);

        Assert.Throws<ArgumentNullException>("table", () => new MemTableDbIterator(null!, 1, null, null, null, null, null));
        Assert.Throws<ArgumentException>(
            "prefix",
            () => new MemTableDbIterator(table, 1, null, null, FirstBytePrefixExtractor.Instance, null, null));
        Assert.Throws<ArgumentException>("prefix", () => new MemTableDbIterator(table, 1, null, null, null, [1], null));
    }

    private static (byte[]? Lower, byte[]? Upper) MakeBounds(Bounds bounds, Random random)
    {
        byte[] first = MemTableData.SmallKey(random);
        byte[] second = MemTableData.SmallKey(random);
        if (ByteArrayComparer.Instance.Compare(first, second) > 0)
        {
            (first, second) = (second, first);
        }

        return bounds switch
        {
            Bounds.None => (null, null),
            Bounds.Lower => (first, null),
            Bounds.Upper => (null, second),
            Bounds.Both => (first, second),
            Bounds.Empty => ("c"u8.ToArray(), "b"u8.ToArray()),
            _ => (first, first.ToArray()),
        };
    }

    private static void Walk(
        MemTableDbIterator iterator,
        List<VisibleEntry> expected,
        Random random,
        int steps,
        string context)
    {
        int index = -1;
        for (int step = 0; step < steps; step++)
        {
            int operation = random.Next(8);
            string label;
            switch (operation)
            {
                case 0:
                    iterator.SeekToFirst();
                    index = expected.Count > 0 ? 0 : -1;
                    label = "SeekToFirst";
                    break;
                case 1:
                    iterator.SeekToLast();
                    index = expected.Count - 1;
                    label = "SeekToLast";
                    break;
                case 2:
                    {
                        byte[] target = MemTableData.SmallKey(random);
                        iterator.Seek(target);
                        index = expected.FindIndex(e => ByteArrayComparer.Instance.Compare(e.Key, target) >= 0);
                        label = "Seek " + MemTableData.Text(target);
                        break;
                    }

                case 3:
                    {
                        byte[] target = MemTableData.SmallKey(random);
                        iterator.SeekForPrev(target);
                        index = expected.FindLastIndex(e => ByteArrayComparer.Instance.Compare(e.Key, target) <= 0);
                        label = "SeekForPrev " + MemTableData.Text(target);
                        break;
                    }

                case 4:
                case 5:
                    iterator.Next();
                    index = index < 0 || index + 1 >= expected.Count ? -1 : index + 1;
                    label = "Next";
                    break;
                default:
                    iterator.Prev();
                    index = index < 0 ? -1 : index - 1;
                    label = "Prev";
                    break;
            }

            AssertAt(iterator, expected, index, $"{context}, step {step} {label}");
        }
    }

    private static void ChangeDirectionAtEveryPosition(
        MemTableDbIterator iterator,
        List<VisibleEntry> expected,
        string context)
    {
        for (int i = 0; i < expected.Count; i++)
        {
            string at = $"{context}, position {i}";
            iterator.Seek(expected[i].Key);
            AssertAt(iterator, expected, i, at + " Seek");
            iterator.Prev();
            AssertAt(iterator, expected, i - 1, at + " Seek+Prev");
            if (i > 0)
            {
                iterator.Next();
                AssertAt(iterator, expected, i, at + " Seek+Prev+Next");
            }

            iterator.SeekForPrev(expected[i].Key);
            AssertAt(iterator, expected, i, at + " SeekForPrev");
            iterator.Next();
            int next = i + 1 < expected.Count ? i + 1 : -1;
            AssertAt(iterator, expected, next, at + " SeekForPrev+Next");
            if (next >= 0)
            {
                iterator.Prev();
                AssertAt(iterator, expected, i, at + " SeekForPrev+Next+Prev");
                iterator.Prev();
                AssertAt(iterator, expected, i - 1, at + " SeekForPrev+Next+Prev+Prev");
            }
        }
    }

    private static void AssertAt(MemTableDbIterator iterator, List<VisibleEntry> expected, int index, string context)
    {
        if (index < 0)
        {
            Assert.False(iterator.IsValid, context);
            return;
        }

        Assert.True(iterator.IsValid, context);
        VisibleEntry entry = expected[index];
        Assert.True(
            iterator.Key.SequenceEqual(entry.Key),
            $"{context}: key {MemTableData.Text(iterator.Key)} instead of {MemTableData.Text(entry.Key)}");
        Assert.True(iterator.Value.SequenceEqual(entry.Value), context);
        Assert.True(iterator.Sequence == entry.Sequence, context);
    }

    private static void AssertUnusable(MemTableDbIterator iterator)
    {
        Assert.Throws<ObjectDisposedException>(() => iterator.Key.Length);
        Assert.Throws<ObjectDisposedException>(() => iterator.Value.Length);
        Assert.Throws<ObjectDisposedException>(() => iterator.Sequence);
        Assert.Throws<ObjectDisposedException>(iterator.SeekToFirst);
        Assert.Throws<ObjectDisposedException>(iterator.SeekToLast);
        Assert.Throws<ObjectDisposedException>(() => iterator.Seek("a"u8));
        Assert.Throws<ObjectDisposedException>(() => iterator.SeekForPrev("a"u8));
        Assert.Throws<ObjectDisposedException>(iterator.Next);
        Assert.Throws<ObjectDisposedException>(iterator.Prev);
    }
}
