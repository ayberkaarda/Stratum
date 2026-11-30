namespace Stratum;

/// <summary>
/// Location of a block inside a table file.
/// </summary>
/// <param name="Offset">The file offset of the stored block bytes.</param>
/// <param name="Size">The stored size in bytes, excluding the five-byte block trailer.</param>
public sealed record BlockHandle(ulong Offset, ulong Size);

/// <summary>
/// The decoded fixed-size footer of a table file.
/// </summary>
/// <param name="FormatVersion">The table format version.</param>
/// <param name="Magic">The table magic number.</param>
/// <param name="Index">The location of the index block.</param>
/// <param name="Metaindex">The location of the metaindex block.</param>
public sealed record SstFooter(uint FormatVersion, ulong Magic, BlockHandle Index, BlockHandle Metaindex);

/// <summary>
/// One entry of a table index block.
/// </summary>
/// <param name="Separator">The separator internal key: at or after the last key of the block and before the first key
/// of the next block.</param>
/// <param name="Block">The location of the data block.</param>
public sealed record IndexEntry(ReadOnlyMemory<byte> Separator, BlockHandle Block);

/// <summary>
/// Description of one block of a table file.
/// </summary>
/// <param name="Handle">The location of the block.</param>
/// <param name="Kind">The block kind.</param>
/// <param name="Compression">The codec recorded in the block trailer; <see cref="BlockCompression.None"/> when the
/// recorded codec is unknown.</param>
/// <param name="StoredBytes">The stored size in bytes, excluding the block trailer.</param>
/// <param name="UncompressedBytes">The uncompressed contents size in bytes, or 0 when it cannot be determined.</param>
/// <param name="Checksum">The outcome of the block trailer check.</param>
public sealed record BlockDescription(
    BlockHandle Handle,
    BlockKind Kind,
    BlockCompression Compression,
    long StoredBytes,
    long UncompressedBytes,
    ChecksumStatus Checksum)
{
    /// <summary>
    /// Gets the ratio of uncompressed to stored bytes: 1 for an uncompressed block, above 1 when compression saved
    /// space, and 0 when <see cref="StoredBytes"/> is 0.
    /// </summary>
    public double CompressionRatio => StoredBytes == 0 ? 0 : (double)UncompressedBytes / StoredBytes;
}

/// <summary>
/// The decoded properties block of a table file.
/// </summary>
/// <param name="Entries">The number of entries.</param>
/// <param name="Tombstones">The number of deletion entries.</param>
/// <param name="SmallestInternalKey">The smallest internal key.</param>
/// <param name="LargestInternalKey">The largest internal key.</param>
/// <param name="SmallestSequence">The smallest entry sequence.</param>
/// <param name="LargestSequence">The largest entry sequence.</param>
/// <param name="RawKeyBytes">The sum of the internal key lengths.</param>
/// <param name="RawValueBytes">The sum of the value lengths.</param>
/// <param name="ComparerName">The identity of the comparer that ordered the keys.</param>
/// <param name="CompressorName">The configured codec name: <c>none</c>, <c>deflate</c> or <c>zstd</c>.</param>
/// <param name="PrefixExtractorName">The identity of the prefix extractor, or <see langword="null"/> when the table
/// has no prefix filter.</param>
/// <param name="CreatedAt">The creation time, with millisecond precision.</param>
/// <param name="DataBlocks">The number of data blocks.</param>
/// <param name="FilterBitsPerKey">The bits per key of the key filter, or 0 when the table has no key filter.</param>
/// <param name="RawProperties">Every stored property, including unrecognized ones, by name.</param>
public sealed record SstProperties(
    ulong Entries,
    ulong Tombstones,
    ReadOnlyMemory<byte> SmallestInternalKey,
    ReadOnlyMemory<byte> LargestInternalKey,
    ulong SmallestSequence,
    ulong LargestSequence,
    ulong RawKeyBytes,
    ulong RawValueBytes,
    string ComparerName,
    string CompressorName,
    string? PrefixExtractorName,
    DateTimeOffset CreatedAt,
    ulong DataBlocks,
    int FilterBitsPerKey,
    IReadOnlyDictionary<string, ReadOnlyMemory<byte>> RawProperties);

/// <summary>
/// Description of the bloom filters of a table file. Absent filters are described with zero bits and probes.
/// </summary>
/// <param name="KeyBits">The number of bits of the key filter.</param>
/// <param name="KeyProbes">The probe count of the key filter as stored.</param>
/// <param name="PrefixBits">The number of bits of the prefix filter.</param>
/// <param name="PrefixProbes">The probe count of the prefix filter as stored.</param>
/// <param name="PrefixExtractorName">The identity of the prefix extractor recorded in the table, if any.</param>
public sealed record BloomDescription(
    long KeyBits,
    int KeyProbes,
    long PrefixBits,
    int PrefixProbes,
    string? PrefixExtractorName);

/// <summary>
/// One decoded entry of an inspected block. The memories are owned copies.
/// </summary>
/// <param name="Key">The user key for data and index blocks; the entry name for metaindex and properties blocks.</param>
/// <param name="Value">The value; for index blocks the encoded block handle.</param>
/// <param name="Sequence">The sequence of the internal key, or 0 for metaindex and properties blocks.</param>
/// <param name="Type">The type of the internal key, or <see cref="EntryType.Put"/> for metaindex and properties
/// blocks.</param>
public sealed record InspectedEntry(ReadOnlyMemory<byte> Key, ReadOnlyMemory<byte> Value, ulong Sequence, EntryType Type);
