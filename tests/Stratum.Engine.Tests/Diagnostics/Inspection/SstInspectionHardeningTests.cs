using Stratum.Engine.Diagnostics.Inspection;
using Stratum.Engine.IO;
using Stratum.Engine.SSTable;
using Stratum.Engine.Tests.SSTable;
using static Stratum.Engine.Tests.Diagnostics.Inspection.InspectionTestKit;

namespace Stratum.Engine.Tests.Diagnostics.Inspection;

public sealed class SstInspectionHardeningTests
{
    private const long Oversized = 600L * 1024 * 1024;

    [Fact]
    public async Task Oversized_data_handle_is_rejected_by_kind_limit_without_large_reads()
    {
        byte[] table = Build(80, target: 1024);
        List<KeyValuePair<byte[], TableBlockHandle>> index = IndexEntries(table);
        index[0] = new(index[0].Key, new TableBlockHandle(0, (ulong)Oversized));
        byte[] crafted = ReplaceIndex(table, index);
        var file = new SparseFile(crafted[..^TableFormat.FooterSize], crafted[^TableFormat.FooterSize..], Oversized + 4096);
        var fs = new SingleFileSystem(file);

        await using (SstInspection inspection = await StratumInspection.OpenSstAsync(TablePath, null, fs, Ct))
        {
            BlockDescription block = Assert.Single(inspection.Blocks, candidate => candidate.Handle.Size == (ulong)Oversized);
            Assert.Equal(BlockKind.Data, block.Kind);
            Assert.Equal(ChecksumStatus.Invalid, block.Checksum);
            Assert.Equal(0, block.UncompressedBytes);
            Assert.Equal(BlockCompression.None, block.Compression);
            await Assert.ThrowsAsync<StratumCorruptionException>(async () => await ReadAllAsync(inspection, block.Handle));

            VerifyReport report = await inspection.VerifyAsync(Ct);
            InspectionFinding finding = Assert.Single(report.Findings);
            Assert.Equal(TableVerifier.SizeExceedsLimit, finding.Code);
            Assert.Equal(0, finding.Offset);
            Assert.Equal(Oversized + 5, finding.Length);
            Assert.True(report.Complete);
            Assert.Equal(file.Length, report.BytesChecked);
        }

        Assert.True(file.MaxRead <= BlockExtent.ChunkSize, $"Largest read was {file.MaxRead} byte(s).");
        Assert.True(file.Disposed);
    }

    [Fact]
    public async Task Large_filter_checksum_is_verified_in_chunks()
    {
        byte[] table = TableTestSupport.Build(Entries(40000), TableTestSupport.Options(4096, BlockCompression.None, 32));
        TableBlockHandle filter = WithReader(table, reader => reader.KeyFilterHandle!.Value);
        Assert.True(filter.Size > 2 * BlockExtent.ChunkSize);

        await using (TableInspection inspection = await OpenAsync(table))
        {
            Assert.Equal(ChecksumStatus.Valid, Single(inspection, BlockKind.KeyFilter).Checksum);
            Assert.All(inspection.Blocks, block => Assert.Equal(ChecksumStatus.Valid, block.Checksum));
            Assert.Empty((await inspection.VerifyAsync(Ct)).Findings);
        }

        var fs = new InMemoryFileSystem();
        fs.CreateDirectory(Folder);
        using (IRandomAccessFile created = fs.CreateFile(TablePath))
        {
            created.Write(table, 0);
        }

        await using SstInspection damaged = await StratumInspection.OpenSstAsync(TablePath, null, fs, Ct);
        using (IRandomAccessFile writer = fs.OpenFile(TablePath, writable: true))
        {
            writer.Write([0x01], (long)(filter.Offset + filter.Size) - 2);
        }

        InspectionFinding finding = Assert.Single((await damaged.VerifyAsync(Ct)).Findings);
        Assert.Equal(TableVerifier.ChecksumMismatch, finding.Code);
        Assert.Equal((long)filter.Offset, finding.Offset);
    }

