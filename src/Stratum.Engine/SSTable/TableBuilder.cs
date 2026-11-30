using System.Buffers;
using Stratum.Engine.IO;
using Stratum.Engine.Primitives;
using Stratum.Engine.Primitives.Comparers;
using Stratum.Engine.SSTable.Compression;
using Stratum.Engine.SSTable.Filters;

namespace Stratum.Engine.SSTable;

internal sealed record TableBuilderOptions(InternalKeyComparer Comparer, int DataBlockBytes, int BloomBitsPerKey,
    IPrefixExtractor? PrefixExtractor, int PrefixBloomBitsPerKey, BlockCompression Compression, int ZstdLevel, DateTimeOffset CreationTime)
{
    public static TableBuilderOptions From(StratumOptions options, DateTimeOffset creationTime)
    {
        ArgumentNullException.ThrowIfNull(options);
        return new(new InternalKeyComparer(options.Comparer), options.DataBlockBytes, options.BloomBitsPerKey,
            options.PrefixExtractor, options.PrefixBloomBitsPerKey, options.Compression, options.ZstdLevel, creationTime);
    }
}

internal sealed record TableBuildResult(long FileSize, ulong Entries, ulong DataBlocks, byte[] SmallestKey,
    byte[] LargestKey, ulong SmallestSequence, ulong LargestSequence);
