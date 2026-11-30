using System.Buffers;
using Stratum.Engine.SSTable;
using static Stratum.Engine.Tests.SSTable.TableTestSupport;

namespace Stratum.Engine.Tests.SSTable;

public sealed class TableValidationRegressionTests
{
    [Theory]
    [InlineData(0, 1)]
    [InlineData(0, 2)]
    [InlineData(1, 2)]
    [InlineData(0, 3)]
    [InlineData(1, 3)]
    [InlineData(2, 3)]
    [InlineData(0, 4)]
    [InlineData(1, 4)]
    [InlineData(2, 4)]
    public void Metadata_handles_cannot_alias_each_other_or_footer_blocks(int source, int target)
    {
        byte[] original = Build([new(Key("apple"), [1])], Options(prefix: new Prefix()));
        using TableReader intact = Open(original);
        TableBlockHandle[] handles = [intact.KeyFilterHandle!.Value, intact.PrefixFilterHandle!.Value, intact.PropertiesHandle, intact.Footer.Metaindex, intact.Footer.Index];
        handles[source] = handles[target];
        var meta = new BlockBuilder(1);
        AddHandle(meta, TableFormat.KeyFilterName, handles[0]);
        AddHandle(meta, TableFormat.PrefixFilterName, handles[1]);
        AddHandle(meta, TableFormat.PropertiesName, handles[2]);
        if (target == 3)
        {
            handles[source] = new((ulong)(original.Length - 52), (ulong)meta.Finish().Length);
            meta = new BlockBuilder(1);
            AddHandle(meta, TableFormat.KeyFilterName, handles[0]);
            AddHandle(meta, TableFormat.PrefixFilterName, handles[1]);
            AddHandle(meta, TableFormat.PropertiesName, handles[2]);
        }
        byte[] bytes = AppendReplacement(original, meta.Finish(), true, out TableBlockHandle replacement);
        var cursor = new BlockIterator(null);
        cursor.Reset(BlockReader.Open(bytes.AsMemory((int)replacement.Offset, (int)replacement.Size), FileName, (long)replacement.Offset));
        int duplicateEntry = target < 3 ? target : source;
        cursor.SeekToFirst();
        for (int i = 0; i < duplicateEntry; i++)
        {
            cursor.Next();
        }
        AssertCorrupt(() => Open(bytes), (long)replacement.Offset + cursor.ValueOffset);
    }

    [Fact]
    public void Metaindex_cannot_reference_itself()
    {
        byte[] original = Build([new(Key("apple"), [1])]);
        using TableReader intact = Open(original);
        // All handles here fit in two offset bytes and one size byte.
        var self = new TableBlockHandle((ulong)(original.Length - 52), 1);
        var meta = new BlockBuilder(1);
        AddHandle(meta, TableFormat.KeyFilterName, self);
        AddHandle(meta, TableFormat.PropertiesName, intact.PropertiesHandle);
        self = self with { Size = (ulong)meta.Finish().Length };
        meta = new BlockBuilder(1);
        AddHandle(meta, TableFormat.KeyFilterName, self);
        AddHandle(meta, TableFormat.PropertiesName, intact.PropertiesHandle);
        byte[] bytes = AppendReplacement(original, meta.Finish(), true, out TableBlockHandle replacement);
        Assert.Equal(self, replacement);
        var cursor = new BlockIterator(null);
        cursor.Reset(BlockReader.Open(meta.Finish().ToArray(), FileName, (long)self.Offset));
        cursor.SeekToFirst();
        AssertCorrupt(() => Open(bytes), (long)self.Offset + cursor.ValueOffset);
    }

    [Fact]
    public void Footer_index_and_metaindex_cannot_alias()
    {
        byte[] bytes = Build([new(Key("apple"), [1])]);
        using TableReader intact = Open(bytes);
        new TableFooter(intact.Footer.Index, intact.Footer.Index).Encode(bytes.AsSpan(bytes.Length - 52));
        AssertCorrupt(() => Open(bytes), (long)intact.Footer.Index.Offset);
    }

