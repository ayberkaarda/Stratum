using Stratum.Engine.Diagnostics.Inspection;
using Stratum.Engine.IO;
using Stratum.Engine.SSTable;
using Stratum.Engine.SSTable.Compression;
using Stratum.Engine.Tests.SSTable;
using static Stratum.Engine.Tests.Diagnostics.Inspection.InspectionTestKit;

namespace Stratum.Engine.Tests.Diagnostics.Inspection;

public sealed class SstVerificationTests
{
    private static async Task<VerifyReport> VerifyAsync(byte[] table, InspectionOptions? options = null)
    {
        await using TableInspection inspection = await OpenAsync(table, options);
        return await inspection.VerifyAsync(Ct);
    }

    private static InspectionFinding SingleFinding(VerifyReport report, string code)
    {
        Assert.True(report.Complete);
        Assert.False(report.IsValid);
        InspectionFinding finding = Assert.Single(report.Findings);
        Assert.Equal(code, finding.Code);
        Assert.Equal(FindingSeverity.Error, finding.Severity);
        Assert.Equal(TableTestSupport.FileName, finding.FileName);
        Assert.DoesNotContain("key-0", finding.Message, StringComparison.Ordinal);
        return finding;
    }

    private static TableBlockHandle DataHandle(byte[] table, int ordinal) => IndexEntries(table)[ordinal].Value;

    [Fact]
    public async Task Checksum_flip_in_a_data_block_is_reported_for_that_block_only()
    {
        byte[] table = Build(300, target: 1024);
        TableBlockHandle damaged = DataHandle(table, 1);
        table[(int)damaged.Offset + 3] ^= 0x40;

        await using TableInspection inspection = await OpenAsync(table);
        foreach (BlockDescription block in inspection.Blocks)
        {
            Assert.Equal(Internal(block.Handle) == damaged ? ChecksumStatus.Invalid : ChecksumStatus.Valid, block.Checksum);
        }

        StratumCorruptionException error = await Assert.ThrowsAsync<StratumCorruptionException>(
            async () => await ReadAllAsync(inspection, new BlockHandle(damaged.Offset, damaged.Size)));
        Assert.Equal((long)(damaged.Offset + damaged.Size), error.Offset);
        Assert.NotEmpty(await ReadAllAsync(inspection, inspection.Index[2].Block));

        InspectionFinding finding = SingleFinding(await inspection.VerifyAsync(Ct), TableVerifier.ChecksumMismatch);
        Assert.Equal((long)damaged.Offset, finding.Offset);
        Assert.Equal((long)damaged.Size + 5, finding.Length);
    }

    [Theory]
    [InlineData("stratum.entries", 0x01)]
    [InlineData("stratum.tombstones", 0x01)]
    [InlineData("stratum.raw.key.bytes", 0x01)]
    [InlineData("stratum.raw.value.bytes", 0x01)]
    [InlineData("stratum.data.blocks", 0x01)]
    [InlineData("stratum.smallest.seq", 0x02)]
    [InlineData("stratum.largest.seq", 0x02)]
    [InlineData("stratum.smallest.key", 0x03)]
    [InlineData("stratum.largest.key", 0x03)]
    public async Task Tampered_property_with_repaired_checksum_yields_one_mismatch(string name, int flip)
    {
        byte[] table = Build(200, target: 1024);
        TamperProperty(table, name, value => value[0] ^= (byte)flip);
        TableBlockHandle properties = WithReader(table, reader => reader.PropertiesHandle);

        InspectionFinding finding = SingleFinding(await VerifyAsync(table), TableVerifier.PropertiesMismatch);
        Assert.Equal((long)properties.Offset, finding.Offset);
    }

