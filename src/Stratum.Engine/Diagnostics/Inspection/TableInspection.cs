using Stratum.Engine.IO;
using Stratum.Engine.Primitives.Comparers;
using Stratum.Engine.SSTable;
using Stratum.Engine.SSTable.Filters;

namespace Stratum.Engine.Diagnostics.Inspection;

/// <summary>
/// The engine implementation of <see cref="SstInspection"/> over one <see cref="TableReader"/> opened without a
/// block cache. Descriptions are built once at open; block contents are read on demand.
/// </summary>
internal sealed class TableInspection : SstInspection
{
    private readonly TableReader _reader;
    private readonly IRandomAccessFile _file;
    private readonly InspectionOptions _options;
    private readonly SstFooter _footer;
    private readonly SstProperties _properties;
    private readonly IndexEntry[] _index;
    private readonly TableBlockHandle[] _dataHandles;
    private readonly BlockDescription[] _blocks;
    private readonly IReadOnlyList<IndexEntry> _indexView;
    private readonly IReadOnlyList<BlockDescription> _blocksView;
    private readonly ulong[] _hashes;
    private readonly byte[] _footerBytes = new byte[TableFormat.FooterSize];
    private readonly Dictionary<TableBlockHandle, BlockKind> _kinds = [];
    private readonly BloomDescription _bloom;
    private readonly BloomFilterReader? _prefixFilter;
    private int _disposed;
    internal IDisposable? Pin { get; set; }

    /// <summary>Builds the descriptions. Does not take ownership of <paramref name="reader"/> on failure.</summary>
    /// <param name="reader">The open reader; owned by the inspection once construction succeeds.</param>
    /// <param name="file">The file owned by <paramref name="reader"/>, read directly for bounded extent checks.</param>
    /// <param name="options">The identities used to open the reader.</param>
    /// <param name="ct">A token observed between block checks.</param>
    public TableInspection(TableReader reader, IRandomAccessFile file, InspectionOptions options, CancellationToken ct)
    {
        _reader = reader;
        _file = file;
        _options = options;
        _footer = new SstFooter(TableFormat.FormatVersion, TableFormat.Magic, ToPublic(reader.Footer.Index),
            ToPublic(reader.Footer.Metaindex));
        _properties = Describe(reader.Properties);

        var index = new List<IndexEntry>(reader.DataBlockCount);
        var data = new List<TableBlockHandle>(reader.DataBlockCount);
        BlockIterator iterator = reader.CreateIndexIterator();
        for (iterator.SeekToFirst(); iterator.IsValid; iterator.Next())
        {
            TableBlockHandle handle = reader.DecodeHandle(iterator.Value,
                (long)reader.Footer.Index.Offset + iterator.ValueOffset);
            index.Add(new IndexEntry(iterator.Key.ToArray(), ToPublic(handle)));
            data.Add(handle);
        }

        iterator.Clear();
        _index = [.. index];
        _dataHandles = [.. data];

        var located = new List<KeyValuePair<TableBlockHandle, BlockKind>>(data.Count + 5);
        foreach (TableBlockHandle handle in data)
        {
            located.Add(new(handle, BlockKind.Data));
        }

        if (reader.KeyFilterHandle is { } keyFilter)
        {
            located.Add(new(keyFilter, BlockKind.KeyFilter));
        }

        if (reader.PrefixFilterHandle is { } prefixFilter)
        {
            located.Add(new(prefixFilter, BlockKind.PrefixFilter));
        }

        located.Add(new(reader.PropertiesHandle, BlockKind.Properties));
        located.Add(new(reader.Footer.Metaindex, BlockKind.Metaindex));
        located.Add(new(reader.Footer.Index, BlockKind.Index));
        located.Sort(static (left, right) => left.Key.Offset.CompareTo(right.Key.Offset));

        // Baselines are the exact bytes the reader decoded, so a change after decoding is never adopted as valid.
        reader.OpenFooterBytes.CopyTo(_footerBytes);

        _blocks = new BlockDescription[located.Count];
        _hashes = new ulong[located.Count];
        long footerOffset = reader.FileLength - TableFormat.FooterSize;
        for (int i = 0; i < located.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            (TableBlockHandle handle, BlockKind kind) = located[i];
            _kinds.TryAdd(handle, kind);
            ExtentCheck check = BlockExtent.Check(file, footerOffset, handle, kind);
            _hashes[i] = kind == BlockKind.Data ? check.ContentHash : reader.MetadataFingerprints[handle];
            _blocks[i] = Describe(handle, check, kind);
        }

        _indexView = Array.AsReadOnly(_index);
        _blocksView = Array.AsReadOnly(_blocks);

        // Both filters are the ones the reader decoded and validated at open; nothing is reread here.
        _prefixFilter = reader.DecodedPrefixFilter;
        _bloom = new BloomDescription(
            reader.KeyFilter?.BitCount ?? 0,
            reader.KeyFilter?.ProbeCount ?? 0,
            _prefixFilter?.BitCount ?? 0,
            _prefixFilter?.ProbeCount ?? 0,
            reader.Properties.PrefixExtractorName);
    }