    [Fact]
    public void Duplicate_properties_are_typed_even_when_decoded_as_validated()
    {
        byte[] original = Build([new(Key("apple"), [1])]);
        using TableReader intact = Open(original);
        var properties = new BlockBuilder(1);
        properties.Add("stratum.comparer"u8, "one"u8);
        properties.Add("stratum.comparer"u8, "two"u8);
        byte[] contents = properties.Finish().ToArray();
        var block = BlockReader.Open(contents, FileName, 123);
        StratumCorruptionException error = Assert.Throws<StratumCorruptionException>(() => TableProperties.DecodeValidated(block));
        Assert.Equal(FileName, error.FileName);
        Assert.Equal(123, error.Offset);
        Assert.Contains("Duplicate property stratum.comparer", error.Message, StringComparison.Ordinal);

        var writer = new ArrayBufferWriter<byte>();
        writer.Write(original.AsSpan(0, original.Length - 52));
        TableBlockHandle propertyHandle = AppendBlock(writer, contents);
        var meta = new BlockBuilder(1);
        AddHandle(meta, TableFormat.PropertiesName, propertyHandle);
        TableBlockHandle metaHandle = AppendBlock(writer, meta.Finish());
        AppendFooter(writer, new(metaHandle, intact.Footer.Index));
        AssertCorrupt(() => Open(writer.WrittenSpan.ToArray()), (long)propertyHandle.Offset);
    }

    [Fact]
    public void Index_order_is_validated_with_internal_key_comparer()
    {
        byte[] original = Build([new(Key("apple"), [1]), new(Key("pear"), [2])], Options(1));
        using TableReader intact = Open(original);
        BlockIterator cursor = intact.CreateIndexIterator();
        cursor.SeekToFirst();
        byte[] firstKey = cursor.Key.ToArray(), firstValue = cursor.Value.ToArray();
        cursor.Next();
        var index = new BlockBuilder(1);
        index.Add(cursor.Key, cursor.Value);
        index.Add(firstKey, firstValue);
        byte[] bytes = AppendReplacement(original, index.Finish(), false, out TableBlockHandle replacement);
        AssertCorrupt(() => Open(bytes), (long)replacement.Offset);
    }

    [Fact]
    public void Validated_internal_key_state_is_local_to_the_reader_copy()
    {
        var builder = new BlockBuilder(1);
        builder.Add(Key("apple"), [1]);
        var raw = BlockReader.Open(builder.Finish().ToArray(), FileName, 0);
        raw.Validate(Stratum.Engine.Primitives.Comparers.InternalKeyComparer.Bytewise);
        BlockReader validated = raw.WithValidatedInternalKeys();
        Assert.False(raw.InternalKeysValidated);
        Assert.True(validated.InternalKeysValidated);
        var cursor = new BlockIterator(Stratum.Engine.Primitives.Comparers.InternalKeyComparer.Bytewise);
        cursor.Reset(validated);
        cursor.SeekToFirst();
        Assert.Equal(Key("apple"), cursor.Key.ToArray());
        cursor.Reset(raw);
        cursor.SeekToFirst();
        Assert.Equal(Key("apple"), cursor.Key.ToArray());
    }

    private static void AddHandle(BlockBuilder builder, ReadOnlySpan<byte> name, TableBlockHandle handle)
    {
        Span<byte> encoded = stackalloc byte[TableBlockHandle.MaxEncodedLength];
        builder.Add(name, encoded[..handle.Encode(encoded)]);
    }

    private static TableBlockHandle AppendBlock(ArrayBufferWriter<byte> writer, ReadOnlySpan<byte> contents)
    {
        var handle = new TableBlockHandle((ulong)writer.WrittenCount, (ulong)contents.Length);
        Span<byte> trailer = stackalloc byte[5];
        BlockTrailer.Write(trailer, contents, BlockCompression.None);
        writer.Write(contents);
        writer.Write(trailer);
        return handle;
    }

    private static void AppendFooter(ArrayBufferWriter<byte> writer, TableFooter footer)
    {
        footer.Encode(writer.GetSpan(52)[..52]);
        writer.Advance(52);
    }

    private static byte[] AppendReplacement(byte[] original, ReadOnlySpan<byte> contents, bool metaindex, out TableBlockHandle replacement)
    {
        using TableReader intact = Open(original);
        var writer = new ArrayBufferWriter<byte>();
        writer.Write(original.AsSpan(0, original.Length - 52));
        replacement = AppendBlock(writer, contents);
        AppendFooter(writer, metaindex ? new(replacement, intact.Footer.Index) : new(intact.Footer.Metaindex, replacement));
        return writer.WrittenSpan.ToArray();
    }
}
