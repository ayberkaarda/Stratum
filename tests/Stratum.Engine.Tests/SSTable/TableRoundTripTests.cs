using System.Buffers;
using System.Text;
using Stratum.Engine.Cache;
using Stratum.Engine.IO;
using Stratum.Engine.Primitives;
using Stratum.Engine.Primitives.Comparers;
using Stratum.Engine.SSTable;
using static Stratum.Engine.Tests.SSTable.TableTestSupport;

namespace Stratum.Engine.Tests.SSTable;

[Collection(AllocationTestGroup.Name)]
public sealed class TableRoundTripTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(BlockCompression.None, 1, 301)]
    [InlineData(BlockCompression.None, 100, 2000)]
    [InlineData(BlockCompression.None, 4096, 50000)]
    [InlineData(BlockCompression.Deflate, 100, 2000)]
    [InlineData(BlockCompression.Zstd, 4096, 50000)]
    public void Seeded_tables_match_a_snapshot_model_and_bidirectional_iteration(BlockCompression compression, int target, int count)
    {
        const int Seed = 719033;
        output.WriteLine($"Seed: {Seed}; codec: {compression}; target: {target}; count: {count}");
        var random = new Random(Seed);
        var entries = new List<KeyValuePair<byte[], byte[]>>();
        ulong rawKeys = 0, rawValues = 0, tombstones = 0;
        for (int i = 0; i < count; i++)
        {
            ulong sequence = (ulong)(9 - i % 9);
            EntryType type = random.Next(5) == 0 ? EntryType.Delete : EntryType.Put;
            byte[] key = Key($"key-{i / 9:D6}", sequence, type), value = type == EntryType.Delete ? [] : new byte[random.Next(0, 90)];
            if (i % 2 == 0)
            {
                random.NextBytes(value);
            }
            else
            {
                value.AsSpan().Fill(97);
            }
            entries.Add(new(key, value));
            rawKeys += (ulong)key.Length;
            rawValues += (ulong)value.Length;
            if (type == EntryType.Delete)
            {
                tombstones++;
            }
        }
        TableBuilderOptions options = Options(target, compression, prefix: new Prefix());
        byte[] bytes = Build(entries, options);
        Assert.Equal(bytes, Build(entries, options));
        using var cache = new BlockCache(16 * 1024 * 1024, 1);
        using TableReader reader = Open(bytes, cache, new Prefix());
        Assert.Equal((ulong)count, reader.Properties.Entries);
        Assert.Equal(rawKeys, reader.Properties.RawKeyBytes);
        Assert.Equal(rawValues, reader.Properties.RawValueBytes);
        Assert.Equal(tombstones, reader.Properties.Tombstones);
        Assert.Equal(entries[0].Key, reader.Properties.SmallestKey);
        Assert.Equal(entries[^1].Key, reader.Properties.LargestKey);
        Assert.Equal(Time, reader.Properties.CreationTime);
        Assert.Equal((ulong)reader.DataBlockCount, reader.Properties.DataBlocks);
        Assert.True(reader.DataBlockCount > 1);
        Assert.True(reader.PrefixMayMatch("key"u8));
        Assert.NotNull(reader.KeyFilter);
        Assert.NotNull(reader.PrefixFilter);
        Assert.Equal(10, reader.Properties.FilterBitsPerKey);
        Assert.Equal("fixed-three", reader.Properties.PrefixExtractorName);
        using TableIterator iterator = reader.CreateIterator();
        Assert.False(iterator.IsValid);
        int index = 0;
        for (iterator.SeekToFirst(); iterator.IsValid; iterator.Next(), index++)
        {
            Assert.Equal(entries[index].Key, iterator.Key.ToArray());
            Assert.Equal(entries[index].Value, iterator.Value.ToArray());
            Assert.Equal(InternalKey.ExtractUserKey(entries[index].Key).ToArray(), iterator.UserKey.ToArray());
            Assert.Equal(InternalKey.ExtractTrailer(entries[index].Key), iterator.Trailer);
        }
        Assert.Equal(count, index);
        index = count - 1;
        for (iterator.SeekToLast(); iterator.IsValid; iterator.Prev(), index--)
        {
            Assert.Equal(entries[index].Key, iterator.Key.ToArray());
        }
        Assert.Equal(-1, index);
        var destination = new ArrayBufferWriter<byte>(256);
        for (int sample = 0; sample < 500; sample++)
        {
            int group = random.Next((count + 8) / 9 + 2);
            ulong snapshot = (ulong)random.Next(0, 12);
            byte[] user = Encoding.ASCII.GetBytes($"key-{group:D6}");
            int expected = -1;
            for (int candidate = group * 9; candidate < Math.Min(count, (group + 1) * 9); candidate++)
            {
                if (InternalKey.GetSequence(InternalKey.ExtractTrailer(entries[candidate].Key)) <= snapshot)
                {
                    expected = candidate;
                    break;
                }
            }
            destination.Clear();
            TableLookupResult result = reader.Get(user, snapshot, destination);
            if (expected < 0)
            {
                Assert.Equal(TableLookupResult.NotFound, result);
                Assert.Equal(0, destination.WrittenCount);
            }
            else
            {
                EntryType type = InternalKey.GetEntryType(InternalKey.ExtractTrailer(entries[expected].Key));
                Assert.Equal(type == EntryType.Delete ? TableLookupResult.Deleted : TableLookupResult.Found, result);
                Assert.Equal(entries[expected].Value, destination.WrittenSpan.ToArray());
            }
            ulong trailer = InternalKey.SeekTrailer(snapshot);
            iterator.Seek(user, trailer);
            int first = Math.Min(count, group * 9);
            while (first < count && InternalKeyComparer.Bytewise.Compare(InternalKey.ExtractUserKey(entries[first].Key), InternalKey.ExtractTrailer(entries[first].Key), user, trailer) < 0)
            {
                first++;
            }
            Assert.Equal(first < count, iterator.IsValid);
            if (iterator.IsValid)
            {
                Assert.Equal(entries[first].Key, iterator.Key.ToArray());
                if (first > 0)
                {
                    iterator.Prev();
                    iterator.Next();
                    Assert.Equal(entries[first].Key, iterator.Key.ToArray());
                }
            }
            iterator.SeekForPrev(user, trailer);
            int prev = first < count && InternalKeyComparer.Bytewise.Compare(InternalKey.ExtractUserKey(entries[first].Key), InternalKey.ExtractTrailer(entries[first].Key), user, trailer) == 0 ? first : first - 1;
            Assert.Equal(prev >= 0, iterator.IsValid);
            if (iterator.IsValid)
            {
                Assert.Equal(entries[prev].Key, iterator.Key.ToArray());
            }
        }
        iterator.Seek("a"u8, InternalKey.MaxSequenceTrailer);
        Assert.Equal(entries[0].Key, iterator.Key.ToArray());
        iterator.SeekForPrev("a"u8, InternalKey.MaxSequenceTrailer);
        Assert.False(iterator.IsValid);
        iterator.Seek("z"u8, 1);
        Assert.False(iterator.IsValid);
        iterator.SeekForPrev("z"u8, 1);
        Assert.Equal(entries[^1].Key, iterator.Key.ToArray());
        Assert.True(reader.ResidentMetadataBytes > 0);
        Assert.Equal(bytes.Length, reader.FileLength);
        Assert.Equal(FileName, reader.FileName);
        Assert.Equal(7UL, reader.FileNumber);
    }
    [Fact]
    public void Cache_hits_allocate_zero_bytes_and_filters_avoid_data_reads()
    {
        byte[] bytes = Build([new(Key("apple"), "red"u8.ToArray()), new(Key("pear"), [])]);
        using var cache = new BlockCache(1024 * 1024, 1);
        using TableReader reader = Open(bytes, cache);
        var destination = new ArrayBufferWriter<byte>(64);
        Assert.Equal(0, AllocationMeter.MeasureSteadyState(_ =>
{
    destination.Clear(); if (reader.Get("apple"u8, 1, destination) != TableLookupResult.Found)
    {
        throw new InvalidOperationException("Expected hit.");
    }
}
, 10000));
        Assert.True(cache.Hits > 0);
        Assert.Equal(1, cache.EntryCount);
        long requests = cache.Requests;
        Assert.Equal(TableLookupResult.NotFound, reader.Get("missing"u8, 1, destination));
        Assert.Equal(requests, cache.Requests);
        using TableReader noPrefix = Open(bytes);
        Assert.Null(noPrefix.PrefixFilter);
        Assert.True(noPrefix.PrefixMayMatch("any"u8));
        using TableReader unconfigured = Open(Build([new(Key("apple"), [])], Options(prefix: new Prefix())));
        Assert.Null(unconfigured.PrefixFilter);
        Assert.NotNull(unconfigured.PrefixFilterHandle);
        using TableReader emptyIdentity = Open(Build([new(Key("apple"), [])], Options(prefix: new Prefix())), prefix: new Prefix(""));
        Assert.Null(emptyIdentity.PrefixFilter);
    }
    [Fact]
    public void Cutting_limits_and_uncompressed_random_data_are_exact()
    {
        byte[] bigKey = new byte[4104];
        bigKey.AsSpan(0, 4096).Fill(97);
        InternalKey.Encode(bigKey, bigKey.AsSpan(0, 4096), 1, EntryType.Put);
        byte[] value = new byte[4194304];
        new Random(781).NextBytes(value);
        byte[] next = bigKey.ToArray();
        next[4095] = 98;
        byte[] bytes = Build([new(bigKey, value), new(next, value)], Options(TableFormat.MaxDataBlockContents, BlockCompression.Zstd, 0));
        using TableReader reader = Open(bytes);
        Assert.Equal(2, reader.DataBlockCount);
        Assert.Null(reader.KeyFilter);
        Assert.Equal(0, reader.Properties.FilterBitsPerKey);
        BlockIterator index = reader.CreateIndexIterator();
        index.SeekToFirst();
        TableBlockHandle first = Handle(index.Value);
        TableBlockCheck check = reader.CheckBlock(first);
        Assert.Equal(0, check.CompressionByte);
        Assert.Equal((long)first.Size, check.UncompressedLength);
        using TableIterator iterator = reader.CreateIterator(false);
        iterator.SeekToFirst();
        Assert.Equal(value, iterator.Value.ToArray());
        iterator.Next();
        Assert.Equal(next, iterator.Key.ToArray());
        foreach (int target in new[]
{
 1, 100, 4096
}
)
        {
            byte[] own = Build([new(Key("a"), []), new(Key("b"), new byte[10000]), new(Key("c"), [])], Options(target));
            using TableReader table = Open(own);
            Assert.Equal(3, table.DataBlockCount);
        }
    }
    [Fact]
    public void Builder_argument_errors_leave_it_usable_and_io_errors_fault_it()
    {
        using IRandomAccessFile file = File([]);
        using var builder = new TableBuilder(file, FileName, Options());
        Assert.Throws<InvalidOperationException>(() => builder.Finish());
        Assert.Equal(0UL, builder.EntryCount);
        Assert.Equal(0, builder.FileSize);
        Assert.Equal(0, builder.EstimatedFileSize);
        Assert.Throws<ArgumentException>(() => builder.Add([], []));
        Assert.Throws<ArgumentException>(() => builder.Add(Key("a", 1, EntryType.Delete), [1]));
        Assert.Throws<ArgumentException>(() => builder.Add(Key("a"), new byte[4194305]));
        builder.Add(Key("b"), []);
        Assert.True(builder.EstimatedFileSize > 0);
        Assert.Throws<ArgumentException>(() => builder.Add(Key("a"), []));
        Assert.Throws<ArgumentException>(() => builder.Add(Key("b"), []));
        Assert.False(builder.IsFaulted);
        builder.Add(Key("c"), []);
        TableBuildResult result = builder.Finish();
        Assert.Equal(file.Length, result.FileSize);
        Assert.Equal(2UL, result.Entries);
        Assert.Equal(1UL, result.DataBlocks);
        Assert.Equal(Key("b"), result.SmallestKey);
        Assert.Equal(Key("c"), result.LargestKey);
        Assert.Equal(1UL, result.SmallestSequence);
        Assert.Equal(1UL, result.LargestSequence);
        Assert.Throws<InvalidOperationException>(() => builder.Add(Key("d"), []));
        Assert.Throws<InvalidOperationException>(() => builder.Finish());
        builder.Dispose();
        Assert.Throws<ObjectDisposedException>(() => builder.Finish());
        foreach (FileSystemOperation operation in new[]
{
 FileSystemOperation.Write, FileSystemOperation.Flush
}
)
        {
            var fs = new InMemoryFileSystem();
            fs.CreateDirectory("faults");
            using IRandomAccessFile faulty = fs.CreateFile(Path.Combine("faults", FileName));
            using var subject = new TableBuilder(faulty, FileName, Options());
            subject.Add(Key("a"), []);
            fs.InjectFault(operation);
            Assert.Throws<IOException>(() => subject.Finish());
            Assert.True(subject.IsFaulted);
            Assert.Throws<InvalidOperationException>(() => subject.Add(Key("b"), []));
            Assert.Throws<InvalidOperationException>(() => subject.Finish());
        }
        Assert.Throws<ArgumentException>(() => new TableBuilder(file, FileName, Options(0)));
        Assert.Throws<ArgumentException>(() => new TableBuilder(file, FileName, Options() with
        {
            BloomBitsPerKey = 33
        }
       ));
        Assert.Throws<ArgumentException>(() => new TableBuilder(file, FileName, Options() with
        {
            PrefixBloomBitsPerKey = -1
        }
       ));
        Assert.Throws<ArgumentException>(() => new TableBuilder(file, FileName, Options() with
        {
            CreationTime = DateTimeOffset.UnixEpoch.AddDays(-1)
        }
       ));
        var converted = TableBuilderOptions.From(new StratumOptions(), Time);
        Assert.Equal(4096, converted.DataBlockBytes);
        Assert.Equal(BlockCompression.Zstd, converted.Compression);
    }
    [Fact]
    public void Iterator_pins_survive_eviction_and_disposal_is_enforced()
    {
        byte[] bytes = Build([new(Key("a"), "first"u8.ToArray()), new(Key("b"), "second"u8.ToArray())], Options(1));
        using var cache = new BlockCache(140, 1);
        using TableReader reader = Open(bytes, cache);
        using TableIterator first = reader.CreateIterator();
        using TableIterator second = reader.CreateIterator();
        first.SeekToFirst();
        second.SeekToLast();
        Assert.Equal("first"u8.ToArray(), first.Value.ToArray());
        first.Dispose();
        first.Dispose();
        Assert.Throws<ObjectDisposedException>(() => first.IsValid);
        Assert.Throws<ObjectDisposedException>(first.SeekToFirst);
        Assert.Throws<ObjectDisposedException>(() => first.Key.ToArray());
        Assert.Throws<ObjectDisposedException>(() => first.Value.ToArray());
        reader.Dispose();
        reader.Dispose();
        Assert.Throws<ObjectDisposedException>(() => second.IsValid);
        Assert.Throws<ObjectDisposedException>(() => reader.Get("a"u8, 1, new ArrayBufferWriter<byte>()));
        Assert.Throws<ObjectDisposedException>(() => reader.CreateIterator());
        Assert.Throws<ObjectDisposedException>(() => reader.CreateIndexIterator());
        Assert.Throws<ObjectDisposedException>(() => reader.PrefixMayMatch([]));
    }
}