    [Fact]
    public async Task Missing_key_in_the_key_filter_is_a_false_negative()
    {
        byte[] table = Build(60, target: 8192);
        TableBlockHandle filter = WithReader(table, reader => reader.KeyFilterHandle!.Value);
        table.AsSpan((int)filter.Offset, (int)filter.Size - 1).Clear();
        TableTestSupport.RepairTrailer(table, filter);

        await using TableInspection inspection = await OpenAsync(table);
        Assert.Equal(false, inspection.KeyFilterMayContain("key-000001"u8));
        InspectionFinding finding = SingleFinding(await inspection.VerifyAsync(Ct), TableVerifier.KeyFilterFalseNegative);
        Assert.Equal((long)filter.Offset, finding.Offset);
        Assert.Contains("60 present entries", finding.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Missing_prefix_in_the_prefix_filter_is_reported_only_with_a_matching_extractor()
    {
        byte[] table = Build(60, target: 8192, bits: 0, prefix: new TableTestSupport.Prefix());
        TableBlockHandle filter = WithReader(table, reader => reader.PrefixFilterHandle!.Value);
        table.AsSpan((int)filter.Offset, (int)filter.Size - 1).Clear();
        TableTestSupport.RepairTrailer(table, filter);

        Assert.Empty((await VerifyAsync(table)).Findings);
        InspectionFinding finding = SingleFinding(
            await VerifyAsync(table, new InspectionOptions { PrefixExtractor = new TableTestSupport.Prefix() }),
            TableVerifier.PrefixFilterFalseNegative);
        Assert.Equal((long)filter.Offset, finding.Offset);
    }

    [Fact]
    public async Task Single_rejected_key_is_reported_in_the_singular()
    {
        List<KeyValuePair<byte[], byte[]>> entries = Entries(1);
        byte[] table = TableTestSupport.Build(entries);
        TableBlockHandle filter = WithReader(table, reader => reader.KeyFilterHandle!.Value);
        table.AsSpan((int)filter.Offset, (int)filter.Size - 1).Clear();
        TableTestSupport.RepairTrailer(table, filter);
        InspectionFinding finding = SingleFinding(await VerifyAsync(table), TableVerifier.KeyFilterFalseNegative);
        Assert.Contains("1 present entry ", finding.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Unknown_codec_in_a_data_block_trailer_is_described_and_reported()
    {
        byte[] table = Build(100, target: 8192);
        TableBlockHandle data = DataHandle(table, 0);
        table[(int)(data.Offset + data.Size)] = 9;

        await using TableInspection inspection = await OpenAsync(table);
        BlockDescription block = inspection.Blocks[0];
        Assert.Equal(BlockKind.Data, block.Kind);
        Assert.Equal(BlockCompression.None, block.Compression);
        Assert.Equal(ChecksumStatus.Invalid, block.Checksum);
        SingleFinding(await inspection.VerifyAsync(Ct), TableVerifier.UnknownCompression);
    }

    [Theory]
    [InlineData(BlockCompression.Deflate, false)]
    [InlineData(BlockCompression.Zstd, false)]
    [InlineData(BlockCompression.Deflate, true)]
    public async Task Undecodable_compressed_block_with_valid_checksum_is_a_decompression_failure(
        BlockCompression compression, bool breakPrefix)
    {
        byte[] table = Build(200, compression, target: 2048);
        TableBlockHandle data = DataHandle(table, 0);
        Span<byte> stored = table.AsSpan((int)data.Offset, (int)data.Size);
        if (breakPrefix)
        {
            stored[..5].Fill(0xFF);
        }
        else
        {
            stored[4..].Fill(0x5A);
        }

        BlockTrailer.Write(table.AsSpan((int)(data.Offset + data.Size), 5), stored, compression);
        await using TableInspection inspection = await OpenAsync(table);
        Assert.Equal(ChecksumStatus.Valid, inspection.Blocks[0].Checksum);
        Assert.Equal(compression, inspection.Blocks[0].Compression);
        if (breakPrefix)
        {
            Assert.Equal(0, inspection.Blocks[0].UncompressedBytes);
        }

        StratumCorruptionException error = await Assert.ThrowsAsync<StratumCorruptionException>(
            async () => await ReadAllAsync(inspection, inspection.Blocks[0].Handle));
        BlockDecodeException decode = Assert.IsType<BlockDecodeException>(error.InnerException);
        if (breakPrefix)
        {
            Assert.Equal(BlockDecodeStatus.MalformedSizePrefix, decode.Status);
        }
        else
        {
            Assert.NotEqual(BlockDecodeStatus.Success, decode.Status);
        }

        SingleFinding(await inspection.VerifyAsync(Ct), TableVerifier.DecompressionFailed);
    }

    [Fact]
    public async Task Broken_restart_array_with_valid_checksum_is_a_structure_finding()
    {
        byte[] table = Build(100, target: 8192);
        TableBlockHandle data = DataHandle(table, 0);
        table[(int)(data.Offset + data.Size) - 4] = 0xEE;
        TableTestSupport.RepairTrailer(table, data);
        SingleFinding(await VerifyAsync(table), TableVerifier.StructureInvalid);
    }

    [Fact]
    public async Task Separator_before_the_last_key_of_its_block_is_reported()
    {
        byte[] table = Build(200, target: 1024);
        List<KeyValuePair<byte[], TableBlockHandle>> index = IndexEntries(table);
        index[0] = new(TableTestSupport.Key("key-000000", 1), index[0].Value);
        InspectionFinding finding = SingleFinding(await VerifyAsync(ReplaceIndex(table, index)), TableVerifier.SeparatorOutOfRange);
        Assert.Contains("Separator 0 is before", finding.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Separator_not_before_the_next_block_is_reported()
    {
        byte[] table = Build(200, target: 1024);
        List<KeyValuePair<byte[], TableBlockHandle>> index = IndexEntries(table);
        byte[] first = WithReader(table, reader =>
        {
            BlockBuffer buffer = reader.ReadBlock(index[1].Value, isDataBlock: true, fillCache: false);
            try
            {
                var iterator = new BlockIterator(reader.Comparer);
                iterator.Reset(BlockReader.Open(buffer.Memory, TableTestSupport.FileName, (long)index[1].Value.Offset));
                iterator.SeekToFirst();
                return iterator.Key.ToArray();
            }
            finally
            {
                buffer.Release();
            }
        });
        index[0] = new(first, index[0].Value);
        InspectionFinding finding = SingleFinding(await VerifyAsync(ReplaceIndex(table, index)), TableVerifier.SeparatorOutOfRange);
        Assert.Contains("is not before the first key of data block 1", finding.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Data_blocks_out_of_global_order_are_reported()
    {
        byte[] table = Build(200, target: 1024);
        List<KeyValuePair<byte[], TableBlockHandle>> index = IndexEntries(table);
        (index[0], index[1]) = (new(index[0].Key, index[1].Value), new(index[1].Key, index[0].Value));
        VerifyReport report = await VerifyAsync(ReplaceIndex(table, index));
        Assert.False(report.IsValid);
        Assert.Contains(report.Findings, finding => finding.Code == TableVerifier.KeyOrderViolation);
        Assert.Contains(report.Findings, finding => finding.Code == TableVerifier.SeparatorOutOfRange);
    }

    [Fact]
    public async Task Modifications_after_open_are_reported_without_throwing()
    {
        byte[] table = Build(150, target: 2048);
        InMemoryFileSystem fs = Store(table);
        await using SstInspection inspection = await StratumInspection.OpenSstAsync(TablePath, null, fs, Ct);
        using IRandomAccessFile writer = fs.OpenFile(TablePath, writable: true);
        TableBlockHandle properties = WithReader(table, reader => reader.PropertiesHandle);
        TableBlockHandle metaindex = WithReader(table, reader => reader.Footer.Metaindex);

        writer.Write([0xAB], (long)properties.Offset + 2);
        byte[] meta = table.AsSpan((int)metaindex.Offset, (int)metaindex.Size).ToArray();
        meta[^4] = 0x7F;
        writer.Write(meta, (long)metaindex.Offset);
        byte[] trailer = new byte[5];
        BlockTrailer.Write(trailer, meta, BlockCompression.None);
        writer.Write(trailer, (long)(metaindex.Offset + metaindex.Size));
        writer.Write([1, 2, 3], table.Length);

        VerifyReport report = await inspection.VerifyAsync(Ct);
        Assert.True(report.Complete);
        Assert.False(report.IsValid);
        Assert.Equal(table.Length, report.BytesChecked);
        string[] codes = [TableVerifier.FileLengthChanged, TableVerifier.ChecksumMismatch, TableVerifier.MetadataChanged];
        Assert.Equal(codes, report.Findings.Select(finding => finding.Code));
        Assert.Equal(table.Length + 3, report.Findings[0].Length);
        Assert.Equal((long)properties.Offset, report.Findings[1].Offset);
        Assert.Equal((long)metaindex.Offset, report.Findings[2].Offset);
        Assert.StartsWith("Metaindex block", report.Findings[2].Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Canceled_verification_returns_an_incomplete_report()
    {
        await using TableInspection inspection = await OpenAsync(Build(100, target: 1024));
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();
        VerifyReport report = await inspection.VerifyAsync(cancel.Token);
        Assert.False(report.Complete);
        Assert.True(report.IsValid);
        Assert.Empty(report.Findings);
    }

    [Fact]
    public async Task Cancellation_after_the_data_blocks_stops_before_the_metadata_blocks()
    {
        byte[] table = Build(30, target: 8192, prefix: new TableTestSupport.Prefix());
        using var cancel = new CancellationTokenSource();
        var extractor = new CancelingPrefix(cancel);
        await using TableInspection inspection = await OpenAsync(table, new InspectionOptions { PrefixExtractor = extractor });
        VerifyReport report = await inspection.VerifyAsync(cancel.Token);
        Assert.True(cancel.IsCancellationRequested);
        Assert.False(report.Complete);
        Assert.Empty(report.Findings);
    }

    [Fact]
    public async Task Read_failures_while_opening_propagate_and_close_the_file()
    {
        byte[] table = Build(120, BlockCompression.Zstd, target: 1024, prefix: new TableTestSupport.Prefix());
        int failures = 0;
        for (int occurrence = 1; ; occurrence++)
        {
            InMemoryFileSystem fs = Store(table);
            fs.InjectFault(FileSystemOperation.Read, occurrence);
            try
            {
                await using SstInspection inspection = await StratumInspection.OpenSstAsync(TablePath, null, fs, Ct);
                Assert.NotEmpty(inspection.Blocks);
                break;
            }
            catch (IOException)
            {
                failures++;
            }

            fs.ClearFault();
            fs.DeleteFile(TablePath);
            fs.SyncDirectory(Folder);
            Assert.Equal(0, fs.NodeCount);
        }

        Assert.True(failures > 10);
    }

    private sealed class CancelingPrefix(CancellationTokenSource cancel) : IPrefixExtractor
    {
        public string Name => "fixed-three";

        public bool InDomain(ReadOnlySpan<byte> key)
        {
            cancel.Cancel();
            return key.Length >= 3;
        }

        public ReadOnlySpan<byte> ExtractPrefix(ReadOnlySpan<byte> key) => key[..3];

        public PrefixBounds GetBounds(ReadOnlySpan<byte> prefix) => new(prefix.ToArray(), null);
    }
}
