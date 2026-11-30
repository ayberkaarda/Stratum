using System.Text;
using Stratum.Engine.Cache;
using Stratum.Engine.IO;
using Stratum.Engine.MemTable;
using Stratum.Engine.Primitives;
using Stratum.Engine.Primitives.Comparers;
using Stratum.Engine.Read;
using Stratum.Engine.SSTable;

namespace Stratum.Engine.Tests.Read;

public sealed class MergingIteratorTests
{
    private const string Directory = "merge-tests";
    private static readonly InternalKeyComparer Comparer = InternalKeyComparer.Bytewise;

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(20261130)]
    public void MatchesASortedModelUnderRandomMovements(int seed)
    {
        using var fixture = new Fixture(seed, memTables: 4, entries: 600);
        using var iterator = new MergingIterator(Comparer, fixture.CreateChildren());
        Assert.Equal(5, iterator.ChildCount);
        List<Entry> model = fixture.Model;

        iterator.SeekToFirst();
        foreach (Entry entry in model)
        {
            AssertAt(iterator, entry, seed);
            iterator.Next();
        }

        Assert.False(iterator.IsValid);
        iterator.Next();
        Assert.False(iterator.IsValid);

        iterator.SeekToLast();
        for (int index = model.Count - 1; index >= 0; index--)
        {
            AssertAt(iterator, model[index], seed);
            iterator.Prev();
        }

        Assert.False(iterator.IsValid);
        iterator.Prev();
        Assert.False(iterator.IsValid);

        var random = new Random(seed);
        int position = -1;
        for (int step = 0; step < 4000; step++)
        {
            int operation = random.Next(10);
            byte[] userKey = Encoding.ASCII.GetBytes($"k{random.Next(60):D3}");
            ulong trailer = InternalKey.PackTrailer((ulong)random.Next(0, 700), (EntryType)random.Next(2));
            switch (operation)
            {
                case 0:
                    iterator.SeekToFirst();
                    position = model.Count > 0 ? 0 : -1;
                    break;
                case 1:
                    iterator.SeekToLast();
                    position = model.Count - 1;
                    break;
                case 2:
                    iterator.Seek(userKey, trailer);
                    position = model.FindIndex(entry => Comparer.Compare(entry.UserKey, entry.Trailer, userKey, trailer) >= 0);
                    break;
                case 3:
                    iterator.SeekForPrev(userKey, trailer);
                    position = model.FindLastIndex(entry => Comparer.Compare(entry.UserKey, entry.Trailer, userKey, trailer) <= 0);
                    break;
                case < 7:
                    iterator.Next();
                    position = position < 0 || position + 1 >= model.Count ? -1 : position + 1;
                    break;
                default:
                    iterator.Prev();
                    position = position <= 0 ? -1 : position - 1;
                    break;
            }

            if (position < 0)
            {
                Assert.False(iterator.IsValid, $"seed {seed}, step {step}");
            }
            else
            {
                AssertAt(iterator, model[position], seed);
            }
        }
    }

    [Fact]
    public void EqualInternalKeysInTwoChildrenAreOrderedByChildIndex()
    {
        SkipListMemTable first = new(Comparer, 1);
        SkipListMemTable second = new(Comparer, 2);
        first.Add(5, EntryType.Put, "a"u8, "first"u8);
        second.Add(5, EntryType.Put, "a"u8, "second"u8);
        second.Add(6, EntryType.Put, "b"u8, "b"u8);
        using var iterator = new MergingIterator(Comparer, [new MemTableInternalIterator(first), new MemTableInternalIterator(second)]);

        iterator.SeekToFirst();
        Assert.Equal("first"u8.ToArray(), iterator.Value.ToArray());
        Assert.Equal(0, iterator.CurrentChild);
        iterator.Next();
        Assert.Equal("second"u8.ToArray(), iterator.Value.ToArray());
        Assert.Equal(1, iterator.CurrentChild);
        iterator.Next();
        Assert.Equal("b"u8.ToArray(), iterator.UserKey.ToArray());
        iterator.Prev();
        Assert.Equal("a"u8.ToArray(), iterator.UserKey.ToArray());
        iterator.SeekToLast();
        iterator.Prev();
        Assert.Equal("first"u8.ToArray(), iterator.Value.ToArray());
    }

    [Fact]
    public void ReverseOrderHoldsForComparersReturningExtremeValues()
    {
        var comparer = new InternalKeyComparer(new ExtremeComparer());
        SkipListMemTable first = new(comparer, 1);
        SkipListMemTable second = new(comparer, 2);
        SkipListMemTable third = new(comparer, 3);
        first.Add(1, EntryType.Put, "b"u8, "b"u8);
        second.Add(2, EntryType.Put, "a"u8, "a"u8);
        third.Add(3, EntryType.Put, "c"u8, "c"u8);
        using var iterator = new MergingIterator(comparer,
            [new MemTableInternalIterator(first), new MemTableInternalIterator(second), new MemTableInternalIterator(third)]);

        var reverse = new List<string>();
        for (iterator.SeekToLast(); iterator.IsValid; iterator.Prev())
        {
            reverse.Add(Encoding.ASCII.GetString(iterator.UserKey));
        }

        var forward = new List<string>();
        for (iterator.SeekToFirst(); iterator.IsValid; iterator.Next())
        {
            forward.Add(Encoding.ASCII.GetString(iterator.UserKey));
        }

        Assert.Equal(["c", "b", "a"], reverse);
        Assert.Equal(["a", "b", "c"], forward);
    }

    [Fact]
    public void EmptyMergeIsNeverValid()
    {
        using var iterator = new MergingIterator(Comparer, []);

        iterator.SeekToFirst();
        Assert.False(iterator.IsValid);
        iterator.SeekToLast();
        iterator.Seek("a"u8, 0);
        iterator.SeekForPrev("a"u8, 0);
        iterator.Next();
        iterator.Prev();
        Assert.False(iterator.IsValid);
        Assert.Throws<InvalidOperationException>(() => iterator.UserKey.Length);
        Assert.Throws<InvalidOperationException>(() => iterator.Trailer);
        Assert.Throws<InvalidOperationException>(() => iterator.Value.Length);
        Assert.Throws<InvalidOperationException>(() => iterator.CurrentChild);
    }

    [Fact]
    public void DisposalDisposesChildrenAndReleasesTableLeases()
    {
        using var fixture = new Fixture(3, memTables: 1, entries: 50);
        IInternalIterator[] children = fixture.CreateChildren();
        var iterator = new MergingIterator(Comparer, children);
        iterator.SeekToFirst();

        iterator.Dispose();
        iterator.Dispose();

        Assert.Throws<ObjectDisposedException>(() => iterator.IsValid);
        Assert.Throws<ObjectDisposedException>(iterator.SeekToFirst);
        Assert.Throws<ObjectDisposedException>(iterator.SeekToLast);
        Assert.Throws<ObjectDisposedException>(() => iterator.Seek("a"u8, 0));
        Assert.Throws<ObjectDisposedException>(() => iterator.SeekForPrev("a"u8, 0));
        Assert.Throws<ObjectDisposedException>(iterator.Next);
        Assert.Throws<ObjectDisposedException>(iterator.Prev);
        Assert.Throws<ObjectDisposedException>(() => iterator.UserKey.Length);
        Assert.Throws<ObjectDisposedException>(() => iterator.CurrentChild);
        foreach (IInternalIterator child in children)
        {
            Assert.Throws<ObjectDisposedException>(() => child.IsValid);
        }

        fixture.Cache.Evict(Fixture.TableNumber);
        Assert.Equal(0, fixture.Cache.EntryCount);
    }

    [Fact]
    public void ChildDisposalFailuresAreAggregatedAfterDisposingEveryChild()
    {
        var failing = new ThrowingChild();
        var second = new ThrowingChild();
        var iterator = new MergingIterator(Comparer, [failing, second]);

        AggregateException error = Assert.Throws<AggregateException>(iterator.Dispose);

        Assert.Equal(2, error.InnerExceptions.Count);
        Assert.True(failing.Disposed);
        Assert.True(second.Disposed);
    }

    [Fact]
    public void AdaptersRejectUseAfterDisposal()
    {
        using var fixture = new Fixture(5, memTables: 1, entries: 20);
        IInternalIterator[] children = fixture.CreateChildren();
        var table = (TableInternalIterator)children[^1];
        Assert.Equal(Fixture.TableNumber, table.FileNumber);
        foreach (IInternalIterator child in children)
        {
            child.SeekToFirst();
            Assert.True(child.IsValid);
            child.SeekToLast();
            child.Prev();
            child.Next();
            child.Seek(child.UserKey, child.Trailer);
            child.SeekForPrev(child.UserKey, child.Trailer);
            Assert.True(child.Value.Length >= 0);
            child.Dispose();
            child.Dispose();
            Assert.Throws<ObjectDisposedException>(() => child.IsValid);
            Assert.Throws<ObjectDisposedException>(() => child.UserKey.Length);
            Assert.Throws<ObjectDisposedException>(() => child.Trailer);
            Assert.Throws<ObjectDisposedException>(() => child.Value.Length);
            Assert.Throws<ObjectDisposedException>(child.SeekToFirst);
            Assert.Throws<ObjectDisposedException>(child.SeekToLast);
            Assert.Throws<ObjectDisposedException>(() => child.Seek("a"u8, 0));
            Assert.Throws<ObjectDisposedException>(() => child.SeekForPrev("a"u8, 0));
            Assert.Throws<ObjectDisposedException>(child.Next);
            Assert.Throws<ObjectDisposedException>(child.Prev);
        }

        Assert.Throws<ObjectDisposedException>(() => table.FileNumber);
        Assert.Throws<ArgumentNullException>(() => new MemTableInternalIterator(null!));
        Assert.Throws<ArgumentNullException>(() => new MergingIterator(null!, []));
        Assert.Throws<ArgumentNullException>(() => new MergingIterator(Comparer, null!));
        Assert.Throws<ArgumentNullException>(() => new MergingIterator(Comparer, [null!]));
    }

    [Fact]
    public void TableAdapterReleasesTheLeaseWhenTheReaderCannotCreateAnIterator()
    {
        using var fixture = new Fixture(9, memTables: 1, entries: 10);
        TableCacheLease lease = fixture.Cache.Borrow(Fixture.TableNumber);
        lease.Reader.Dispose();

        Assert.Throws<ObjectDisposedException>(() => new TableInternalIterator(lease, fillCache: true));
    }

    private static void AssertAt(MergingIterator iterator, Entry expected, int seed)
    {
        Assert.True(iterator.IsValid, $"seed {seed}");
        Assert.Equal(expected.UserKey, iterator.UserKey.ToArray());
        Assert.Equal(expected.Trailer, iterator.Trailer);
        Assert.Equal(expected.Value, iterator.Value.ToArray());
    }

    private sealed record Entry(byte[] UserKey, ulong Trailer, byte[] Value);

    private sealed class Fixture : IDisposable
    {
        public const ulong TableNumber = 5;
        private readonly List<SkipListMemTable> _tables = [];

        public Fixture(int seed, int memTables, int entries)
        {
            var random = new Random(seed);
            var tableEntries = new List<Entry>();
            for (int index = 0; index < memTables; index++)
            {
                _tables.Add(new SkipListMemTable(Comparer, (uint)index + 1));
            }

            for (int sequence = 1; sequence <= entries; sequence++)
            {
                byte[] userKey = Encoding.ASCII.GetBytes($"k{random.Next(50):D3}");
                var type = (EntryType)random.Next(2);
                byte[] value = type == EntryType.Put ? Encoding.ASCII.GetBytes($"v{sequence}") : [];
                var entry = new Entry(userKey, InternalKey.PackTrailer((ulong)sequence, type), value);
                Model.Add(entry);
                int source = random.Next(memTables + 1);
                if (source == memTables)
                {
                    tableEntries.Add(entry);
                }
                else
                {
                    _tables[source].Add((ulong)sequence, type, userKey, value);
                }
            }

            Model.Sort((left, right) => Comparer.Compare(left.UserKey, left.Trailer, right.UserKey, right.Trailer));
            tableEntries.Sort((left, right) => Comparer.Compare(left.UserKey, left.Trailer, right.UserKey, right.Trailer));
            if (tableEntries.Count == 0)
            {
                tableEntries.Add(new Entry("zzz"u8.ToArray(), InternalKey.PackTrailer((ulong)entries + 1, EntryType.Put), []));
                Model.Add(tableEntries[0]);
            }

            var fileSystem = new InMemoryFileSystem();
            fileSystem.CreateDirectory(Directory);
            string name = DatabaseFileNames.Table((long)TableNumber);
            using (IRandomAccessFile file = fileSystem.CreateFile(Path.Combine(Directory, name)))
            {
                var options = new TableBuilderOptions(Comparer, 256, 10, null, 0, BlockCompression.None, 1,
                    new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
                using var builder = new TableBuilder(file, name, options);
                foreach (Entry entry in tableEntries)
                {
                    byte[] key = new byte[entry.UserKey.Length + InternalKey.TrailerSize];
                    InternalKey.Encode(key, entry.UserKey, entry.Trailer);
                    builder.Add(key, entry.Value);
                }

                builder.Finish();
            }

            Cache = new TableCache(fileSystem, Directory, 4, Comparer, null, null);
        }

        public List<Entry> Model { get; } = [];

        public TableCache Cache { get; }

        public IInternalIterator[] CreateChildren()
        {
            var children = new List<IInternalIterator>();
            foreach (SkipListMemTable table in _tables)
            {
                children.Add(new MemTableInternalIterator(table));
            }

            children.Add(new TableInternalIterator(Cache.Borrow(TableNumber), fillCache: true));
            return [.. children];
        }

        public void Dispose() => Cache.Dispose();
    }

    internal sealed class ThrowingChild : IInternalIterator
    {
        public bool Disposed { get; private set; }

        public bool IsValid => false;

        public ReadOnlySpan<byte> UserKey => throw new InvalidOperationException();

        public ulong Trailer => throw new InvalidOperationException();

        public ReadOnlySpan<byte> Value => throw new InvalidOperationException();

        public void SeekToFirst()
        {
        }

        public void SeekToLast()
        {
        }

        public void Seek(ReadOnlySpan<byte> userKey, ulong trailer)
        {
        }

        public void SeekForPrev(ReadOnlySpan<byte> userKey, ulong trailer)
        {
        }

        public void Next()
        {
        }

        public void Prev()
        {
        }

        public void Dispose()
        {
            Disposed = true;
            throw new IOException("Simulated disposal failure.");
        }
    }

    private sealed class ExtremeComparer : IKeyComparer
    {
        public string Name => "test.extreme";

        public int Compare(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
        {
            int order = left.SequenceCompareTo(right);
            return order < 0 ? int.MinValue : order > 0 ? int.MaxValue : 0;
        }

        public void FindShortestSeparator(ReadOnlySpan<byte> start, ReadOnlySpan<byte> limit, System.Buffers.IBufferWriter<byte> destination) =>
            System.Buffers.BuffersExtensions.Write(destination, start);

        public void FindShortSuccessor(ReadOnlySpan<byte> key, System.Buffers.IBufferWriter<byte> destination) =>
            System.Buffers.BuffersExtensions.Write(destination, key);
    }
}
