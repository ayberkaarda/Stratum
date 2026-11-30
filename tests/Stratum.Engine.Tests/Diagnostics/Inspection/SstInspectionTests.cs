using System.Text;
using Stratum.Engine.Diagnostics.Inspection;
using Stratum.Engine.IO;
using Stratum.Engine.Primitives;
using Stratum.Engine.SSTable;
using Stratum.Engine.SSTable.Filters;
using Stratum.Engine.Tests.SSTable;
using static Stratum.Engine.Tests.Diagnostics.Inspection.InspectionTestKit;

namespace Stratum.Engine.Tests.Diagnostics.Inspection;

public sealed class SstInspectionTests
{
    private static byte[] TwoEntries(int bits = 10, IPrefixExtractor? prefix = null) => TableTestSupport.Build(
        [
            new(TableTestSupport.Key("apple", 1), "red"u8.ToArray()),
            new(TableTestSupport.Key("apricot", 2), "amber"u8.ToArray()),
        ],
        TableTestSupport.Options(4096, BlockCompression.None, bits, prefix));

    [Fact]
    public async Task Golden_two_entry_table_is_described_exactly()
    {
        byte[] table = TwoEntries();
        await using TableInspection inspection = await OpenAsync(table);

        SstFooter footer = inspection.Footer;
        Assert.Equal(1u, footer.FormatVersion);
        Assert.Equal(0x5453535441525453UL, footer.Magic);
        TableFooter expected = WithReader(table, reader => reader.Footer);
        Assert.Equal(new BlockHandle(expected.Index.Offset, expected.Index.Size), footer.Index);
        Assert.Equal(new BlockHandle(expected.Metaindex.Offset, expected.Metaindex.Size), footer.Metaindex);

        SstProperties properties = inspection.Properties;
        Assert.Equal(2UL, properties.Entries);
        Assert.Equal(0UL, properties.Tombstones);
        Assert.Equal(TableTestSupport.Key("apple", 1), properties.SmallestInternalKey.ToArray());
        Assert.Equal(TableTestSupport.Key("apricot", 2), properties.LargestInternalKey.ToArray());
        Assert.Equal(1UL, properties.SmallestSequence);
        Assert.Equal(2UL, properties.LargestSequence);
        Assert.Equal(28UL, properties.RawKeyBytes);
        Assert.Equal(8UL, properties.RawValueBytes);
        Assert.Equal(BytewiseKeyComparer.Instance.Name, properties.ComparerName);
        Assert.Equal("none", properties.CompressorName);
        Assert.Null(properties.PrefixExtractorName);
        Assert.Equal(TableTestSupport.Time, properties.CreatedAt);
        Assert.Equal(1UL, properties.DataBlocks);
        Assert.Equal(10, properties.FilterBitsPerKey);
        Assert.Equal(13, properties.RawProperties.Count);
        Assert.Equal("none"u8.ToArray(), properties.RawProperties["stratum.compressor"].ToArray());

        IndexEntry index = Assert.Single(inspection.Index);
        Assert.Equal(new BlockHandle(0, 48), index.Block);
        Assert.True(InternalKey.TryParse(index.Separator.Span, out _, out _, out _) == InternalKeyStatus.Valid);

        BlockKind[] kinds = [BlockKind.Data, BlockKind.KeyFilter, BlockKind.Properties, BlockKind.Metaindex, BlockKind.Index];
        Assert.Equal(kinds.Length, inspection.Blocks.Count);
        ulong offset = 0;
        for (int i = 0; i < kinds.Length; i++)
        {
            BlockDescription block = inspection.Blocks[i];
            Assert.Equal(kinds[i], block.Kind);
            Assert.Equal(offset, block.Handle.Offset);
            Assert.Equal(BlockCompression.None, block.Compression);
            Assert.Equal(ChecksumStatus.Valid, block.Checksum);
            Assert.Equal((long)block.Handle.Size, block.StoredBytes);
            Assert.Equal(block.StoredBytes, block.UncompressedBytes);
            Assert.Equal(1.0, block.CompressionRatio);
            offset += block.Handle.Size + 5;
        }

        Assert.Equal((ulong)table.Length - 52, offset);
        Assert.Equal(48, inspection.Blocks[0].StoredBytes);
        Assert.Equal(9, inspection.Blocks[1].StoredBytes);
        Assert.Equal(new BloomDescription(64, 7, 0, 0, null), inspection.Bloom);
    }

