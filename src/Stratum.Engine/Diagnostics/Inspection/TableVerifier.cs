using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Stratum.Engine.Primitives;
using Stratum.Engine.Primitives.Comparers;
using Stratum.Engine.SSTable;

namespace Stratum.Engine.Diagnostics.Inspection;

/// <summary>
/// One verification pass over an inspected table. Checks every block trailer, decodes every non-filter block, and
/// checks key order, index separators, filters and properties against the decoded data. Continues past damaged
/// blocks. Single use.
/// </summary>
internal sealed class TableVerifier
{
    /// <summary>A block trailer checksum does not match or the block cannot be read.</summary>
    internal const string ChecksumMismatch = "block-checksum-mismatch";

    /// <summary>A block trailer records an unknown codec.</summary>
    internal const string UnknownCompression = "block-unknown-compression";

    /// <summary>A compressed block does not decompress to its declared size.</summary>
    internal const string DecompressionFailed = "block-decompression-failed";

    /// <summary>The decoded contents of a block violate the block format.</summary>
    internal const string StructureInvalid = "block-structure-invalid";

    /// <summary>An index separator is not within [last key of its block, first key of the next block).</summary>
    internal const string SeparatorOutOfRange = "index-separator-out-of-range";

    /// <summary>A data block does not start after the last key of the previous data block.</summary>
    internal const string KeyOrderViolation = "key-order-violation";

    /// <summary>A recorded property differs from the value computed from the data blocks.</summary>
    internal const string PropertiesMismatch = "properties-mismatch";

    /// <summary>The key filter rejects a key that is present.</summary>
    internal const string KeyFilterFalseNegative = "key-filter-false-negative";

    /// <summary>The prefix filter rejects a prefix that is present.</summary>
    internal const string PrefixFilterFalseNegative = "prefix-filter-false-negative";

    /// <summary>A block's stored size exceeds the limit of its kind.</summary>
    internal const string SizeExceedsLimit = "block-size-exceeds-limit";

    /// <summary>The footer or a metadata block differs from the bytes decoded at open.</summary>
    internal const string MetadataChanged = "metadata-changed";

    /// <summary>The file length differs from the length captured at open.</summary>
    internal const string FileLengthChanged = "file-length-changed";

    private readonly TableInspection _owner;
    private readonly TableReader _reader;
    private readonly InternalKeyComparer _comparer;
    private readonly List<InspectionFinding> _findings = [];
    private readonly byte[] _previousKey = new byte[InternalKey.MaxUserKeyLength + InternalKey.TrailerSize];
    private int _previousLength = -1;
    private ulong _entries, _tombstones, _rawKeys, _rawValues;
    private ulong _smallestSequence = ulong.MaxValue, _largestSequence;
    private byte[]? _smallestKey, _largestKey;

    /// <summary>Initializes a pass.</summary>
    /// <param name="owner">The live inspection.</param>
    public TableVerifier(TableInspection owner)
    {
        _owner = owner;
        _reader = owner.Reader;
        _comparer = owner.Comparer;
    }

    /// <summary>Runs the pass.</summary>
    /// <param name="ct">A token observed between blocks.</param>
    /// <returns>The report; incomplete only when <paramref name="ct"/> was canceled.</returns>
    public VerifyReport Run(CancellationToken ct)
    {
        long length = _owner.CurrentFileLength;
        if (length != _reader.FileLength)
        {
            Add(FileLengthChanged, 0, Math.Max(length, _reader.FileLength),
                $"File length is {length} byte(s); {_reader.FileLength} byte(s) were captured at open.");
        }

        VerifyFooter();
        bool complete = VerifyDataBlocks(ct) && VerifyOtherBlocks(ct);
        bool valid = true;
        foreach (InspectionFinding finding in _findings)
        {
            valid &= finding.Severity != FindingSeverity.Error;
        }

        return new VerifyReport(complete, valid, 1, _reader.FileLength, 0, _findings.AsReadOnly());
    }

    private void VerifyFooter()
    {
        Span<byte> current = stackalloc byte[TableFormat.FooterSize];
        long offset = _reader.FileLength - TableFormat.FooterSize;
        if (!BlockExtent.ReadFully(_owner.File, current, offset) || !current.SequenceEqual(_owner.CapturedFooter))
        {
            Add(MetadataChanged, offset, TableFormat.FooterSize, "The footer differs from the footer decoded at open.");
        }
    }

