
namespace Stratum.Studio.Services.Inspection;

internal enum InspectionOrigin { LiveFile, Standalone }
internal enum InspectionFailureKind { NotFound, Unsupported, Corruption, Io, NoSession, Canceled }
internal sealed record InspectionFailure(InspectionFailureKind Kind, string Message);
internal readonly record struct ByteRange(long Offset, long Length);
internal sealed record FindingInfo(FindingSeverity Severity, string Code, string FileName, long Offset, long Length, string Message);
internal sealed record VerifyResult(bool Complete, bool IsValid, long FilesChecked, long BytesChecked, long DiscardedWalBytes, IReadOnlyList<FindingInfo> Findings);
internal sealed record SstFooterInfo(uint FormatVersion, ulong Magic, bool MagicMatches, ByteRange Index, ByteRange Metaindex, ByteRange Footer);
internal sealed record SstPropertiesInfo(ulong Entries, ulong Tombstones, ReadOnlyMemory<byte> SmallestKey, ReadOnlyMemory<byte> LargestKey,
    ulong SmallestSequence, ulong LargestSequence, ulong RawKeyBytes, ulong RawValueBytes, string ComparerName, string CompressorName,
    string? PrefixExtractorName, DateTimeOffset CreatedAt, ulong DataBlocks, int FilterBitsPerKey,
    IReadOnlyList<KeyValuePair<string, ReadOnlyMemory<byte>>> Raw, int RequiredPresent, int RequiredTotal);
internal sealed record SstBlockInfo(int Ordinal, ByteRange Handle, BlockKind Kind, BlockCompression Compression, long StoredBytes,
    long UncompressedBytes, ChecksumStatus Checksum)
{ public double Ratio => StoredBytes == 0 ? 0 : UncompressedBytes / (double)StoredBytes; }
internal sealed record SstIndexEntryInfo(int Ordinal, ReadOnlyMemory<byte> Separator, ByteRange Block, int BlockOrdinal);
internal sealed record SstBloomInfo(long KeyBits, int KeyProbes, long PrefixBits, int PrefixProbes, string? PrefixExtractorName,
    double? ExpectedFalsePositiveRate);
internal sealed record SstEntryInfo(int Ordinal, ReadOnlyMemory<byte> Key, ReadOnlyMemory<byte> Value, ulong Sequence, EntryType Type);
internal sealed record SstEntryPage(int BlockOrdinal, IReadOnlyList<SstEntryInfo> Entries, bool IsComplete);
internal sealed record SstOverview(long InspectionId, string FilePath, string FileName, ulong? FileNumber, int? Level, InspectionOrigin Origin,
    long CapturedBytes, SstFooterInfo Footer, SstPropertiesInfo Properties, IReadOnlyList<SstBlockInfo> Blocks,
    IReadOnlyList<SstIndexEntryInfo> Index, SstBloomInfo Bloom);
internal sealed record InspectionOutcome<T>(T? Value, InspectionFailure? Failure) where T : class { public bool Succeeded => Value is not null; }

internal interface ISstInspector
{
    Task<InspectionOutcome<ISstInspectionSession>> OpenLiveAsync(ulong fileNumber, CancellationToken cancellationToken = default);
    Task<InspectionOutcome<ISstInspectionSession>> OpenFileAsync(string path, CancellationToken cancellationToken = default);
}
internal interface ISstInspectionSession : IAsyncDisposable
{
    SstOverview Overview { get; }
    Task<SstEntryPage> ReadBlockAsync(int blockOrdinal, int maxEntries = 512, CancellationToken cancellationToken = default);
    Task<VerifyResult> VerifyAsync(CancellationToken cancellationToken = default);
}

