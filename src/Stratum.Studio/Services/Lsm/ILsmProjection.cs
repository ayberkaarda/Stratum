
namespace Stratum.Studio.Services.Lsm;

internal enum JobSpanKind { Flush, Compaction, Slowdown, Stopped }
internal sealed record JobSpan(JobSpanKind Kind, ulong? JobId, DateTimeOffset Start, DateTimeOffset? End, JobStatus? Status, string Detail);
internal sealed record EngineEventItem(ulong Id, DateTimeOffset Timestamp, EngineEventKind Kind, string Detail);
internal interface ILsmProjection
{
    string? LastError => null;
    LsmTreeModel? Current { get; }
    bool IsLive { get; set; }
    IReadOnlyList<JobSpan> History { get; }
    IReadOnlyList<EngineEventItem> RecentEvents { get; }
    long EventsObserved { get; }
    long EventsDropped { get; }
    event EventHandler? Changed;
    Task RefreshAsync(CancellationToken cancellationToken = default);
}


