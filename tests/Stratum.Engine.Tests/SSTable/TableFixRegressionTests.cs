using System.Buffers.Binary;
using Stratum.Engine.IO;
using Stratum.Engine.Primitives;
using Stratum.Engine.Primitives.Comparers;
using Stratum.Engine.SSTable;
using static Stratum.Engine.Tests.SSTable.TableTestSupport;

namespace Stratum.Engine.Tests.SSTable;

public sealed class TableFixRegressionTests
{
    [Fact]
    public void Invalid_table_cursor_movement_is_a_no_op_until_repositioned()
    {
        using TableReader reader = Open(Build([new(Key("a"), [1]), new(Key("b"), [2])], Options(1)));
        using TableIterator cursor = reader.CreateIterator();
        void AssertInvalidMovement()
        {
            Assert.False(cursor.IsValid);
            cursor.Next();
            cursor.Prev();
            Assert.False(cursor.IsValid);
        }
        AssertInvalidMovement();
        cursor.SeekToLast();
        cursor.Next();
        AssertInvalidMovement();
        cursor.SeekToFirst();
        cursor.Prev();
        AssertInvalidMovement();
        cursor.Seek("z"u8, InternalKey.MaxSequenceTrailer);
        AssertInvalidMovement();
        cursor.SeekForPrev("0"u8, InternalKey.MaxSequenceTrailer);
        AssertInvalidMovement();
        cursor.SeekToFirst();
        Assert.Equal(Key("a"), cursor.Key.ToArray());
        cursor.Next();
        Assert.Equal(Key("b"), cursor.Key.ToArray());
    }

    [Fact]
    public void Built_data_blocks_restart_every_sixteen_entries_and_metadata_every_entry()
    {
        var entries = new List<KeyValuePair<byte[], byte[]>>();
        for (int i = 0; i < 34; i++)
        {
            entries.Add(new(Key($"key-{i:D2}"), [1]));
        }
        byte[] bytes = Build(entries);
        using TableReader reader = Open(bytes);
        BlockIterator index = reader.CreateIndexIterator();
        index.SeekToFirst();
        TableBlockHandle dataHandle = Handle(index.Value);
        AssertRestarts(bytes, dataHandle, 16, 34, InternalKeyComparer.Bytewise);
        AssertRestarts(bytes, reader.Footer.Index, 1, reader.DataBlockCount, InternalKeyComparer.Bytewise);
        AssertRestarts(bytes, reader.Footer.Metaindex, 1, 2, null);
        AssertRestarts(bytes, reader.PropertiesHandle, 1, 13, null);

        byte[] manyBlocks = Build(entries, Options(1, prefix: new Prefix()));
        using TableReader multi = Open(manyBlocks);
        AssertRestarts(manyBlocks, multi.Footer.Index, 1, 34, InternalKeyComparer.Bytewise);
        AssertRestarts(manyBlocks, multi.Footer.Metaindex, 1, 3, null);
    }

    private static void AssertRestarts(byte[] bytes, TableBlockHandle handle, int interval, int entries, InternalKeyComparer? comparer)
    {
        ReadOnlyMemory<byte> contents = bytes.AsMemory((int)handle.Offset, (int)handle.Size);
        int count = BinaryPrimitives.ReadInt32LittleEndian(contents.Span[^4..]);
        Assert.Equal((entries + interval - 1) / interval, count);
        int restartOffset = contents.Length - 4 * (count + 1);
        var cursor = new BlockIterator(comparer);
        cursor.Reset(BlockReader.Open(contents, FileName, (long)handle.Offset));
        int entry = 0;
        for (cursor.SeekToFirst(); cursor.IsValid; cursor.Next(), entry++)
        {
            if (entry % interval == 0)
            {
                int actual = BinaryPrimitives.ReadInt32LittleEndian(contents.Span[(restartOffset + 4 * (entry / interval))..]);
                Assert.Equal(cursor.EntryOffset, actual);
            }
        }
        Assert.Equal(entries, entry);
    }

    [Fact]
    public void Reaching_the_exact_target_finishes_the_data_block()
    {
        byte[] bytes = Build([new(Key("apple"), "red"u8.ToArray()), new(Key("apricot", 2), "amber"u8.ToArray()), new(Key("banana"), [])], Options(48));
        using TableReader reader = Open(bytes);
        Assert.Equal(2, reader.DataBlockCount);
        BlockIterator index = reader.CreateIndexIterator();
        index.SeekToFirst();
        Assert.Equal(new TableBlockHandle(0, 48), Handle(index.Value));
    }

    [Fact]
    public void Unvalidated_internal_keys_fail_with_typed_corruption_during_seek()
    {
        byte[] bytes = WrapEntries([0, 1, 0, 97], 0);
        var cursor = new BlockIterator(InternalKeyComparer.Bytewise);
        cursor.Reset(BlockReader.Open(bytes, FileName, 87));
        AssertCorrupt(() => cursor.Seek(Key("a")), 87);
        AssertCorrupt(cursor.SeekToLast, 87);
    }

    [Theory]
    [InlineData("", 1)]
    [InlineData("surrogate", 1)]
    [InlineData("é", 128)]
    public void Builder_rejects_invalid_persisted_identity_names(string name, int repeat = 1)
    {
        name = name == "surrogate" ? new string((char)0xD800, 1) : string.Concat(Enumerable.Repeat(name, repeat));
        using IRandomAccessFile file = File([]);
        Assert.Throws<ArgumentException>(() => new TableBuilder(file, FileName, Options() with
        {
            Comparer = new InternalKeyComparer(new UnchangedComparer(name))
        }));
        Assert.Throws<ArgumentException>(() => new TableBuilder(file, FileName, Options(prefix: new Prefix(name))));
        Assert.Equal(0, file.Length);
    }

    [Fact]
    public void Non_io_finish_failure_faults_the_builder_without_appending_on_retry()
    {
        using IRandomAccessFile file = File([]);
        var comparer = new FailingSuccessorComparer();
        using var builder = new TableBuilder(file, FileName, Options() with { Comparer = new InternalKeyComparer(comparer) });
        builder.Add(Key("a"), [1]);
        Assert.Throws<InvalidOperationException>(() => builder.Finish());
        Assert.True(file.Length > 0);
        long length = file.Length;
        Assert.True(builder.IsFaulted);
        Assert.Throws<InvalidOperationException>(() => builder.Finish());
        Assert.Throws<InvalidOperationException>(() => builder.Add(Key("b"), []));
        Assert.Equal(length, file.Length);
    }

    private sealed class FailingSuccessorComparer : IKeyComparer
    {
        public string Name => "failing-successor";
        public int Compare(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right) => left.SequenceCompareTo(right);
        public void FindShortestSeparator(ReadOnlySpan<byte> start, ReadOnlySpan<byte> limit, System.Buffers.IBufferWriter<byte> destination) =>
            throw new InvalidOperationException("Unexpected separator request.");
        public void FindShortSuccessor(ReadOnlySpan<byte> key, System.Buffers.IBufferWriter<byte> destination) =>
            throw new InvalidOperationException("Successor calculation failed.");
    }
}
