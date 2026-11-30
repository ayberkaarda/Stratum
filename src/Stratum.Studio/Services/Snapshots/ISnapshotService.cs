namespace Stratum.Studio.Services.Snapshots;

internal readonly record struct SnapshotId(long Value);
internal sealed record SnapshotInfo(SnapshotId Id, string Label, ulong Sequence, DateTimeOffset AcquiredAt, int ExplorerCount)
{
    public long SessionId { get; init; }
}
internal interface ISnapshotService
{
    IReadOnlyList<SnapshotInfo> Snapshots { get; }
    event EventHandler? Changed;
    Task<SnapshotInfo> AcquireAsync(string label, CancellationToken cancellationToken = default);
    Task ReleaseAsync(SnapshotId id, CancellationToken cancellationToken = default);
}