    [Fact]
    public void Extent_check_reports_range_limit_and_short_read_without_reading()
    {
        byte[] table = Build(20);
        using IRandomAccessFile file = TableTestSupport.File(table);
        long footer = table.Length - TableFormat.FooterSize;
        Assert.Equal(ExtentStatus.OutOfRange, BlockExtent.Check(file, footer, new TableBlockHandle((ulong)footer, 1), BlockKind.Index).Status);
        Assert.Equal(ExtentStatus.SizeExceedsLimit, BlockExtent.Check(file, long.MaxValue,
            new TableBlockHandle(0, (ulong)TableFormat.MaxDataBlockContents + 1), BlockKind.Data).Status);
        Assert.Equal(ExtentStatus.SizeExceedsLimit, BlockExtent.Check(file, long.MaxValue,
            new TableBlockHandle(0, (ulong)TableFormat.MaxMetaBlockContents + 1), BlockKind.KeyFilter).Status);
        Assert.Equal(ExtentStatus.ShortRead, BlockExtent.Check(file, long.MaxValue,
            new TableBlockHandle((ulong)table.Length - 10, 20), BlockKind.Properties).Status);
        Assert.Equal(ExtentStatus.ShortRead, BlockExtent.Check(file, long.MaxValue,
            new TableBlockHandle((ulong)table.Length - 3, 1), BlockKind.Metaindex).Status);
        Assert.Equal(TableFormat.MaxMetaBlockContents, BlockExtent.LimitFor(BlockKind.Properties));
    }

    public static TheoryData<string> PostOpenMutations => ["footer", "metaindex", "index", "properties", "key-filter", "prefix-filter"];

    [Theory]
    [MemberData(nameof(PostOpenMutations))]
    public async Task Metadata_changed_after_open_is_reported(string target)
    {
        byte[] table = Build(150, target: 2048, prefix: new TableTestSupport.Prefix());
        InMemoryFileSystem fs = Store(table);
        var options = new InspectionOptions { PrefixExtractor = new TableTestSupport.Prefix() };
        await using SstInspection inspection = await StratumInspection.OpenSstAsync(TablePath, options, fs, Ct);
        Assert.Empty((await inspection.VerifyAsync(Ct)).Findings);

        byte[] changed = (byte[])table.Clone();
        long expectedOffset;
        switch (target)
        {
            case "footer":
                changed[^1] ^= 0xFF;
                expectedOffset = table.Length - TableFormat.FooterSize;
                break;
            case "properties":
                TamperProperty(changed, "stratum.entries", value => value[0] ^= 1);
                expectedOffset = (long)WithReader(table, reader => reader.PropertiesHandle).Offset;
                break;
            default:
                TableBlockHandle handle = WithReader(table, reader => target switch
                {
                    "metaindex" => reader.Footer.Metaindex,
                    "index" => reader.Footer.Index,
                    "key-filter" => reader.KeyFilterHandle!.Value,
                    _ => reader.PrefixFilterHandle!.Value,
                }, new TableTestSupport.Prefix());
                if (target.EndsWith("filter", StringComparison.Ordinal))
                {
                    changed.AsSpan((int)handle.Offset, (int)handle.Size - 1).Clear();
                }
                else
                {
                    changed[(int)handle.Offset + 1] ^= 0x01;
                }

                TableTestSupport.RepairTrailer(changed, handle);
                expectedOffset = (long)handle.Offset;
                break;
        }

        using (IRandomAccessFile writer = fs.OpenFile(TablePath, writable: true))
        {
            writer.Write(changed, 0);
        }

        VerifyReport report = await inspection.VerifyAsync(Ct);
        Assert.True(report.Complete);
        Assert.False(report.IsValid);
        InspectionFinding finding = Assert.Single(report.Findings);
        Assert.Equal(TableVerifier.MetadataChanged, finding.Code);
        Assert.Equal(expectedOffset, finding.Offset);
    }