    private bool VerifyDataBlocks(CancellationToken ct)
    {
        ReadOnlySpan<TableBlockHandle> handles = _owner.DataHandles;
        ReadOnlySpan<IndexEntry> index = _owner.IndexEntries;
        TableBlockHandle indexHandle = _reader.Footer.Index;
        bool allRead = true;
        byte[]? previousSeparator = null;
        for (int i = 0; i < handles.Length; i++)
        {
            if (ct.IsCancellationRequested)
            {
                return false;
            }

            TableBlockHandle handle = handles[i];
            ReadOnlySpan<byte> separator = index[i].Separator.Span;
            if (!CheckExtent(handle, BlockKind.Data, out _) || !TryReadData(handle, i, out byte[]? first, out byte[]? last))
            {
                allRead = false;
                previousSeparator = null;
                continue;
            }

            if (previousSeparator != null && _comparer.Compare(previousSeparator, first) >= 0)
            {
                Add(SeparatorOutOfRange, indexHandle, $"Separator {i - 1} is not before the first key of data block {i}.");
            }

            if (_comparer.Compare(separator, last) < 0)
            {
                Add(SeparatorOutOfRange, indexHandle, $"Separator {i} is before the last key of data block {i}.");
            }

            previousSeparator = index[i].Separator.ToArray();
        }

        if (_reader.Properties.DataBlocks != (ulong)handles.Length)
        {
            Mismatch("data block count", _reader.Properties.DataBlocks, (ulong)handles.Length);
        }

        if (allRead)
        {
            CompareProperties();
        }

        return true;
    }

    private bool VerifyOtherBlocks(CancellationToken ct)
    {
        ReadOnlySpan<BlockDescription> blocks = _owner.BlockList;
        ReadOnlySpan<ulong> captured = _owner.CapturedHashes;
        for (int i = 0; i < blocks.Length; i++)
        {
            if (ct.IsCancellationRequested)
            {
                return false;
            }

            BlockDescription block = blocks[i];
            var handle = new TableBlockHandle(block.Handle.Offset, block.Handle.Size);
            if (block.Kind != BlockKind.Data && CheckExtent(handle, block.Kind, out ulong hash) && hash != captured[i])
            {
                // The open-time decoded metadata drives every other check; changed bytes are not trusted silently.
                Add(MetadataChanged, handle, $"{block.Kind} block differs from the contents decoded at open.");
            }
        }

        return true;
    }

    private bool CheckExtent(TableBlockHandle handle, BlockKind kind, out ulong hash)
    {
        ExtentCheck check = BlockExtent.Check(_owner.File, _reader.FileLength - TableFormat.FooterSize, handle, kind);
        hash = check.ContentHash;
        switch (check.Status)
        {
            case ExtentStatus.Valid:
                return true;
            case ExtentStatus.UnknownCompression:
                Add(UnknownCompression, handle, string.Create(CultureInfo.InvariantCulture,
                    $"{kind} block records unknown codec {check.CompressionByte}."));
                return false;
            case ExtentStatus.SizeExceedsLimit:
                Add(SizeExceedsLimit, handle, string.Create(CultureInfo.InvariantCulture,
                    $"{kind} block stores {handle.Size} byte(s); the limit is {BlockExtent.LimitFor(kind)}."));
                return false;
            default:
                Add(ChecksumMismatch, handle, $"{kind} block checksum does not match ({check.Status}).");
                return false;
        }
    }