internal sealed class TableBuilder : IDisposable
{
    private readonly IRandomAccessFile _file;
    private readonly TableBuilderOptions _options;
    private readonly BlockBuilder _data = new(TableFormat.DataRestartInterval);
    private readonly BlockBuilder _index = new(1);
    private readonly BloomFilterBuilder? _keyFilter;
    private readonly BloomFilterBuilder? _prefixFilter;
    private readonly IBlockCompressor? _compressor;
    private TableBlockHandle? _pending;
    private byte[] _last = [], _smallest = [];
    private ulong _dataBlocks, _rawKeys, _rawValues, _tombstones;
    private ulong _smallestSequence = ulong.MaxValue, _largestSequence;
    private bool _finished, _disposed;
    public TableBuilder(IRandomAccessFile file, string fileName, TableBuilderOptions options)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentException.ThrowIfNullOrEmpty(fileName);
        ArgumentNullException.ThrowIfNull(options);
        if (options.Comparer == null || options.DataBlockBytes is < 1 or > TableFormat.MaxDataBlockContents || options.BloomBitsPerKey is < 0 or > 32 || options.PrefixBloomBitsPerKey is < 0 or > 32 || options.CreationTime.ToUnixTimeMilliseconds() < 0)
        {
            throw new ArgumentException("Invalid table options.", nameof(options));
        }
        IdentityName.Validate(options.Comparer.UserComparer.Name, nameof(options), "Comparer name");
        if (options.PrefixExtractor != null)
        {
            IdentityName.Validate(options.PrefixExtractor.Name, nameof(options), "Prefix extractor name");
        }
        _file = file;
        _options = options;
        _compressor = BlockCompressors.ForWriting(options.Compression, options.ZstdLevel);
        if (options.BloomBitsPerKey > 0)
        {
            _keyFilter = new(options.BloomBitsPerKey);
        }
        if (options.PrefixExtractor != null && options.PrefixBloomBitsPerKey > 0)
        {
            _prefixFilter = new(options.PrefixBloomBitsPerKey);
        }
    }

    public ulong EntryCount { get; private set; }
    public long FileSize { get; private set; }
    public long EstimatedFileSize => FileSize + (_data.IsEmpty ? 0 : _data.CurrentSize);
    public bool IsFaulted { get; private set; }
    private void RequireWritable()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_finished || IsFaulted)
        {
            throw new InvalidOperationException("Table builder is no longer writable.");
        }
    }

    public void Add(ReadOnlySpan<byte> internalKey, ReadOnlySpan<byte> value)
    {
        RequireWritable();
        if (InternalKey.TryParse(internalKey, out ReadOnlySpan<byte> user, out ulong sequence, out EntryType type) != InternalKeyStatus.Valid || value.Length > 4194304 || (type == EntryType.Delete && !value.IsEmpty) || (EntryCount > 0 && _options.Comparer.Compare(_last, internalKey) >= 0) || BlockBuilder.GetFreshBlockSize(internalKey.Length, value.Length) > TableFormat.MaxDataBlockContents)
        {
            throw new ArgumentException("Invalid table entry.", nameof(internalKey));
        }
        if (!_data.IsEmpty && (_data.GetSizeWithEntry(internalKey, value.Length) > TableFormat.MaxDataBlockContents || BlockBuilder.GetFreshBlockSize(internalKey.Length, value.Length) > _options.DataBlockBytes))
        {
            FlushData();
        }
        if (_pending.HasValue)
        {
            var separator = new ArrayBufferWriter<byte>();
            IndexKeys.WriteSeparator(_options.Comparer, _last, internalKey, separator);
            AddIndex(separator.WrittenSpan, _pending.Value);
            _pending = null;
        }
        _data.Add(internalKey, value);
        _keyFilter?.Add(user);
        if (_prefixFilter != null && _options.PrefixExtractor!.InDomain(user))
        {
            _prefixFilter.Add(_options.PrefixExtractor.ExtractPrefix(user));
        }
        if (EntryCount == 0)
        {
            _smallest = internalKey.ToArray();
        }
        _last = internalKey.ToArray();
        EntryCount++;
        _rawKeys += (ulong)internalKey.Length;
        _rawValues += (ulong)value.Length;
        if (type == EntryType.Delete)
        {
            _tombstones++;
        }
        _smallestSequence = Math.Min(_smallestSequence, sequence);
        _largestSequence = Math.Max(_largestSequence, sequence);
        if (_data.CurrentSize >= _options.DataBlockBytes)
        {
            FlushData();
        }
    }

    private void AddIndex(ReadOnlySpan<byte> key, TableBlockHandle handle)
    {
        Span<byte> encoded = stackalloc byte[20];
        int length = handle.Encode(encoded);
        if (_index.GetSizeWithEntry(key, length) > TableFormat.MaxMetaBlockContents)
        {
            throw new InvalidOperationException("Index exceeds its contents limit.");
        }
        _index.Add(key, encoded[..length]);
    }

    private void FlushData()
    {
        if (_data.IsEmpty)
        {
            return;
        }
        _pending = WriteBlock(_data.Finish(), true);
        _dataBlocks++;
        _data.Reset();
    }

    private TableBlockHandle WriteBlock(ReadOnlySpan<byte> contents, bool data)
    {
        if (contents.Length > (data ? TableFormat.MaxDataBlockContents : TableFormat.MaxMetaBlockContents))
        {
            throw new InvalidOperationException("Block exceeds its contents limit.");
        }
        byte[]? compressed = null;
        try
        {
            ReadOnlySpan<byte> stored = contents;
            BlockCompression type = BlockCompression.None;
            if (data && _compressor != null)
            {
                int capacity = BlockCompressors.GetMaxStoredLength(contents.Length);
                if (capacity > 0)
                {
                    compressed = ArrayPool<byte>.Shared.Rent(capacity);
                    if (_compressor.TryCompress(contents, compressed.AsSpan(0, capacity), out int length))
                    {
                        stored = compressed.AsSpan(0, length);
                        type = _compressor.Type;
                    }
                }
            }
            var handle = new TableBlockHandle((ulong)FileSize, (ulong)stored.Length);
            Span<byte> trailer = stackalloc byte[5];
            BlockTrailer.Write(trailer, stored, type);
            Write(stored);
            Write(trailer);
            return handle;
        }
        finally
        {
            if (compressed != null)
            {
                ArrayPool<byte>.Shared.Return(compressed);
            }
        }
    }

    private void Write(ReadOnlySpan<byte> bytes)
    {
        try
        {
            _file.Write(bytes, FileSize);
            FileSize += bytes.Length;
        }
        catch
        {
            IsFaulted = true;
            throw;
        }
    }

    private TableBlockHandle WriteFilter(BloomFilterBuilder filter)
    {
        long size = filter.GetEncodedLength();
        if (size > TableFormat.MaxFilterBlockContents)
        {
            throw new InvalidOperationException("Filter exceeds its contents limit.");
        }
        byte[] bytes = ArrayPool<byte>.Shared.Rent((int)size);
        try
        {
            filter.WriteTo(bytes.AsSpan(0, (int)size));
            return WriteBlock(bytes.AsSpan(0, (int)size), false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(bytes);
        }
    }

    public TableBuildResult Finish()
    {
        RequireWritable();
        if (EntryCount == 0)
        {
            throw new InvalidOperationException("A table must contain entries.");
        }
        try
        {
            FlushData();
            if (_pending.HasValue)
            {
                var successor = new ArrayBufferWriter<byte>();
                IndexKeys.WriteSuccessor(_options.Comparer, _last, successor);
                AddIndex(successor.WrittenSpan, _pending.Value);
                _pending = null;
            }
            var meta = new BlockBuilder(1);
            void Meta(ReadOnlySpan<byte> name, TableBlockHandle handle)
            {
                Span<byte> bytes = stackalloc byte[20];
                int length = handle.Encode(bytes);
                meta.Add(name, bytes[..length]);
            }
            if (_keyFilter != null)
            {
                Meta(TableFormat.KeyFilterName, WriteFilter(_keyFilter));
            }
            if (_prefixFilter != null)
            {
                Meta(TableFormat.PrefixFilterName, WriteFilter(_prefixFilter));
            }
            var properties = new TableProperties
            {
                ComparerName = _options.Comparer.UserComparer.Name,
                CompressorName = BlockCompressors.GetName(_options.Compression),
                CreationTime = _options.CreationTime,
                DataBlocks = _dataBlocks,
                Entries = EntryCount,
                FilterBitsPerKey = _keyFilter == null ? 0 : _options.BloomBitsPerKey,
                LargestKey = _last,
                LargestSequence = _largestSequence,
                SmallestKey = _smallest,
                SmallestSequence = _smallestSequence,
                RawKeyBytes = _rawKeys,
                RawValueBytes = _rawValues,
                Tombstones = _tombstones,
                PrefixExtractorName = _prefixFilter == null ? null : _options.PrefixExtractor!.Name,
            };
            var propertyBlock = new BlockBuilder(1);
            properties.WriteTo(propertyBlock);
            Meta(TableFormat.PropertiesName, WriteBlock(propertyBlock.Finish(), false));
            TableBlockHandle metaHandle = WriteBlock(meta.Finish(), false);
            TableBlockHandle indexHandle = WriteBlock(_index.Finish(), false);
            Span<byte> footer = stackalloc byte[52];
            new TableFooter(metaHandle, indexHandle).Encode(footer);
            Write(footer);
            _file.FlushToDisk();
            _finished = true;
            return new(FileSize, EntryCount, _dataBlocks, _smallest.ToArray(), _last.ToArray(), _smallestSequence, _largestSequence);
        }
        catch
        {
            IsFaulted = true;
            throw;
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _data.Reset();
        _index.Reset();
    }
}