    [Fact]
    public async Task Footer_read_past_a_truncated_file_is_reported_as_changed()
    {
        byte[] table = Build(40);
        InMemoryFileSystem fs = Store(table);
        await using SstInspection inspection = await StratumInspection.OpenSstAsync(TablePath, null, fs, Ct);
        using (IRandomAccessFile writer = fs.OpenFile(TablePath, writable: true))
        {
            writer.SetLength(table.Length - 10);
        }

        VerifyReport report = await inspection.VerifyAsync(Ct);
        Assert.Contains(report.Findings, finding => finding.Code == TableVerifier.FileLengthChanged);
        Assert.Contains(report.Findings, finding => finding.Code == TableVerifier.MetadataChanged
            && finding.Offset == table.Length - TableFormat.FooterSize);
    }

    [Fact]
    public async Task Exposed_collections_are_read_only_and_do_not_affect_verification()
    {
        await using TableInspection inspection = await OpenAsync(Build(200, target: 1024));
        Assert.IsNotType<IndexEntry[]>(inspection.Index);
        Assert.IsNotType<BlockDescription[]>(inspection.Blocks);
        Assert.Same(inspection.Index, inspection.Index);
        Assert.Same(inspection.Blocks, inspection.Blocks);
        var index = (IList<IndexEntry>)inspection.Index;
        var blocks = (IList<BlockDescription>)inspection.Blocks;
        Assert.True(index.IsReadOnly);
        Assert.Throws<NotSupportedException>(() => index[0] = null!);
        Assert.Throws<NotSupportedException>(() => blocks[0] = null!);
        Assert.Throws<NotSupportedException>(() => blocks.Clear());
        Assert.Empty((await inspection.VerifyAsync(Ct)).Findings);
    }

    [Theory]
    [MemberData(nameof(PostOpenMutations))]
    public async Task Metadata_changed_between_reader_decoding_and_inspection_capture_is_reported(string target)
    {
        byte[] table = Build(150, target: 2048, prefix: new TableTestSupport.Prefix());
        var counter = new MutatingFile(table, int.MaxValue, _ => { });
        using (TableReader.Open(counter, TableTestSupport.FileName, 7, Stratum.Engine.Primitives.Comparers.InternalKeyComparer.Bytewise, null, null))
        {
        }

        int readsByOpen = counter.Reads;
        TableBlockHandle handle = WithReader(table, reader => target switch
        {
            "metaindex" => reader.Footer.Metaindex,
            "index" => reader.Footer.Index,
            "key-filter" => reader.KeyFilterHandle!.Value,
            "prefix-filter" => reader.PrefixFilterHandle!.Value,
            _ => reader.PropertiesHandle,
        }, new TableTestSupport.Prefix());
        var file = new MutatingFile((byte[])table.Clone(), readsByOpen, bytes =>
        {
            switch (target)
            {
                case "footer":
                    bytes[^1] ^= 0xFF;
                    break;
                case "properties":
                    TamperProperty(bytes, "stratum.entries", value => value[0] ^= 1);
                    break;
                default:
                    bytes[(int)handle.Offset + 1] ^= 0x01;
                    TableTestSupport.RepairTrailer(bytes, handle);
                    break;
            }
        });

        await using SstInspection inspection = await StratumInspection.OpenSstAsync(TablePath, null, new SingleFileSystem(file), Ct);
        Assert.True(file.Mutated);
        VerifyReport report = await inspection.VerifyAsync(Ct);
        Assert.False(report.IsValid);
        InspectionFinding finding = Assert.Single(report.Findings, candidate => candidate.Code == TableVerifier.MetadataChanged);
        Assert.Equal(target == "footer" ? table.Length - TableFormat.FooterSize : (long)handle.Offset, finding.Offset);
    }