    [Theory]
    [InlineData(BlockCompression.None, 10, false)]
    [InlineData(BlockCompression.None, 0, true)]
    [InlineData(BlockCompression.Deflate, 10, true)]
    [InlineData(BlockCompression.Deflate, 0, false)]
    [InlineData(BlockCompression.Zstd, 10, false)]
    [InlineData(BlockCompression.Zstd, 12, true)]
    public async Task Tables_with_each_codec_and_filter_combination_are_inspected_and_verify_clean(
        BlockCompression compression, int bits, bool withPrefix)
    {
        IPrefixExtractor? prefix = withPrefix ? new TableTestSupport.Prefix() : null;
        List<KeyValuePair<byte[], byte[]>> model = Entries(1500);
        byte[] table = TableTestSupport.Build(model, TableTestSupport.Options(2048, compression, bits, prefix));
        await using TableInspection inspection = await OpenAsync(table, new InspectionOptions { PrefixExtractor = prefix });

        List<BlockDescription> data = OfKind(inspection, BlockKind.Data);
        Assert.True(data.Count > 3);
        Assert.Equal((ulong)data.Count, inspection.Properties.DataBlocks);
        Assert.Equal(data.Count, inspection.Index.Count);
        Assert.Equal(compression == BlockCompression.None ? "none" : compression == BlockCompression.Deflate ? "deflate" : "zstd",
            inspection.Properties.CompressorName);
        foreach (BlockDescription block in data)
        {
            Assert.Equal(compression, block.Compression);
            Assert.Equal(ChecksumStatus.Valid, block.Checksum);
            if (compression == BlockCompression.None)
            {
                Assert.Equal(1.0, block.CompressionRatio);
            }
            else
            {
                Assert.True(block.UncompressedBytes > block.StoredBytes);
                Assert.True(block.CompressionRatio > 1.0);
            }
        }

        for (int i = 1; i < inspection.Blocks.Count; i++)
        {
            Assert.True(inspection.Blocks[i - 1].Handle.Offset < inspection.Blocks[i].Handle.Offset);
        }

        Assert.Equal(bits > 0 ? 1 : 0, OfKind(inspection, BlockKind.KeyFilter).Count);
        Assert.Equal(withPrefix ? 1 : 0, OfKind(inspection, BlockKind.PrefixFilter).Count);
        BloomDescription bloom = inspection.Bloom;
        Assert.Equal(bits > 0 ? BloomFilterPolicy.GetBitArrayBytes(1500, bits) * 8 : 0, bloom.KeyBits);
        Assert.Equal(bits > 0 ? BloomFilterPolicy.GetProbeCount(bits) : 0, bloom.KeyProbes);
        Assert.Equal(withPrefix ? BloomFilterPolicy.GetBitArrayBytes(1, 10) * 8 : 0, bloom.PrefixBits);
        Assert.Equal(withPrefix ? BloomFilterPolicy.GetProbeCount(10) : 0, bloom.PrefixProbes);
        Assert.Equal(withPrefix ? "fixed-three" : null, bloom.PrefixExtractorName);

        int position = 0;
        for (int i = 0; i < data.Count; i++)
        {
            foreach (InspectedEntry entry in await ReadAllAsync(inspection, data[i].Handle))
            {
                byte[] user = InternalKey.Parse(model[position].Key, out ulong sequence, out EntryType type).ToArray();
                Assert.Equal(user, entry.Key.ToArray());
                Assert.Equal(sequence, entry.Sequence);
                Assert.Equal(type, entry.Type);
                Assert.Equal(model[position].Value, entry.Value.ToArray());
                Assert.Equal(bits > 0 ? true : null, inspection.KeyFilterMayContain(entry.Key.Span));
                Assert.Equal(withPrefix ? true : null, inspection.PrefixFilterMayContain(entry.Key.Span[..3]));
                position++;
            }
        }

        Assert.Equal(model.Count, position);
        VerifyReport report = await inspection.VerifyAsync(Ct);
        Assert.Empty(report.Findings);
        Assert.True(report.Complete);
        Assert.True(report.IsValid);
        Assert.Equal(1, report.FilesChecked);
        Assert.Equal(table.Length, report.BytesChecked);
        Assert.Equal(0, report.DiscardedWalBytes);
    }