    private bool TryReadData(TableBlockHandle handle, int ordinal, [NotNullWhen(true)] out byte[]? first,
        [NotNullWhen(true)] out byte[]? last)
    {
        first = last = null;
        BlockBuffer buffer;
        try
        {
            buffer = _reader.ReadBlock(handle, isDataBlock: true, fillCache: false);
        }
        catch (StratumCorruptionException error)
        {
            AddBlockError(handle, error);
            return false;
        }

        try
        {
            var iterator = new BlockIterator(_comparer);
            iterator.Reset(BlockReader.Open(buffer.Memory, _reader.FileName, (long)handle.Offset));
            long keyMisses = 0, prefixMisses = 0;
            IPrefixExtractor? extractor = _reader.PrefixFilter != null ? _owner.PrefixExtractor : null;
            for (iterator.SeekToFirst(); iterator.IsValid; iterator.Next())
            {
                ReadOnlySpan<byte> key = iterator.Key;
                if (first == null)
                {
                    first = key.ToArray();
                    if (_previousLength >= 0 && _comparer.Compare(_previousKey.AsSpan(0, _previousLength), key) >= 0)
                    {
                        Add(KeyOrderViolation, handle, string.Create(CultureInfo.InvariantCulture,
                            $"Data block {ordinal} does not start after the last key of the preceding data block."));
                    }
                }

                ReadOnlySpan<byte> userKey = InternalKey.Parse(key, out ulong sequence, out EntryType type);
                Account(key, iterator.Value.Length, sequence, type);
                if (_reader.KeyFilter is { } keyFilter && !keyFilter.MayContain(userKey))
                {
                    keyMisses++;
                }

                if (extractor != null && extractor.InDomain(userKey)
                    && !_reader.PrefixFilter!.MayContain(extractor.ExtractPrefix(userKey)))
                {
                    prefixMisses++;
                }

                key.CopyTo(_previousKey);
                _previousLength = key.Length;
            }

            first ??= [];
            last = _previousKey.AsSpan(0, _previousLength).ToArray();
            ReportMisses(KeyFilterFalseNegative, _reader.KeyFilterHandle, keyMisses, ordinal, "key");
            ReportMisses(PrefixFilterFalseNegative, _reader.PrefixFilterHandle, prefixMisses, ordinal, "prefix");
            return true;
        }
        finally
        {
            buffer.Release();
        }
    }

    private void Account(ReadOnlySpan<byte> key, int valueLength, ulong sequence, EntryType type)
    {
        _entries++;
        _rawKeys += (ulong)key.Length;
        _rawValues += (ulong)valueLength;
        if (type == EntryType.Delete)
        {
            _tombstones++;
        }

        _smallestSequence = Math.Min(_smallestSequence, sequence);
        _largestSequence = Math.Max(_largestSequence, sequence);
        _smallestKey ??= key.ToArray();
        if (_largestKey == null || _largestKey.Length != key.Length)
        {
            _largestKey = new byte[key.Length];
        }

        key.CopyTo(_largestKey);
    }

    private void ReportMisses(string code, TableBlockHandle? filter, long misses, int ordinal, string kind)
    {
        if (misses > 0 && filter is { } handle)
        {
            Add(code, handle, string.Create(CultureInfo.InvariantCulture,
                $"The {kind} filter rejects {misses} present entr{(misses == 1 ? "y" : "ies")} of data block {ordinal}."));
        }
    }

    private void CompareProperties()
    {
        TableProperties properties = _reader.Properties;
        Mismatch("entry count", properties.Entries, _entries);
        Mismatch("tombstone count", properties.Tombstones, _tombstones);
        Mismatch("raw key bytes", properties.RawKeyBytes, _rawKeys);
        Mismatch("raw value bytes", properties.RawValueBytes, _rawValues);
        Mismatch("smallest sequence", properties.SmallestSequence, _smallestSequence);
        Mismatch("largest sequence", properties.LargestSequence, _largestSequence);
        if (!properties.SmallestKey.AsSpan().SequenceEqual(_smallestKey))
        {
            Add(PropertiesMismatch, _reader.PropertiesHandle, "The recorded smallest key differs from the first key.");
        }

        if (!properties.LargestKey.AsSpan().SequenceEqual(_largestKey))
        {
            Add(PropertiesMismatch, _reader.PropertiesHandle, "The recorded largest key differs from the last key.");
        }
    }

    private void Mismatch(string name, ulong recorded, ulong actual)
    {
        if (recorded != actual)
        {
            Add(PropertiesMismatch, _reader.PropertiesHandle, string.Create(CultureInfo.InvariantCulture,
                $"The recorded {name} is {recorded}; the data blocks yield {actual}."));
        }
    }

    private void AddBlockError(TableBlockHandle handle, StratumCorruptionException error)
    {
        string code = error.InnerException is BlockDecodeException ? DecompressionFailed : StructureInvalid;
        Add(code, handle, $"{_owner.KindOf(handle)} block is damaged: {error.Message}");
    }

    private void Add(string code, TableBlockHandle handle, string message) =>
        Add(code, (long)handle.Offset, (long)handle.Size + TableFormat.BlockTrailerSize, message);

    private void Add(string code, long offset, long length, string message) =>
        _findings.Add(new InspectionFinding(FindingSeverity.Error, code, _reader.FileName, offset, length, message));
}