    [Fact]
    public async Task Bloom_description_uses_the_filters_decoded_at_open()
    {
        byte[] table = Build(150, target: 2048, prefix: new TableTestSupport.Prefix());
        BloomDescription expected;
        await using (TableInspection clean = await OpenAsync(table))
        {
            expected = clean.Bloom;
        }

        Assert.True(expected.PrefixBits > 0 && expected.PrefixProbes > 0 && expected.KeyBits > 0);
        var counter = new MutatingFile(table, int.MaxValue, _ => { });
        using (TableReader.Open(counter, TableTestSupport.FileName, 7, Stratum.Engine.Primitives.Comparers.InternalKeyComparer.Bytewise, null, null))
        {
        }

        TableBlockHandle prefix = WithReader(table, reader => reader.PrefixFilterHandle!.Value);
        TableBlockHandle key = WithReader(table, reader => reader.KeyFilterHandle!.Value);
        byte[] bytes = (byte[])table.Clone();
        var file = new MutatingFile(bytes, counter.Reads, current =>
        {
            current[(int)(prefix.Offset + prefix.Size) - 1] = 0;
            TableTestSupport.RepairTrailer(current, prefix);
            current[(int)(key.Offset + key.Size) - 1] = 0;
            TableTestSupport.RepairTrailer(current, key);
        });

        await using SstInspection inspection = await StratumInspection.OpenSstAsync(TablePath, null, new SingleFileSystem(file), Ct);
        Assert.True(file.Mutated);
        table.CopyTo(bytes, 0);
        Assert.Equal(expected, inspection.Bloom);
        Assert.Equal(true, ((TableInspection)inspection).PrefixFilterMayContain("key"u8));
        VerifyReport report = await inspection.VerifyAsync(Ct);
        Assert.True(report.IsValid);
        Assert.Empty(report.Findings);
    }

    /// <summary>An in-memory file that applies one mutation just before a given read.</summary>
    private sealed class MutatingFile(byte[] bytes, int mutateBeforeRead, Action<byte[]> mutation) : IRandomAccessFile
    {
        public int Reads { get; private set; }

        public bool Mutated { get; private set; }

        public long Length => bytes.Length;

        public int Read(Span<byte> destination, long offset)
        {
            if (Reads++ == mutateBeforeRead)
            {
                mutation(bytes);
                Mutated = true;
            }

            int count = (int)Math.Clamp(bytes.Length - offset, 0, destination.Length);
            bytes.AsSpan((int)offset, count).CopyTo(destination);
            return count;
        }

        public void Write(ReadOnlySpan<byte> source, long offset) => throw new NotSupportedException();

        public void SetLength(long length) => throw new NotSupportedException();

        public void FlushToDisk() => throw new NotSupportedException();

        public void Dispose()
        {
        }
    }

    /// <summary>A large virtual file: real bytes at the start and the footer at the end, zeros between.</summary>
    private sealed class SparseFile(byte[] head, byte[] footer, long length) : IRandomAccessFile
    {
        public long Length { get; } = length;

        public int MaxRead { get; private set; }

        public bool Disposed { get; private set; }

        public int Read(Span<byte> destination, long offset)
        {
            MaxRead = Math.Max(MaxRead, destination.Length);
            int count = (int)Math.Clamp(Length - offset, 0, destination.Length);
            long footerStart = Length - footer.Length;
            for (int i = 0; i < count; i++)
            {
                long position = offset + i;
                destination[i] = position < head.Length ? head[position]
                    : position >= footerStart ? footer[position - footerStart] : (byte)0;
            }

            return count;
        }

        public void Write(ReadOnlySpan<byte> source, long offset) => throw new NotSupportedException();

        public void SetLength(long length) => throw new NotSupportedException();

        public void FlushToDisk() => throw new NotSupportedException();

        public void Dispose() => Disposed = true;
    }

    /// <summary>Serves one read-only file; every other operation is unsupported.</summary>
    private sealed class SingleFileSystem(IRandomAccessFile file) : IFileSystem
    {
        public IRandomAccessFile OpenFile(string path, bool writable = false, bool inspection = false)
        {
            Assert.False(writable);
            Assert.True(inspection);
            return file;
        }

        public void CreateDirectory(string path) => throw new NotSupportedException();

        public bool FileExists(string path) => throw new NotSupportedException();

        public IRandomAccessFile CreateFile(string path) => throw new NotSupportedException();

        public void RenameFile(string source, string destination, bool replace = false) => throw new NotSupportedException();

        public void DeleteFile(string path) => throw new NotSupportedException();

        public string[] ListFiles(string directory) => throw new NotSupportedException();

        public void SyncDirectory(string directory) => throw new NotSupportedException();

        public IDisposable AcquireLock(string directory, bool readOnly = false) => throw new NotSupportedException();
    }
}