    [Fact]
    public async Task Entry_browser_decodes_index_metaindex_and_properties_blocks()
    {
        byte[] table = Build(400, target: 1024, prefix: new TableTestSupport.Prefix());
        await using TableInspection inspection = await OpenAsync(table);

        List<InspectedEntry> index = await ReadAllAsync(inspection, Single(inspection, BlockKind.Index).Handle);
        Assert.Equal(inspection.Index.Count, index.Count);
        for (int i = 0; i < index.Count; i++)
        {
            byte[] user = InternalKey.Parse(inspection.Index[i].Separator.Span, out ulong sequence, out EntryType type).ToArray();
            Assert.Equal(user, index[i].Key.ToArray());
            Assert.Equal(sequence, index[i].Sequence);
            Assert.Equal(type, index[i].Type);
            TableBlockHandle handle = TableTestSupport.Handle(index[i].Value.Span);
            Assert.Equal(inspection.Index[i].Block, new BlockHandle(handle.Offset, handle.Size));
        }

        List<InspectedEntry> meta = await ReadAllAsync(inspection, Single(inspection, BlockKind.Metaindex).Handle);
        string[] names = ["filter.key.xxh3", "filter.prefix.xxh3", "properties"];
        Assert.Equal(names, meta.ConvertAll(entry => Encoding.ASCII.GetString(entry.Key.Span)));
        Assert.All(meta, entry => Assert.Equal((0UL, EntryType.Put), (entry.Sequence, entry.Type)));
        TableBlockHandle properties = TableTestSupport.Handle(meta[2].Value.Span);
        Assert.Equal(Single(inspection, BlockKind.Properties).Handle, new BlockHandle(properties.Offset, properties.Size));

        List<InspectedEntry> raw = await ReadAllAsync(inspection, Single(inspection, BlockKind.Properties).Handle);
        Assert.Equal(inspection.Properties.RawProperties.Count, raw.Count);
        foreach (InspectedEntry entry in raw)
        {
            string name = Encoding.ASCII.GetString(entry.Key.Span);
            Assert.Equal(inspection.Properties.RawProperties[name].ToArray(), entry.Value.ToArray());
            Assert.Equal(0UL, entry.Sequence);
        }

        Assert.Equal("fixed-three"u8.ToArray(), inspection.Properties.RawProperties["stratum.prefix.extractor"].ToArray());
        Assert.Equal(new BloomDescription(inspection.Bloom.KeyBits, inspection.Bloom.KeyProbes,
            inspection.Bloom.PrefixBits, inspection.Bloom.PrefixProbes, "fixed-three"), inspection.Bloom);
        Assert.True(inspection.Bloom.PrefixBits >= 64);
        Assert.Equal(true, inspection.PrefixFilterMayContain("key"u8));
    }

    [Fact]
    public async Task Entry_browser_rejects_filter_unknown_and_null_handles()
    {
        await using TableInspection inspection = await OpenAsync(Build(50, prefix: new TableTestSupport.Prefix()));
        Assert.Throws<ArgumentException>(() => inspection.ReadBlockAsync(Single(inspection, BlockKind.KeyFilter).Handle, Ct));
        Assert.Throws<ArgumentException>(() => inspection.ReadBlockAsync(Single(inspection, BlockKind.PrefixFilter).Handle, Ct));
        BlockHandle data = inspection.Blocks[0].Handle;
        Assert.Throws<ArgumentException>(() => inspection.ReadBlockAsync(data with { Size = data.Size + 1 }, Ct));
        Assert.Throws<ArgumentException>(() => inspection.ReadBlockAsync(data with { Offset = 1 }, Ct));
        Assert.Throws<ArgumentNullException>(() => inspection.ReadBlockAsync(null!, Ct));
        Assert.Throws<ArgumentException>(() => inspection.ReadBlockPage(Single(inspection, BlockKind.KeyFilter).Handle, 0, 1));
    }

