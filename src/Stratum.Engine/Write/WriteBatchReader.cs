using Stratum.Engine.Primitives;

namespace Stratum.Engine.Write;

/// <summary>
/// A forward, allocation-free decoder over the entries of a WriteBatch representation (FORMAT.md 6.2).
/// </summary>
/// <remarks>
/// The reader checks entry structure (tags, slice lengths, entry count and trailing bytes) but not the header sequence
/// rules, so it also decodes a batch whose sequence is not yet assigned. Persisted payloads must pass
/// <see cref="WriteBatchFormat.Validate"/> before any entry is applied. Returned spans alias the representation.
/// </remarks>
internal ref struct WriteBatchReader
{
    private readonly ReadOnlySpan<byte> _representation;
    private int _offset;
    private uint _read;

    /// <summary>Initializes a reader positioned before entry 0.</summary>
    /// <param name="representation">The representation, header included.</param>
    /// <exception cref="ArgumentException"><paramref name="representation"/> is shorter than the header.</exception>
    public WriteBatchReader(ReadOnlySpan<byte> representation)
    {
        WriteBatchFormat.ReadHeader(representation, out ulong firstSequence, out uint count);
        _representation = representation;
        _offset = WriteBatchFormat.HeaderLength;
        FirstSequence = firstSequence;
        Count = count;
        Status = WriteBatchStatus.Valid;
    }

    /// <summary>Gets the first sequence declared by the header.</summary>
    public ulong FirstSequence { get; }

    /// <summary>Gets the entry count declared by the header.</summary>
    public uint Count { get; }

    /// <summary>Gets the zero-based index of the next entry, which equals the number of entries decoded so far.</summary>
    public readonly uint Index => _read;

    /// <summary>
    /// Gets <see cref="WriteBatchStatus.Valid"/> while decoding succeeds and after a clean end, or the structural
    /// violation that stopped decoding.
    /// </summary>
    public WriteBatchStatus Status { get; private set; }

    /// <summary>Decodes the next entry.</summary>
    /// <param name="type">The entry type.</param>
    /// <param name="key">The user key.</param>
    /// <param name="value">The value; empty for <see cref="EntryType.Delete"/>.</param>
    /// <returns><see langword="true"/> when an entry was decoded; <see langword="false"/> at the end of the entries or
    /// on a violation, which <see cref="Status"/> then reports.</returns>
    public bool TryReadNext(out EntryType type, out ReadOnlySpan<byte> key, out ReadOnlySpan<byte> value)
    {
        type = default;
        key = default;
        value = default;
        if (Status != WriteBatchStatus.Valid)
        {
            return false;
        }

        if (_read == Count)
        {
            if (_offset != _representation.Length)
            {
                Status = WriteBatchStatus.TrailingBytes;
            }

            return false;
        }

        if (_offset == _representation.Length)
        {
            Status = WriteBatchStatus.MissingEntries;
            return false;
        }

        byte tag = _representation[_offset];
        if (tag > (byte)EntryType.Put)
        {
            Status = WriteBatchStatus.InvalidTag;
            return false;
        }

        int offset = _offset + 1;
        VarintStatus keyStatus = Varint.TryReadSlice(
            _representation[offset..], InternalKey.MaxUserKeyLength, out ReadOnlySpan<byte> decodedKey, out int consumed);
        if (keyStatus != VarintStatus.Success)
        {
            Status = Map(keyStatus, WriteBatchStatus.InvalidKeyLength);
            return false;
        }

        if (decodedKey.IsEmpty)
        {
            Status = WriteBatchStatus.InvalidKeyLength;
            return false;
        }

        offset += consumed;
        ReadOnlySpan<byte> decodedValue = default;
        if (tag == (byte)EntryType.Put)
        {
            VarintStatus valueStatus = Varint.TryReadSlice(
                _representation[offset..], WriteBatchFormat.MaxValueLength, out decodedValue, out consumed);
            if (valueStatus != VarintStatus.Success)
            {
                Status = Map(valueStatus, WriteBatchStatus.InvalidValueLength);
                return false;
            }

            offset += consumed;
        }

        _offset = offset;
        _read++;
        type = (EntryType)tag;
        key = decodedKey;
        value = decodedValue;
        return true;
    }

    private static WriteBatchStatus Map(VarintStatus status, WriteBatchStatus outOfRange) => status switch
    {
        VarintStatus.Truncated => WriteBatchStatus.Truncated,
        VarintStatus.LengthOutOfRange => outOfRange,
        _ => WriteBatchStatus.MalformedLength,
    };
}
