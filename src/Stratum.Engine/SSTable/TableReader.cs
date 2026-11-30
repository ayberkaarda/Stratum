using System.Buffers;
using System.Buffers.Binary;
using System.IO.Hashing;
using Stratum.Engine.Cache;
using Stratum.Engine.IO;
using Stratum.Engine.Primitives;
using Stratum.Engine.Primitives.Comparers;
using Stratum.Engine.SSTable.Compression;
using Stratum.Engine.SSTable.Filters;

namespace Stratum.Engine.SSTable;

internal enum TableBlockKind
{
    Data, Index, Metaindex, Properties, KeyFilter, PrefixFilter
}

internal enum TableLookupResult
{
    NotFound, Found, Deleted
}

/// <summary>What one <see cref="TableReader.Get(ReadOnlySpan{byte}, ulong, IBufferWriter{byte}, bool, out TableLookupTrace)"/>
/// touched, for read statistics.</summary>
[Flags]
internal enum TableLookupTrace : byte
{
    /// <summary>Nothing beyond the resident index was consulted.</summary>
    None = 0,

    /// <summary>The whole-key filter was consulted.</summary>
    FilterChecked = 1,

    /// <summary>The whole-key filter rejected the key, avoiding any index or data access.</summary>
    FilterRejected = 2,

    /// <summary>A data block was searched, from the cache or from the file.</summary>
    DataBlockRead = 4,
}

/// <summary>Inner exception of a block read that failed while decoding compressed contents; carries the codec status.</summary>
internal sealed class BlockDecodeException(BlockDecodeStatus status) : FormatException($"Block decoding failed: {status}.")
{
    public BlockDecodeStatus Status { get; } = status;
}

internal readonly record struct TableBlockCheck(TableBlockHandle Handle, byte CompressionByte, BlockTrailerStatus Status, long UncompressedLength);
internal sealed class TableReader : IDisposable
{
    [ThreadStatic] private static LookupScratch? _lookupScratch;
    private readonly IRandomAccessFile _file;
    private readonly InternalKeyComparer _comparer;
    private readonly BlockCache? _cache;
    private readonly List<BlockBuffer> _resident = [];
    private readonly Dictionary<TableBlockHandle, ulong> _metadataFingerprints = [];
    private readonly byte[] _openFooter = new byte[52];
    private bool _capturingMetadata;
    private BlockReader _index;
    private bool _disposed;
    private TableReader(IRandomAccessFile file, string fileName, ulong fileNumber, InternalKeyComparer comparer, BlockCache? cache)
    {
        _file = file;
        FileName = fileName;
        FileNumber = fileNumber;
        _comparer = comparer;
        _cache = cache;
        FileLength = file.Length;
    }