    /// <inheritdoc/>
    public override SstFooter Footer
    {
        get
        {
            RequireAlive();
            return _footer;
        }
    }

    /// <inheritdoc/>
    public override SstProperties Properties
    {
        get
        {
            RequireAlive();
            return _properties;
        }
    }

    /// <inheritdoc/>
    public override IReadOnlyList<IndexEntry> Index
    {
        get
        {
            RequireAlive();
            return _indexView;
        }
    }

    /// <inheritdoc/>
    public override IReadOnlyList<BlockDescription> Blocks
    {
        get
        {
            RequireAlive();
            return _blocksView;
        }
    }

    /// <inheritdoc/>
    public override BloomDescription Bloom
    {
        get
        {
            RequireAlive();
            return _bloom;
        }
    }

    /// <summary>Gets the reader that backs this inspection.</summary>
    internal TableReader Reader => _reader;

    /// <summary>Gets the data block handles in index order.</summary>
    internal ReadOnlySpan<TableBlockHandle> DataHandles => _dataHandles;

    /// <summary>Gets the index entries captured at open, for internal traversal.</summary>
    internal ReadOnlySpan<IndexEntry> IndexEntries => _index;

    /// <summary>Gets the block descriptions captured at open, in file order, for internal traversal.</summary>
    internal ReadOnlySpan<BlockDescription> BlockList => _blocks;

    /// <summary>Gets the content hash of each block in <see cref="BlockList"/>; for metadata blocks, of the bytes the
    /// reader decoded at open.</summary>
    internal ReadOnlySpan<ulong> CapturedHashes => _hashes;

    /// <summary>Gets the footer bytes as read at open.</summary>
    internal ReadOnlySpan<byte> CapturedFooter => _footerBytes;

    /// <summary>Gets the inspected file.</summary>
    internal IRandomAccessFile File => _file;

    /// <summary>Gets the configured prefix extractor.</summary>
    internal IPrefixExtractor? PrefixExtractor => _options.PrefixExtractor;

    /// <summary>Gets the current length of the inspected file.</summary>
    internal long CurrentFileLength => _file.Length;

    /// <summary>Probes the key filter.</summary>
    /// <param name="userKey">The user key.</param>
    /// <returns>Whether the key may be present, or <see langword="null"/> when the table has no key filter.</returns>
    internal bool? KeyFilterMayContain(ReadOnlySpan<byte> userKey)
    {
        RequireAlive();
        return _reader.KeyFilter?.MayContain(userKey);
    }

    /// <summary>Probes the prefix filter with an already extracted prefix.</summary>
    /// <param name="prefix">The prefix.</param>
    /// <returns>Whether the prefix may be present, or <see langword="null"/> when the table has no prefix
    /// filter.</returns>
    internal bool? PrefixFilterMayContain(ReadOnlySpan<byte> prefix)
    {
        RequireAlive();
        return _prefixFilter?.MayContain(prefix);
    }

    /// <inheritdoc/>
    public override IAsyncEnumerable<InspectedEntry> ReadBlockAsync(BlockHandle block, CancellationToken ct = default)
    {
        (TableBlockHandle handle, BlockKind kind) = Resolve(block);
        return new BlockEntries(this, handle, kind, ct);
    }

