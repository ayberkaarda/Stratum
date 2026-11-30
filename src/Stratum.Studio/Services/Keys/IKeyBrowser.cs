using Stratum.Studio.Services.Snapshots;

namespace Stratum.Studio.Services.Keys;

internal enum KeyScanMode { Range, Prefix, Seek }
internal enum PageDirection { Forward, Backward }
internal sealed record KeyQuery(KeyScanMode Mode, ReadOnlyMemory<byte>? LowerBound, ReadOnlyMemory<byte>? UpperBound,
    ReadOnlyMemory<byte>? Prefix, ReadOnlyMemory<byte>? SeekKey)
{
    public static KeyQuery All { get; } = new(KeyScanMode.Range, null, null, null, null);
}
internal sealed record KeyRow(long? Ordinal, ReadOnlyMemory<byte> Key, ulong Sequence, int ValueSize, ReadOnlyMemory<byte> ValuePreview);
internal sealed record KeyPage(long BrowseId, long RequestId, int? PageNumber, IReadOnlyList<KeyRow> Rows, bool HasPrevious, bool HasNext, PageDirection Direction)
{
    public long SessionId { get; init; }
}
internal sealed record KeyBrowseStats(int CachedPages, int? FirstCachedPage, int? LastCachedPage, long DecodedKeys, TimeSpan? IteratorMoveMedian);
internal sealed record ValueRecord(ReadOnlyMemory<byte> Key, ReadOnlyMemory<byte> Value, ulong Sequence, ulong ViewSequence)
{
    public long SessionId { get; init; }
}
internal interface IKeyBrowser
{
    Task<IKeyBrowseSession> StartAsync(KeyQuery query, SnapshotId? snapshot, int pageSize, CancellationToken cancellationToken = default);
}
internal interface IKeyBrowseSession : IAsyncDisposable
{
    long BrowseId { get; }
    KeyQuery Query { get; }
    SnapshotId? Snapshot { get; }
    ulong ViewSequence { get; }
    int PageSize { get; }
    KeyBrowseStats Stats { get; }
    Task<KeyPage> FirstAsync(CancellationToken cancellationToken = default);
    Task<KeyPage> LastAsync(CancellationToken cancellationToken = default);
    Task<KeyPage> NextAsync(CancellationToken cancellationToken = default);
    Task<KeyPage> PreviousAsync(CancellationToken cancellationToken = default);
    Task<KeyPage> SeekAsync(ReadOnlyMemory<byte> target, CancellationToken cancellationToken = default);
    Task<ValueRecord?> ReadValueAsync(ReadOnlyMemory<byte> key, CancellationToken cancellationToken = default);
}
