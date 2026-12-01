
namespace Stratum.Studio.Services.Inspection;

internal enum LogFileRole { ActiveWal, ImmutableWal, Manifest, Standalone }
internal enum FragmentKind { Full, First, Middle, Last, TornTail, Padding }
internal sealed record LogFileItem(string FilePath, string FileName, LogKind Kind, LogFileRole Role, ulong? Number, long Bytes, ulong? FlushJobId);
internal sealed record LogFragment(long Offset, int Length, FragmentKind Kind);
internal sealed record LogRecordInfo(int Ordinal, long Offset, long PhysicalBytes, ChecksumStatus Checksum, bool TornTail,
    ulong? FirstSequence, int EntryCount, IReadOnlyList<LogFragment> Fragments, IReadOnlyList<FindingInfo> Findings);
internal sealed record LogBlockSegment(int Block, int Start, int Length, FragmentKind Kind, int? RecordOrdinal);
internal sealed record LogEntryInfo(int Ordinal, EntryType Type, ReadOnlyMemory<byte> Key, ReadOnlyMemory<byte> Value, ulong Sequence);
internal sealed record VersionEditInfo(bool IsSnapshot, IReadOnlyList<(int Level, ulong Number, long Bytes)> Added,
    IReadOnlyList<(int Level, ulong Number)> Removed, ulong? LogNumber, ulong? LastSequence, ulong? NextFileNumber,
    string? ComparerName, string? PrefixExtractorName);
internal sealed record LogOverview(long InspectionId, LogFileItem File, long CapturedBytes, IReadOnlyList<LogRecordInfo> Records,
    IReadOnlyList<LogBlockSegment> BlockMap, IReadOnlyList<FindingInfo> Findings, long? DiscardOffset, long DiscardBytes, bool RecordsTruncated);
internal interface ILogInspector
{
    Task<IReadOnlyList<LogFileItem>> ListLiveAsync(CancellationToken cancellationToken = default);
    Task<InspectionOutcome<ILogInspectionSession>> OpenLiveAsync(LogFileItem file, CancellationToken cancellationToken = default);
    Task<InspectionOutcome<ILogInspectionSession>> OpenFileAsync(string path, CancellationToken cancellationToken = default);
}
internal interface ILogInspectionSession : IAsyncDisposable
{
    LogOverview Overview { get; }
    Task<IReadOnlyList<LogEntryInfo>> ReadEntriesAsync(int recordOrdinal, CancellationToken cancellationToken = default);
    Task<VersionEditInfo?> ReadVersionEditAsync(int recordOrdinal, CancellationToken cancellationToken = default);
    Task<VerifyResult> VerifyAsync(CancellationToken cancellationToken = default);
}

