using System.Text;
using Stratum.Engine.MemTable;
using Stratum.Engine.Read;
using Stratum.Engine.Version;

namespace Stratum.Engine.Tests.Read;

public sealed class DbIteratorTests
{
    [Fact]
    public void MergesAllSourcesAndChangesDirectionAtEveryPosition()
    {
        using ReadFixture fixture = Populated();
        ReadView view = fixture.View();
        try
        {
            using DbIterator iterator = fixture.Iterator(view, 20);
            Assert.False(iterator.IsValid);
            Assert.Throws<InvalidOperationException>(() => iterator.Key.ToArray());
            Assert.Throws<InvalidOperationException>(() => iterator.Value.ToArray());
            Assert.Throws<InvalidOperationException>(() => iterator.Sequence);
            iterator.Next();
            iterator.Prev();
            Assert.False(iterator.IsValid);
            Assert.Equal(20UL, iterator.SnapshotSequence);
            string[] keys = ["aa", "bb", "cc", "ee", "ff", "zz"];
            for (int index = 0; index < keys.Length; index++)
            {
                byte[] key = Encoding.UTF8.GetBytes(keys[index]);
                iterator.Seek(key);
                AssertEntry(iterator, keys[index]);
                iterator.Next();
                if (index + 1 < keys.Length)
                {
                    AssertEntry(iterator, keys[index + 1]);
                    iterator.Prev();
                    AssertEntry(iterator, keys[index]);
                }
                else
                {
                    Assert.False(iterator.IsValid);
                }

                iterator.SeekForPrev(key);
                AssertEntry(iterator, keys[index]);
                iterator.Prev();
                if (index > 0)
                {
                    AssertEntry(iterator, keys[index - 1]);
                    iterator.Next();
                    AssertEntry(iterator, keys[index]);
                }
            }

            Assert.Equal(keys, Forward(iterator));
            iterator.SeekToLast();
            var reverse = new List<string>();
            while (iterator.IsValid)
            {
                reverse.Add(Text(iterator.Key));
                iterator.Prev();
            }

            Array.Reverse(keys);
            Assert.Equal(keys, reverse);
            iterator.Seek("bd"u8);
            AssertEntry(iterator, "cc");
            iterator.SeekForPrev("bd"u8);
            AssertEntry(iterator, "bb");
            iterator.Seek("zzz"u8);
            Assert.False(iterator.IsValid);
            iterator.SeekForPrev("a"u8);
            Assert.False(iterator.IsValid);
        }
        finally
        {
            view.Release();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EveryMovementHonorsBoundsAndPrefix(bool filters)
    {
        using var fixture = new ReadFixture(new ReadFixture.FirstBytePrefix());
        fixture.TableWithPrefixFilter(0, 1, filters, new ReadFixture.Entry("aa", 1, "a"), new ReadFixture.Entry("ab", 2, "b"), new ReadFixture.Entry("ac", 3, "c"));
        fixture.TableWithPrefixFilter(1, 2, filters, new ReadFixture.Entry("ad", 4, "d"));
        fixture.TableWithPrefixFilter(1, 3, filters, new ReadFixture.Entry("ba", 5, "e"));
        fixture.TableWithPrefixFilter(1, 4, filters, new ReadFixture.Entry("ca", 6, "f"));
        fixture.TableWithPrefixFilter(0, 5, filters, new ReadFixture.Entry("bb", 7, "g"));
        // An out-of-domain key sorts inside the supplied bounds but must be rejected by equality checks.
        fixture.Active.Table.Add(8, EntryType.Put, "a"u8, "short"u8);
        ReadView view = fixture.View();
        try
        {
            var options = new ReadOptions { Prefix = "a"u8.ToArray(), LowerBound = "ab"u8.ToArray(), UpperBound = "az"u8.ToArray() };
            using DbIterator iterator = fixture.Iterator(view, options: options);
            string[] expected = ["ab", "ac", "ad"];
            Assert.Equal(expected, Forward(iterator));
            iterator.SeekToLast();
            AssertEntry(iterator, "ad");
            iterator.Prev();
            AssertEntry(iterator, "ac");
            iterator.Seek("a"u8);
            AssertEntry(iterator, "ab");
            iterator.SeekForPrev("z"u8);
            AssertEntry(iterator, "ad");
            iterator.SeekForPrev("aa"u8);
            Assert.False(iterator.IsValid);
            iterator.Seek("b"u8);
            Assert.False(iterator.IsValid);
            using DbIterator empty = fixture.Iterator(view, options: options with { LowerBound = "c"u8.ToArray() });
            empty.SeekToFirst();
            empty.Next();
            empty.SeekToLast();
            Assert.False(empty.IsValid);
            using DbIterator prefixOnly = fixture.Iterator(view, options: new ReadOptions { Prefix = "a"u8.ToArray() });
            string[] all = ["aa", "ab", "ac", "ad"];
            Assert.Equal(all, Forward(prefixOnly));
        }
        finally
        {
            view.Release();
        }
    }

    [Fact]
    public void PrefixBoundsAreIntersectedAndCopied()
    {
        byte[] lower = "aa"u8.ToArray();
        byte[] upper = "az"u8.ToArray();
        byte[] prefix = "a"u8.ToArray();
        var options = new ReadOptions { LowerBound = lower, UpperBound = upper, Prefix = prefix, FillCache = false };
        var database = new StratumOptions { PrefixExtractor = new ReadFixture.FirstBytePrefix() };
        var settings = IteratorSettings.Create(options, database);
        Assert.False(settings.FillCache);
        lower[0] = upper[0] = prefix[0] = 0;
        Assert.Equal("aa"u8.ToArray(), settings.LowerBound);
        Assert.Equal("az"u8.ToArray(), settings.UpperBound);
        Assert.Equal("a"u8.ToArray(), settings.Prefix);
        Assert.Throws<ArgumentException>(() => IteratorSettings.Create(options, new StratumOptions()));
        Assert.True(IteratorSettings.Create(null, database).FillCache);
        var wider = IteratorSettings.Create(new ReadOptions
        {
            LowerBound = "0"u8.ToArray(),
            UpperBound = "z"u8.ToArray(),
            Prefix = "a"u8.ToArray()
        }, database);
        Assert.Equal("a"u8.ToArray(), wider.LowerBound);
        Assert.Equal("b"u8.ToArray(), wider.UpperBound);
        var unbounded = IteratorSettings.Create(new ReadOptions { Prefix = new byte[] { 255 } }, database);
        Assert.Null(unbounded.UpperBound);
    }

    [Fact]
    public void FullScanObserverRunsOnlyAtTheEndOfACompleteForwardTraversal()
    {
        using ReadFixture fixture = Populated();
        ReadView view = fixture.View();
        var scans = new List<long>();
        try
        {
            using DbIterator iterator = fixture.Iterator(view, 20, scan: scans.Add);
            iterator.SeekToFirst();
            iterator.Next();
            iterator.SeekToLast();
            iterator.Prev();
            Assert.Empty(scans);
            long expected = 0;
            iterator.SeekToFirst();
            while (iterator.IsValid)
            {
                expected += iterator.Key.Length + iterator.Value.Length;
                iterator.Next();
            }

            iterator.Next();
            Assert.Equal(new[] { expected }, scans);
            iterator.Seek("a"u8);
            while (iterator.IsValid)
            {
                iterator.Next();
            }

            Assert.Single(scans);
            using DbIterator bounded = fixture.Iterator(view, options: new ReadOptions { LowerBound = "a"u8.ToArray() }, scan: scans.Add);
            Forward(bounded);
            Assert.Single(scans);
        }
        finally
        {
            view.Release();
        }

        using var emptyFixture = new ReadFixture();
        ReadView emptyView = emptyFixture.View();
        using DbIterator empty = emptyFixture.Iterator(emptyView, scan: scans.Add);
        empty.SeekToFirst();
        Assert.Equal(0, scans[1]);
        emptyView.Release();
    }

    [Fact]
    public void DisposeAndConstructionFailureReleaseEveryPin()
    {
        using ReadFixture fixture = Populated();
        ReadView view = fixture.View();
        int releases = 0;
        DbIterator iterator = fixture.Iterator(view, released: _ => releases++);
        iterator.SeekToFirst();
        Assert.Equal(2, view.ReferenceCount);
        var readers = new List<Stratum.Engine.SSTable.TableReader>();
        foreach (List<FileMetadata> level in fixture.Levels)
        {
            foreach (FileMetadata file in level)
            {
                using Stratum.Engine.Cache.TableCacheLease lease = fixture.Tables.Borrow(file.Number);
                readers.Add(lease.Reader);
            }
        }

        fixture.Tables.Dispose();
        iterator.Invalidate();
        iterator.Dispose();
        Assert.Equal(1, releases);
        Assert.Equal(1, view.ReferenceCount);
        lock (fixture.MetadataLock) { Assert.Null(fixture.Registry.OldestSequence); }
        Assert.Equal(0, fixture.Blocks.PinnedBytes);
        Assert.All(readers, static reader => Assert.Throws<ObjectDisposedException>(reader.RequireAlive));
        Assert.Throws<ObjectDisposedException>(() => iterator.IsValid);
        Assert.Throws<ObjectDisposedException>(() => iterator.Key.ToArray());
        Assert.Throws<ObjectDisposedException>(() => iterator.Value.ToArray());
        Assert.Throws<ObjectDisposedException>(() => iterator.Sequence);
        Assert.Throws<ObjectDisposedException>(() => iterator.SnapshotSequence);
        Assert.Throws<ObjectDisposedException>(iterator.SeekToFirst);
        Assert.Throws<ObjectDisposedException>(iterator.Next);
        Assert.Throws<ObjectDisposedException>(iterator.Prev);
        Assert.Throws<ObjectDisposedException>(() => fixture.Iterator(view));
        Assert.Equal(1, view.ReferenceCount);
        lock (fixture.MetadataLock) { Assert.Null(fixture.Registry.OldestSequence); }
        view.Release();
    }

    [Fact]
    public async Task InvalidationRacingMovementsReleasesOnce()
    {
        const int Seed = 47021;
        TestContext.Current.TestOutputHelper!.WriteLine($"Seed: {Seed}");
        using ReadFixture fixture = Populated();
        ReadView view = fixture.View();
        try
        {
            for (int pass = 0; pass < 40; pass++)
            {
                int releases = 0;
                CancellationToken token = TestContext.Current.CancellationToken;
                var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var invalidating = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var resume = new ManualResetEventSlim();
                bool pause = false;
                using DbIterator iterator = fixture.Iterator(view,
                    released: _ => Interlocked.Increment(ref releases), scan: _ =>
                    {
                        if (!pause) { return; }
                        entered.TrySetResult();
                        resume.Wait(token);
                    });
                // Dedicated threads keep the deliberately blocked movement off the shared pool.
                Task consumer = Task.Factory.StartNew(() =>
                {
                    var random = new Random(Seed + pass);
                    for (int move = 0; move < 200; move++)
                    {
                        switch (random.Next(4))
                        {
                            case 0: iterator.SeekToFirst(); break;
                            case 1: iterator.SeekToLast(); break;
                            case 2: iterator.Next(); break;
                            case 3: iterator.Prev(); break;
                        }
                    }

                    pause = true;
                    try { Forward(iterator); }
                    catch (ObjectDisposedException)
                    {
                        Assert.True(entered.Task.IsCompleted);
                        Assert.Throws<ObjectDisposedException>(iterator.Next);
                    }
                }, token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                Task? invalidator = null;
                try
                {
                    await entered.Task.WaitAsync(token);
                    invalidator = Task.Factory.StartNew(() =>
                    {
                        invalidating.SetResult();
                        iterator.Invalidate();
                    }, token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                    await invalidating.Task.WaitAsync(token);
                    Assert.False(invalidator.IsCompleted);
                    Assert.Equal(0, Volatile.Read(ref releases));
                    Assert.Equal(2, view.ReferenceCount);
                }
                finally
                {
                    resume.Set();
                    await consumer.WaitAsync(token);
                    if (invalidator is not null) { await invalidator.WaitAsync(token); }
                }

                Assert.Throws<ObjectDisposedException>(iterator.Next);
                Assert.Throws<ObjectDisposedException>(iterator.Prev);
                iterator.Dispose();
                Assert.Equal(1, releases);
                Assert.Equal(1, view.ReferenceCount);
                lock (fixture.MetadataLock) { Assert.Null(fixture.Registry.OldestSequence); }
                Assert.Equal(0, fixture.Blocks.PinnedBytes);
            }
        }
        finally
        {
            view.Release();
        }
    }

    [Fact]
    public void LongValuesReverseTombstonesAndMissingTablesPreserveOwnership()
    {
        using var fixture = new ReadFixture();
        string value = new('v', 2000);
        fixture.Table(1, 1, new ReadFixture.Entry("aa", 1, value), new ReadFixture.Entry("aa", 3, null),
            new ReadFixture.Entry("bb", 2, value));
        ReadView view = fixture.View();
        try
        {
            using DbIterator old = fixture.Iterator(view, 2);
            old.SeekToLast();
            Assert.Equal(value, Text(old.Value));
            old.Prev();
            AssertEntry(old, "aa");
            Assert.Equal(value, Text(old.Value));
            using DbIterator current = fixture.Iterator(view, 3);
            current.SeekToLast();
            AssertEntry(current, "bb");
            current.Prev();
            Assert.False(current.IsValid);
        }
        finally
        {
            view.Release();
        }

        using var missing = new ReadFixture();
        FileMetadata file = missing.Table(0, 1, new ReadFixture.Entry("k", 1, "v"));
        missing.FileSystem.DeleteFile(Path.Combine("db", file.FileName));
        ReadView missingView = missing.View();
        Assert.Throws<StratumCorruptionException>(() => missing.Iterator(missingView));
        Assert.Equal(1, missingView.ReferenceCount);
        lock (missing.MetadataLock) { Assert.Null(missing.Registry.OldestSequence); }
        missingView.Release();
    }

    [Fact]
    public void ExactBoundsAreExclusiveAboveAndInclusiveBelowInBothDirections()
    {
        using var fixture = new ReadFixture();
        fixture.Table(0, 1, new ReadFixture.Entry("a", 1, "a"), new ReadFixture.Entry("b", 2, "b"),
            new ReadFixture.Entry("c", 3, "c"), new ReadFixture.Entry("d", 4, "d"));
        ReadView view = fixture.View();
        try
        {
            using DbIterator iterator = fixture.Iterator(view, options: new ReadOptions
            { LowerBound = "b"u8.ToArray(), UpperBound = "d"u8.ToArray() });
            string[] expected = ["b", "c"];
            Assert.Equal(expected, Forward(iterator));
            iterator.SeekToLast(); AssertEntry(iterator, "c");
            iterator.Prev(); AssertEntry(iterator, "b");
            iterator.Prev(); Assert.False(iterator.IsValid);
            iterator.Seek("d"u8); Assert.False(iterator.IsValid);
            iterator.SeekForPrev("b"u8); AssertEntry(iterator, "b");
        }
        finally { view.Release(); }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void FileEndingAtLowerBoundIsIncludedAndFileStartingAtUpperBoundIsSkipped(int level)
    {
        using var fixture = new ReadFixture();
        fixture.Table(level, 1, new ReadFixture.Entry("a", 1, "a"), new ReadFixture.Entry("b", 2, "b"));
        fixture.Table(level, 2, new ReadFixture.Entry("c", 3, "c"));
        FileMetadata upper = fixture.Table(level, 3, new ReadFixture.Entry("d", 4, "d"), new ReadFixture.Entry("e", 5, "e"));
        // Opening this file would fail, so every movement must exclude it by its smallest key.
        fixture.FileSystem.DeleteFile(Path.Combine("db", upper.FileName));
        ReadView view = fixture.View();
        try
        {
            using DbIterator iterator = fixture.Iterator(view, options: new ReadOptions
            { LowerBound = "b"u8.ToArray(), UpperBound = "d"u8.ToArray() });
            string[] expected = ["b", "c"];
            Assert.Equal(expected, Forward(iterator));
            iterator.SeekToLast(); AssertEntry(iterator, "c");
            iterator.Prev(); AssertEntry(iterator, "b");
            iterator.Prev(); Assert.False(iterator.IsValid);
            iterator.Seek("a"u8); AssertEntry(iterator, "b");
            iterator.Seek("b"u8); AssertEntry(iterator, "b");
            iterator.SeekForPrev("b"u8); AssertEntry(iterator, "b");
            iterator.SeekForPrev("d"u8); AssertEntry(iterator, "c");
            iterator.Seek("d"u8); Assert.False(iterator.IsValid);
        }
        finally { view.Release(); }
    }

    [Fact]
    public void IteratorClampsRequestedSequenceToPinnedViewCeiling()
    {
        using var fixture = new ReadFixture();
        fixture.Active.Table.Add(1, EntryType.Put, "a"u8, "old"u8);
        fixture.Active.Table.Add(2, EntryType.Put, "a"u8, "partial"u8);
        ReadView view = fixture.View(1);
        try
        {
            using DbIterator iterator = fixture.Iterator(view, 2);
            Assert.Equal(1UL, iterator.SnapshotSequence);
            iterator.SeekToFirst(); Assert.Equal("old"u8.ToArray(), iterator.Value.ToArray());
            iterator.SeekToLast(); Assert.Equal(1UL, iterator.Sequence);
        }
        finally { view.Release(); }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void OutOfRangeFilesAreNeverBorrowed(int level)
    {
        using var fixture = new ReadFixture();
        FileMetadata below = fixture.Table(level, 1, new ReadFixture.Entry("a", 1, "a"));
        FileMetadata above = fixture.Table(level, 2, new ReadFixture.Entry("z", 2, "z"));
        fixture.FileSystem.DeleteFile(Path.Combine("db", below.FileName));
        fixture.FileSystem.DeleteFile(Path.Combine("db", above.FileName));
        ReadView view = fixture.View();
        try
        {
            using DbIterator iterator = fixture.Iterator(view, options: new ReadOptions
            { LowerBound = "b"u8.ToArray(), UpperBound = "z"u8.ToArray() });
            iterator.SeekToFirst(); Assert.False(iterator.IsValid);
            iterator.SeekToLast(); Assert.False(iterator.IsValid);
            iterator.Seek("b"u8); Assert.False(iterator.IsValid);
            iterator.SeekForPrev("y"u8); Assert.False(iterator.IsValid);
        }
        finally { view.Release(); }
    }

    [Fact]
    public void ChildDisposalFailureStillReleasesViewRetentionAndCallbackOnce()
    {
        using var fixture = new ReadFixture();
        ReadView view = fixture.View();
        int releases = 0;
        DbIterator iterator = fixture.Iterator(view, released: _ => releases++);
        const System.Reflection.BindingFlags Fields = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        MergingIterator cursor = Assert.IsType<MergingIterator>(typeof(DbIterator).GetField("_cursor", Fields)!.GetValue(iterator));
        IInternalIterator[] children = Assert.IsType<IInternalIterator[]>(typeof(MergingIterator).GetField("_children", Fields)!.GetValue(cursor));
        children[0].Dispose();
        children[0] = new MergingIteratorTests.ThrowingChild();
        try
        {
            Assert.Throws<AggregateException>(iterator.Dispose);
            iterator.Dispose();
            Assert.Equal(1, releases);
            Assert.Equal(1, view.ReferenceCount);
            lock (fixture.MetadataLock) { Assert.Null(fixture.Registry.OldestSequence); }
        }
        finally { view.Release(); }
    }

    [Fact]
    public void SeeksWithinOneLevelFileReuseItsCursorAndSeeksAcrossFilesStayCorrect()
    {
        using var fixture = new ReadFixture();
        fixture.Table(1, 1, new ReadFixture.Entry("a", 1, "a"), new ReadFixture.Entry("b", 2, "b"),
            new ReadFixture.Entry("c", 3, "c"));
        fixture.Table(1, 2, new ReadFixture.Entry("m", 4, "m"), new ReadFixture.Entry("n", 5, "n"));
        fixture.Table(1, 3, new ReadFixture.Entry("x", 6, "x"));
        ReadView view = fixture.View();
        try
        {
            using DbIterator iterator = fixture.Iterator(view);
            string[] targets = ["b", "a", "c", "n", "m", "d", "b", "x", "y", "n", "a", "o", "c"];
            string?[] expected = ["b", "a", "c", "n", "m", "m", "b", "x", null, "n", "a", "x", "c"];
            for (int round = 0; round < 3; round++)
            {
                for (int index = 0; index < targets.Length; index++)
                {
                    iterator.Seek(Encoding.UTF8.GetBytes(targets[index]));
                    if (expected[index] is { } key)
                    {
                        AssertEntry(iterator, key);
                    }
                    else
                    {
                        Assert.False(iterator.IsValid);
                    }
                }

                iterator.SeekForPrev("l"u8);
                AssertEntry(iterator, "c");
                iterator.Next();
                AssertEntry(iterator, "m");
                iterator.SeekForPrev("z"u8);
                AssertEntry(iterator, "x");
                iterator.Prev();
                AssertEntry(iterator, "n");
            }

            byte[] first = Encoding.UTF8.GetBytes("a");
            byte[] second = Encoding.UTF8.GetBytes("c");
            int wrong = 0;
            long allocated = AllocationMeter.MeasureSteadyState(i =>
            {
                iterator.Seek((i & 1) == 0 ? first : second);
                if (!iterator.IsValid)
                {
                    wrong++;
                }
            }, 1_000);

            Assert.Equal(0, allocated);
            Assert.Equal(0, wrong);
        }
        finally
        {
            view.Release();
        }
    }

    private static ReadFixture Populated()
    {
        var fixture = new ReadFixture();
        fixture.Table(6, 1, new ReadFixture.Entry("aa", 1, "old-a"), new ReadFixture.Entry("bb", 2, "old-b"), new ReadFixture.Entry("dd", 3, "old-d"), new ReadFixture.Entry("zz", 4, "z"));
        fixture.Table(2, 2, new ReadFixture.Entry("cc", 5, "c"));
        fixture.Table(2, 3, new ReadFixture.Entry("ee", 6, "e"));
        fixture.Table(0, 4, new ReadFixture.Entry("bb", 7, "b"), new ReadFixture.Entry("dd", 8, null));
        fixture.Table(0, 5, new ReadFixture.Entry("aa", 9, "a"));
        fixture.Immutable.Table.Add(10, EntryType.Put, "ff"u8, []);
        fixture.Active.Table.Add(21, EntryType.Delete, "ee"u8, []);
        fixture.Active.Table.Add(22, EntryType.Put, "gg"u8, "future"u8);
        return fixture;
    }

    internal static string[] Forward(DbIterator iterator)
    {
        var keys = new List<string>();
        iterator.SeekToFirst();
        while (iterator.IsValid)
        {
            keys.Add(Text(iterator.Key));
            iterator.Next();
        }

        return keys.ToArray();
    }

    private static string Text(ReadOnlySpan<byte> bytes) => Encoding.UTF8.GetString(bytes);

    private static void AssertEntry(DbIterator iterator, string key)
    {
        Assert.True(iterator.IsValid);
        Assert.Equal(key, Text(iterator.Key));
    }
}