    /// <summary>
    /// Reads one page of a block's entries. Only the requested entries are copied; the block is released before
    /// returning.
    /// </summary>
    /// <param name="block">A handle listed in <see cref="Blocks"/>.</param>
    /// <param name="start">The zero-based index of the first entry.</param>
    /// <param name="count">The maximum number of entries, 1..<see cref="MaxPageSize"/>.</param>
    /// <returns>The entries; fewer than <paramref name="count"/> at the end of the block.</returns>
    internal IReadOnlyList<InspectedEntry> ReadBlockPage(BlockHandle block, int start, int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, MaxPageSize);
        (TableBlockHandle handle, BlockKind kind) = Resolve(block);
        var page = new List<InspectedEntry>(Math.Min(count, 64));
        using var cursor = new BlockEntryCursor(this, handle, kind);
        int position = 0;
        while (page.Count < count && cursor.MoveNext())
        {
            if (position++ >= start)
            {
                page.Add(cursor.CreateEntry());
            }
        }

        return page;
    }

    /// <summary>The largest page accepted by <see cref="ReadBlockPage"/>.</summary>
    internal const int MaxPageSize = 4096;

    /// <inheritdoc/>
    public override ValueTask<VerifyReport> VerifyAsync(CancellationToken ct = default)
    {
        RequireAlive();
        return ValueTask.FromResult(new TableVerifier(this).Run(ct));
    }

    /// <inheritdoc/>
    public override ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            try { _reader.Dispose(); }
            finally { Pin?.Dispose(); }
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>Throws when the inspection has been disposed.</summary>
    internal void RequireAlive() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    /// <summary>Gets the kind of a listed block.</summary>
    /// <param name="handle">The block handle.</param>
    /// <returns>The kind.</returns>
    internal BlockKind KindOf(TableBlockHandle handle) => _kinds[handle];

    internal static BlockHandle ToPublic(TableBlockHandle handle) => new(handle.Offset, handle.Size);

    private (TableBlockHandle Handle, BlockKind Kind) Resolve(BlockHandle block)
    {
        ArgumentNullException.ThrowIfNull(block);
        RequireAlive();
        var handle = new TableBlockHandle(block.Offset, block.Size);
        if (!_kinds.TryGetValue(handle, out BlockKind kind))
        {
            throw new ArgumentException("The handle is not a block of the inspected table.", nameof(block));
        }

        if (kind is BlockKind.KeyFilter or BlockKind.PrefixFilter)
        {
            throw new ArgumentException("Filter blocks have no entries.", nameof(block));
        }

        return (handle, kind);
    }

    private static BlockDescription Describe(TableBlockHandle handle, ExtentCheck check, BlockKind kind)
    {
        return new BlockDescription(
            ToPublic(handle),
            kind,
            check.CompressionByte <= 2 ? (BlockCompression)check.CompressionByte : BlockCompression.None,
            (long)handle.Size,
            Math.Max(check.UncompressedLength, 0),
            check.Status == ExtentStatus.Valid ? ChecksumStatus.Valid : ChecksumStatus.Invalid);
    }

    private static SstProperties Describe(TableProperties properties)
    {
        var raw = new Dictionary<string, ReadOnlyMemory<byte>>(properties.RawProperties.Count, StringComparer.Ordinal);
        foreach (KeyValuePair<string, byte[]> property in properties.RawProperties)
        {
            raw[property.Key] = property.Value.AsSpan().ToArray();
        }

        return new SstProperties(
            properties.Entries,
            properties.Tombstones,
            properties.SmallestKey.AsSpan().ToArray(),
            properties.LargestKey.AsSpan().ToArray(),
            properties.SmallestSequence,
            properties.LargestSequence,
            properties.RawKeyBytes,
            properties.RawValueBytes,
            properties.ComparerName,
            properties.CompressorName,
            properties.PrefixExtractorName,
            properties.CreationTime,
            properties.DataBlocks,
            properties.FilterBitsPerKey,
            raw.AsReadOnly());
    }

    /// <summary>Gets the comparer of the reader.</summary>
    internal InternalKeyComparer Comparer => _reader.Comparer;
}