    [Fact]
    public async Task Paged_reads_are_bounded_and_concatenate_to_the_full_block()
    {
        await using TableInspection inspection = await OpenAsync(Build(300, target: 8192));
        BlockHandle handle = inspection.Blocks[0].Handle;
        List<InspectedEntry> all = await ReadAllAsync(inspection, handle);
        Assert.True(all.Count > 20);

        var paged = new List<InspectedEntry>();
        for (int start = 0; ; start += 7)
        {
            IReadOnlyList<InspectedEntry> page = inspection.ReadBlockPage(handle, start, 7);
            Assert.True(page.Count <= 7);
            paged.AddRange(page);
            if (page.Count < 7)
            {
                break;
            }
        }

        Assert.Equal(all.Count, paged.Count);
        for (int i = 0; i < all.Count; i++)
        {
            Assert.Equal(all[i].Key.ToArray(), paged[i].Key.ToArray());
            Assert.Equal(all[i].Value.ToArray(), paged[i].Value.ToArray());
            Assert.Equal(all[i].Sequence, paged[i].Sequence);
        }

        Assert.Empty(inspection.ReadBlockPage(handle, all.Count, 1));
        Assert.Empty(inspection.ReadBlockPage(handle, int.MaxValue, TableInspection.MaxPageSize));
        Assert.Equal(all.Count, inspection.ReadBlockPage(handle, 0, TableInspection.MaxPageSize).Count);
        Assert.Single(inspection.ReadBlockPage(handle, all.Count - 1, 5));
        Assert.Throws<ArgumentOutOfRangeException>(() => inspection.ReadBlockPage(handle, -1, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => inspection.ReadBlockPage(handle, 0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => inspection.ReadBlockPage(handle, 0, TableInspection.MaxPageSize + 1));
    }

    [Fact]
    public async Task Enumeration_is_lazy_owned_cancellable_and_restartable()
    {
        await using TableInspection inspection = await OpenAsync(Build(100));
        BlockHandle handle = inspection.Blocks[0].Handle;
        IAsyncEnumerable<InspectedEntry> sequence = inspection.ReadBlockAsync(handle, Ct);

        await using (IAsyncEnumerator<InspectedEntry> enumerator = sequence.GetAsyncEnumerator(Ct))
        {
            Assert.Throws<InvalidOperationException>(() => enumerator.Current);
            Assert.True(await enumerator.MoveNextAsync());
            InspectedEntry first = enumerator.Current;
            Assert.True(await enumerator.MoveNextAsync());
            Assert.NotEqual(first.Key.ToArray(), enumerator.Current.Key.ToArray());
            Assert.Equal("key-000000"u8.ToArray(), first.Key.ToArray());
        }

        int count = 0;
        await foreach (InspectedEntry entry in sequence)
        {
            count++;
            if (count == 3)
            {
                break;
            }
        }

        Assert.Equal(3, count);
        Assert.Equal(inspection.ReadBlockPage(handle, 0, TableInspection.MaxPageSize).Count, (await ReadAllAsync(inspection, handle)).Count);

        using var cancel = new CancellationTokenSource();
        await using IAsyncEnumerator<InspectedEntry> canceled = inspection.ReadBlockAsync(handle, cancel.Token).GetAsyncEnumerator(Ct);
        Assert.True(await canceled.MoveNextAsync());
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await canceled.MoveNextAsync());

        using var late = new CancellationTokenSource();
        await using IAsyncEnumerator<InspectedEntry> second = sequence.GetAsyncEnumerator(late.Token);
        Assert.True(await second.MoveNextAsync());
        await late.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await second.MoveNextAsync());

        await using IAsyncEnumerator<InspectedEntry> finished = inspection.ReadBlockAsync(
            Single(inspection, BlockKind.Metaindex).Handle, Ct).GetAsyncEnumerator(Ct);
        while (await finished.MoveNextAsync())
        {
        }

        Assert.False(await finished.MoveNextAsync());
    }