    public string FileName { get; }
    public ulong FileNumber { get; }
    public long FileLength { get; }
    public TableFooter Footer { get; private set; }
    public TableProperties Properties { get; private set; } = null!;
    public TableBlockHandle PropertiesHandle { get; private set; }
    public TableBlockHandle? KeyFilterHandle { get; private set; }
    public TableBlockHandle? PrefixFilterHandle { get; private set; }
    public BloomFilterReader? KeyFilter { get; private set; }
    public BloomFilterReader? PrefixFilter { get; private set; }
    public int DataBlockCount { get; private set; }
    public long ResidentMetadataBytes { get; private set; }
    internal InternalKeyComparer Comparer => _comparer;
    /// <summary>The prefix filter decoded by <see cref="Open"/> whenever the table has one, regardless of the configured extractor.</summary>
    internal BloomFilterReader? DecodedPrefixFilter { get; private set; }
    /// <summary>The 52 footer bytes decoded by <see cref="Open"/>.</summary>
    internal ReadOnlySpan<byte> OpenFooterBytes => _openFooter;
    /// <summary>XxHash3-64 of the stored bytes and trailer of every block read by <see cref="Open"/>, exactly as decoded.</summary>
    internal IReadOnlyDictionary<TableBlockHandle, ulong> MetadataFingerprints => _metadataFingerprints;
    internal void RequireAlive() => ObjectDisposedException.ThrowIf(_disposed, this);
    public static TableReader Open(IRandomAccessFile file, string fileName, ulong fileNumber, InternalKeyComparer comparer, IPrefixExtractor? prefixExtractor, BlockCache? blockCache)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(comparer);
        ArgumentException.ThrowIfNullOrEmpty(fileName);
        var reader = new TableReader(file, fileName, fileNumber, comparer, blockCache);
        try
        {
            reader._capturingMetadata = true;
            reader.Initialize(prefixExtractor);
            return reader;
        }
        catch
        {
            reader.ReleaseMetadata();
            throw;
        }
        finally
        {
            reader._capturingMetadata = false;
        }
    }

    private StratumCorruptionException Corrupt(string message, long offset) => new(message, FileName, offset);
    private void ReadExact(Span<byte> bytes, long offset)
    {
        if (_file.Read(bytes, offset) != bytes.Length)
        {
            throw Corrupt("Short table read.", offset);
        }
    }

    private BlockBuffer Resident(TableBlockHandle handle, TableBlockKind kind)
    {
        BlockBuffer buffer = ReadBlock(handle, kind, false);
        _resident.Add(buffer);
        ResidentMetadataBytes += buffer.Length;
        return buffer;
    }

    private void Initialize(IPrefixExtractor? prefixExtractor)
    {
        Span<byte> footer = stackalloc byte[52];
        if (FileLength < 52)
        {
            throw Corrupt("Table footer is truncated.", 0);
        }
        ReadExact(footer, FileLength - 52);
        footer.CopyTo(_openFooter);
        Footer = TableFooter.Decode(footer, FileLength, FileName);
        if (Footer.Index == Footer.Metaindex)
        {
            throw Corrupt("Index and metaindex handles alias.", (long)Footer.Metaindex.Offset);
        }
        var metadataHandles = new HashSet<TableBlockHandle> { Footer.Index, Footer.Metaindex };
        BlockBuffer meta = ReadBlock(Footer.Metaindex, TableBlockKind.Metaindex, false);
        bool propertiesFound = false;
        try
        {
            var iterator = new BlockIterator(null);
            iterator.Reset(BlockReader.Open(meta.Memory, FileName, (long)Footer.Metaindex.Offset));
            for (iterator.SeekToFirst(); iterator.IsValid; iterator.Next())
            {
                TableBlockHandle handle = DecodeHandle(iterator.Value, (long)Footer.Metaindex.Offset + iterator.ValueOffset);
                if (!metadataHandles.Add(handle))
                {
                    throw Corrupt("Metadata block handles alias.", (long)Footer.Metaindex.Offset + iterator.ValueOffset);
                }
                if (iterator.Key.SequenceEqual(TableFormat.PropertiesName))
                {
                    PropertiesHandle = handle;
                    propertiesFound = true;
                }
                else if (iterator.Key.SequenceEqual(TableFormat.KeyFilterName))
                {
                    KeyFilterHandle = handle;
                }
                else if (iterator.Key.SequenceEqual(TableFormat.PrefixFilterName))
                {
                    PrefixFilterHandle = handle;
                }
            }
        }
        finally
        {
            meta.Release();
        }
        if (!propertiesFound)
        {
            throw Corrupt("Missing properties block.", (long)Footer.Metaindex.Offset);
        }
        BlockBuffer properties = Resident(PropertiesHandle, TableBlockKind.Properties);
        Properties = TableProperties.DecodeValidated(BlockReader.Open(properties.Memory, FileName, (long)PropertiesHandle.Offset));
        if (!string.Equals(Properties.ComparerName, _comparer.UserComparer.Name, StringComparison.Ordinal))
        {
            throw new StratumException(StratumErrorCode.IdentityMismatch, "Table comparer identity differs.");
        }
        if (!string.IsNullOrEmpty(Properties.PrefixExtractorName) && !string.IsNullOrEmpty(prefixExtractor?.Name) && !string.Equals(Properties.PrefixExtractorName, prefixExtractor.Name, StringComparison.Ordinal))
        {
            throw new StratumException(StratumErrorCode.IdentityMismatch, "Table prefix extractor identity differs.");
        }
        if (PrefixFilterHandle.HasValue && string.IsNullOrEmpty(Properties.PrefixExtractorName))
        {
            throw Corrupt("Prefix filter has no extractor identity.", (long)PropertiesHandle.Offset);
        }
        BlockBuffer index = Resident(Footer.Index, TableBlockKind.Index);
        _index = BlockReader.Open(index.Memory, FileName, (long)Footer.Index.Offset).WithValidatedInternalKeys();
        BlockIterator entries = CreateIndexIterator();
        for (entries.SeekToFirst(); entries.IsValid; entries.Next())
        {
            DecodeHandle(entries.Value, (long)Footer.Index.Offset + entries.ValueOffset);
            DataBlockCount++;
        }
        if (KeyFilterHandle.HasValue)
        {
            KeyFilter = OpenFilter(KeyFilterHandle.Value, TableBlockKind.KeyFilter);
        }
        if (PrefixFilterHandle.HasValue)
        {
            BloomFilterReader filter = OpenFilter(PrefixFilterHandle.Value, TableBlockKind.PrefixFilter);
            DecodedPrefixFilter = filter;
            if (prefixExtractor != null && string.Equals(Properties.PrefixExtractorName, prefixExtractor.Name, StringComparison.Ordinal))
            {
                PrefixFilter = filter;
            }
        }
    }

    private BloomFilterReader OpenFilter(TableBlockHandle handle, TableBlockKind kind)
    {
        BlockBuffer bytes = Resident(handle, kind);
        if (BloomFilterReader.TryOpen(bytes.Memory, out BloomFilterReader? filter) != BloomFilterStatus.Valid || filter == null)
        {
            throw Corrupt("Invalid bloom filter contents.", (long)handle.Offset);
        }
        return filter;
    }

    internal TableBlockHandle DecodeHandle(ReadOnlySpan<byte> bytes, long offset)
    {
        int cursor = 0;
        var handle = TableBlockHandle.Decode(bytes, ref cursor, FileName, offset);
        if (cursor != bytes.Length || !handle.IsWithin(FileLength - 52))
        {
            throw Corrupt("Invalid table block handle.", offset);
        }
        return handle;
    }

    public BlockIterator CreateIndexIterator()
    {
        RequireAlive();
        var result = new BlockIterator(_comparer);
        result.Reset(_index);
        return result;
    }

    public TableIterator CreateIterator(bool fillCache = true)
    {
        RequireAlive();
        return new(this, fillCache);
    }

    public bool PrefixMayMatch(ReadOnlySpan<byte> prefix)
    {
        RequireAlive();
        return PrefixFilter?.MayContain(prefix) ?? true;
    }

    public BlockBuffer ReadBlock(TableBlockHandle handle, bool isDataBlock, bool fillCache)
        => ReadBlock(handle, isDataBlock ? TableBlockKind.Data : handle == Footer.Index ? TableBlockKind.Index : TableBlockKind.Metaindex, fillCache);

    public BlockBuffer ReadBlock(TableBlockHandle handle, TableBlockKind kind, bool fillCache)
    {
        RequireAlive();
        bool isDataBlock = kind == TableBlockKind.Data;
        int limit = isDataBlock ? TableFormat.MaxDataBlockContents : TableFormat.MaxMetaBlockContents;
        if (!handle.IsWithin(FileLength - 52) || handle.Size > (ulong)limit)
        {
            throw Corrupt("Block handle or size exceeds its limit.", (long)Math.Min(handle.Offset, (ulong)long.MaxValue));
        }
        if (isDataBlock && _cache != null && _cache.TryGet(FileNumber, handle.Offset, out BlockBuffer? cached))
        {
            return cached;
        }
        var decoded = BlockBuffer.Rent((int)handle.Size + 5);
        try
        {
            Span<byte> stored = decoded.GetWritableSpan();
            ReadExact(stored, (long)handle.Offset);
            if (_capturingMetadata)
            {
                _metadataFingerprints[handle] = XxHash3.HashToUInt64(stored);
            }
            BlockTrailerStatus status = BlockTrailer.Verify(stored[..(int)handle.Size], stored[(int)handle.Size..], out BlockCompression compression);
            if (status != BlockTrailerStatus.Valid)
            {
                throw Corrupt($"Invalid block trailer: {status}.", (long)(handle.Offset + handle.Size));
            }
            if (!isDataBlock && compression != BlockCompression.None)
            {
                throw Corrupt("Metadata block is compressed.", (long)(handle.Offset + handle.Size));
            }
            if (compression == BlockCompression.None)
            {
                decoded.Shrink((int)handle.Size);
            }
            else
            {
                ReadOnlySpan<byte> bytes = stored[..(int)handle.Size];
                BlockDecodeStatus decode = BlockCompressors.TryReadUncompressedLength(bytes, out int length, out int prefix);
                if (decode != BlockDecodeStatus.Success)
                {
                    throw new StratumCorruptionException("Invalid decompressed size prefix at in-block offset 0.", FileName, (long)handle.Offset, new BlockDecodeException(decode));
                }
                byte[]? output = ArrayPool<byte>.Shared.Rent(length);
                try
                {
                    decode = BlockCompressors.ForReading(compression).TryDecompress(bytes[prefix..], output.AsSpan(0, length));
                    if (decode != BlockDecodeStatus.Success)
                    {
                        throw new StratumCorruptionException("Block decompression failed at in-block offset 0.", FileName, (long)handle.Offset, new BlockDecodeException(decode));
                    }
                    decoded.ReplaceContents(output, length);
                    output = null;
                }
                finally
                {
                    if (output != null)
                    {
                        ArrayPool<byte>.Shared.Return(output);
                    }
                }
            }
            bool filter = kind is TableBlockKind.KeyFilter or TableBlockKind.PrefixFilter;
            if (!filter)
            {
                var block = BlockReader.Open(decoded.Memory, FileName, (long)handle.Offset);
                block.Validate(kind is TableBlockKind.Data or TableBlockKind.Index ? _comparer : null, isDataBlock);
            }
            if (isDataBlock)
            {
                _cache?.TrackPinnedBlock(decoded);
            }
            if (isDataBlock && fillCache)
            {
                _cache?.TryInsert(FileNumber, handle.Offset, decoded);
            }
            BlockBuffer result = decoded;
            decoded = null;
            return result;
        }
        finally
        {
            decoded?.Release();
        }
    }

    public TableBlockCheck CheckBlock(TableBlockHandle handle)
    {
        RequireAlive();
        if (!handle.IsWithin(FileLength - 52) || handle.Size > TableFormat.MaxMetaBlockContents)
        {
            return new(handle, 0, BlockTrailerStatus.ChecksumMismatch, -1);
        }
        var bytes = BlockBuffer.Rent((int)handle.Size + 5);
        try
        {
            if (_file.Read(bytes.GetWritableSpan(), (long)handle.Offset) != bytes.Length)
            {
                return new(handle, 0, BlockTrailerStatus.ChecksumMismatch, -1);
            }
            ReadOnlySpan<byte> contents = bytes.Span[..(int)handle.Size], trailer = bytes.Span[(int)handle.Size..];
            BlockTrailerStatus status = BlockTrailer.Verify(contents, trailer, out BlockCompression compression);
            long length = compression == BlockCompression.None ? (long)handle.Size : -1;
            if (compression is BlockCompression.Deflate or BlockCompression.Zstd && Varint.TryRead(contents, out uint raw, out _) == VarintStatus.Success)
            {
                length = raw;
            }
            return new(handle, trailer[0], status, length);
        }
        finally
        {
            bytes.Release();
        }
    }

    public TableLookupResult Get(ReadOnlySpan<byte> userKey, ulong snapshotSequence, IBufferWriter<byte> destination, bool fillCache = true) =>
        Get(userKey, snapshotSequence, destination, fillCache, out _);

    /// <summary>Looks up the newest version of <paramref name="userKey"/> visible at <paramref name="snapshotSequence"/>
    /// and reports which filters and blocks the lookup touched.</summary>
    /// <param name="userKey">The user key.</param>
    /// <param name="snapshotSequence">The snapshot sequence.</param>
    /// <param name="destination">Receives the value when found.</param>
    /// <param name="fillCache">Whether a data block read on a miss enters the block cache.</param>
    /// <param name="trace">The filters and blocks touched.</param>
    /// <returns>The lookup result.</returns>
    public TableLookupResult Get(ReadOnlySpan<byte> userKey, ulong snapshotSequence, IBufferWriter<byte> destination, bool fillCache, out TableLookupTrace trace)
    {
        trace = TableLookupTrace.None;
        RequireAlive();
        ArgumentNullException.ThrowIfNull(destination);
        if (userKey.Length is < 1 or > InternalKey.MaxUserKeyLength)
        {
            throw new ArgumentException("Invalid user key length.", nameof(userKey));
        }
        ulong trailer = InternalKey.SeekTrailer(snapshotSequence);
        if (KeyFilter != null)
        {
            trace = TableLookupTrace.FilterChecked;
            if (!KeyFilter.MayContain(userKey))
            {
                trace |= TableLookupTrace.FilterRejected;
                return TableLookupResult.NotFound;
            }
        }
        LookupScratch scratch = _lookupScratch ??= new();
        scratch.Index.SetComparer(_comparer);
        scratch.Data.SetComparer(_comparer);
        int length = InternalKey.Encode(scratch.Target, userKey, trailer);
        scratch.Index.Reset(_index);
        scratch.Index.Seek(scratch.Target.AsSpan(0, length));
        if (!scratch.Index.IsValid)
        {
            return TableLookupResult.NotFound;
        }
        TableBlockHandle handle = DecodeHandle(scratch.Index.Value, (long)Footer.Index.Offset + scratch.Index.ValueOffset);
        BlockBuffer buffer = ReadBlock(handle, TableBlockKind.Data, fillCache);
        trace |= TableLookupTrace.DataBlockRead;
        try
        {
            scratch.Data.Reset(BlockReader.Open(buffer.Memory, FileName, (long)handle.Offset).WithValidatedInternalKeys());
            scratch.Data.Seek(scratch.Target.AsSpan(0, length));
            if (!scratch.Data.IsValid || _comparer.UserComparer.Compare(InternalKey.ExtractUserKey(scratch.Data.Key), userKey) != 0)
            {
                return TableLookupResult.NotFound;
            }
            if (InternalKey.GetEntryType(InternalKey.ExtractTrailer(scratch.Data.Key)) == EntryType.Delete)
            {
                return TableLookupResult.Deleted;
            }
            destination.Write(scratch.Data.Value);
            return TableLookupResult.Found;
        }
        finally
        {
            scratch.Data.Clear();
            scratch.Index.Clear();
            buffer.Release();
        }
    }

    private void ReleaseMetadata()
    {
        foreach (BlockBuffer buffer in _resident)
        {
            buffer.Release();
        }
        _resident.Clear();
        _index = default;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        ReleaseMetadata();
        _file.Dispose();
    }

    private sealed class LookupScratch
    {
        public LookupScratch()
        {
            Index = new(null);
            Data = new(null);
        }
        public BlockIterator Index { get; }
        public BlockIterator Data { get; }
        public byte[] Target { get; } = new byte[InternalKey.MaxUserKeyLength + 8];
    }
}