    [Fact]
    public async Task Open_errors_are_typed_and_close_the_file()
    {
        byte[] table = TwoEntries();
        byte[] magic = (byte[])table.Clone();
        magic[^1] ^= 0xFF;
        InMemoryFileSystem fs = Store(magic);
        StratumCorruptionException error = await Assert.ThrowsAsync<StratumCorruptionException>(
            async () => await StratumInspection.OpenSstAsync(TablePath, null, fs, Ct));
        Assert.StartsWith("Not a Stratum table", error.Message, StringComparison.Ordinal);
        Assert.Equal(TableTestSupport.FileName, error.FileName);
        Assert.Equal(magic.Length - 8, error.Offset);
        fs.DeleteFile(TablePath);
        fs.SyncDirectory(Folder);
        Assert.Equal(0, fs.NodeCount);

        byte[] version = (byte[])table.Clone();
        version[^12] = 2;
        error = await Assert.ThrowsAsync<StratumCorruptionException>(async () => await OpenAsync(version));
        Assert.StartsWith("Unsupported table format version", error.Message, StringComparison.Ordinal);
        Assert.Equal(version.Length - 12, error.Offset);

        await Assert.ThrowsAsync<StratumCorruptionException>(async () => await OpenAsync(table[..30]));

        StratumException identity = await Assert.ThrowsAsync<StratumException>(async () => await OpenAsync(table,
            new InspectionOptions { Comparer = new TableTestSupport.UnchangedComparer() }));
        Assert.Equal(StratumErrorCode.IdentityMismatch, identity.Code);

        byte[] prefixed = TwoEntries(prefix: new TableTestSupport.Prefix());
        identity = await Assert.ThrowsAsync<StratumException>(async () => await OpenAsync(prefixed,
            new InspectionOptions { PrefixExtractor = new TableTestSupport.Prefix("other") }));
        Assert.Equal(StratumErrorCode.IdentityMismatch, identity.Code);

        await Assert.ThrowsAnyAsync<IOException>(async () =>
            await StratumInspection.OpenSstAsync(Path.Combine(Folder, "missing.sst"), null, Store(table), Ct));
        await Assert.ThrowsAsync<ArgumentException>(async () => await StratumInspection.OpenSstAsync("", null, Store(table), Ct));
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await StratumInspection.OpenSstAsync(TablePath, null, null!, Ct));
        await Assert.ThrowsAsync<ArgumentNullException>(async () =>
            await OpenAsync(table, new InspectionOptions { Comparer = null! }));
        using var canceled = new CancellationTokenSource();
        await canceled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await StratumInspection.OpenSstAsync(TablePath, null, Store(table), canceled.Token));
    }

    [Fact]
    public async Task Prefix_table_opened_without_extractor_still_describes_its_prefix_filter()
    {
        byte[] table = TwoEntries(bits: 0, prefix: new TableTestSupport.Prefix());
        await using TableInspection inspection = await OpenAsync(table);
        Assert.Equal(0, inspection.Bloom.KeyBits);
        Assert.Equal(64, inspection.Bloom.PrefixBits);
        Assert.Equal("fixed-three", inspection.Bloom.PrefixExtractorName);
        Assert.Null(inspection.KeyFilterMayContain("apple"u8));
        Assert.Equal(true, inspection.PrefixFilterMayContain("app"u8));
        Assert.Equal(true, inspection.PrefixFilterMayContain("apr"u8));
        Assert.Null(inspection.Reader.PrefixFilter);
        Assert.Empty((await inspection.VerifyAsync(Ct)).Findings);
    }

    [Fact]
    public async Task File_number_comes_from_a_recognized_table_name()
    {
        byte[] table = TwoEntries();
        string other = Path.Combine(Folder, "copy.bin");
        await using SstInspection unnamed = await StratumInspection.OpenSstAsync(other, null, Store(table, other), Ct);
        Assert.Equal(0UL, ((TableInspection)unnamed).Reader.FileNumber);
        Assert.Equal("copy.bin", ((TableInspection)unnamed).Reader.FileName);
        await using TableInspection named = await OpenAsync(table);
        Assert.Equal(7UL, named.Reader.FileNumber);
    }

    [Fact]
    public async Task Inspection_is_read_only_and_shares_the_file_with_a_writer()
    {
        byte[] table = Build(600, BlockCompression.Zstd, target: 1024);
        InMemoryFileSystem fs = Store(table);
        using IRandomAccessFile writer = fs.OpenFile(TablePath, writable: true);
        await using (SstInspection inspection = await StratumInspection.OpenSstAsync(TablePath, null, fs, Ct))
        {
            await using SstInspection second = await StratumInspection.OpenSstAsync(TablePath, null, fs, Ct);
            foreach (BlockDescription block in inspection.Blocks)
            {
                if (block.Kind is not (BlockKind.KeyFilter or BlockKind.PrefixFilter))
                {
                    Assert.NotEmpty(await ReadAllAsync(inspection, block.Handle));
                }
            }

            Assert.True((await inspection.VerifyAsync(Ct)).IsValid);
            Assert.Equal(inspection.Blocks.Count, second.Blocks.Count);
        }

        Assert.Equal(table, ReadAll(fs));
        Assert.Equal(table.Length, writer.Length);
        fs.ClearBoundaries();
        await using (SstInspection inspection = await StratumInspection.OpenSstAsync(TablePath, null, fs, Ct))
        {
            await inspection.VerifyAsync(Ct);
        }

        Assert.DoesNotContain(fs.Boundaries, boundary =>
            boundary.Operation is FileSystemOperation.Write or FileSystemOperation.Flush or FileSystemOperation.Truncate);
    }

    [Fact]
    public async Task Disposed_inspection_rejects_every_member()
    {
        byte[] table = Build(40);
        TableInspection inspection = await OpenAsync(table);
        BlockHandle handle = inspection.Blocks[0].Handle;
        IAsyncEnumerator<InspectedEntry> pending = inspection.ReadBlockAsync(handle, Ct).GetAsyncEnumerator(Ct);
        IAsyncEnumerator<InspectedEntry> open = inspection.ReadBlockAsync(handle, Ct).GetAsyncEnumerator(Ct);
        Assert.True(await open.MoveNextAsync());
        await inspection.DisposeAsync();
        await inspection.DisposeAsync();

        Assert.Throws<ObjectDisposedException>(() => inspection.Footer);
        Assert.Throws<ObjectDisposedException>(() => inspection.Properties);
        Assert.Throws<ObjectDisposedException>(() => inspection.Index);
        Assert.Throws<ObjectDisposedException>(() => inspection.Blocks);
        Assert.Throws<ObjectDisposedException>(() => inspection.Bloom);
        Assert.Throws<ObjectDisposedException>(() => inspection.ReadBlockAsync(handle, Ct));
        Assert.Throws<ObjectDisposedException>(() => inspection.ReadBlockPage(handle, 0, 1));
        Assert.Throws<ObjectDisposedException>(() => inspection.KeyFilterMayContain("a"u8));
        Assert.Throws<ObjectDisposedException>(() => inspection.PrefixFilterMayContain("a"u8));
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await inspection.VerifyAsync(Ct));
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await pending.MoveNextAsync());
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await open.MoveNextAsync());
        await pending.DisposeAsync();
        await open.DisposeAsync();
    }

    [Fact]
    public void Compression_ratio_is_zero_for_an_empty_block()
    {
        var handle = new BlockHandle(0, 0);
        Assert.Equal(0, new BlockDescription(handle, BlockKind.Data, BlockCompression.None, 0, 10, ChecksumStatus.NotChecked).CompressionRatio);
        Assert.Equal(2.5, new BlockDescription(handle, BlockKind.Data, BlockCompression.Zstd, 4, 10, ChecksumStatus.Valid).CompressionRatio);
        Assert.Equal(BytewiseKeyComparer.Instance, new InspectionOptions().Comparer);
        Assert.Null(new InspectionOptions().PrefixExtractor);
    }

    [Fact]
    public async Task Physical_file_is_inspected_while_a_writer_holds_it_open()
    {
        byte[] table = Build(800, BlockCompression.Deflate, target: 2048, prefix: new TableTestSupport.Prefix());
        string directory = Path.Combine(Path.GetTempPath(), "stratum-inspection-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string path = Path.Combine(directory, "000042.sst");
            await File.WriteAllBytesAsync(path, table, Ct);
            using (var writer = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
            {
                await using SstInspection inspection = await StratumInspection.OpenSstAsync(path,
                    new InspectionOptions { PrefixExtractor = new TableTestSupport.Prefix() }, Ct);
                Assert.Equal(42UL, ((TableInspection)inspection).Reader.FileNumber);
                Assert.Equal(800UL, inspection.Properties.Entries);
                Assert.All(inspection.Blocks, block => Assert.Equal(ChecksumStatus.Valid, block.Checksum));
                Assert.Contains(inspection.Blocks, block => block.Compression == BlockCompression.Deflate);
                Assert.NotEmpty(await ReadAllAsync(inspection, inspection.Index[0].Block));
                VerifyReport report = await inspection.VerifyAsync(Ct);
                Assert.True(report.IsValid);
                Assert.Empty(report.Findings);
                Assert.Equal(table.Length, writer.Length);
            }

            Assert.Equal(table, await File.ReadAllBytesAsync(path, Ct));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
