namespace Stratum.Studio.Services.Engine;

internal sealed class EngineEventHub : IEngineEventListener
{
    private readonly object _gate = new();
    private readonly Dictionary<ulong, RunningJob> _jobs = [];
    private ulong _lastId;
    private long _observed;
    private long _dropped;
    public event Action<EngineEvent>? Received;
    public long Observed { get { lock (_gate) { return _observed; } } }
    public long Dropped { get { lock (_gate) { return _dropped; } } }
    public IReadOnlyList<RunningJob> Jobs { get { lock (_gate) { return _jobs.Values.ToArray(); } } }

    public void Reset()
    {
        lock (_gate) { _lastId = 0; _observed = 0; _dropped = 0; _jobs.Clear(); }
    }

    public void OnEvent(EngineEvent value)
    {
        lock (_gate)
        {
            _observed++;
            if (value.Id > _lastId + 1) { _dropped += checked((long)(value.Id - _lastId - 1)); }
            _lastId = value.Id;
            if (value.Job is { } job)
            {
                if (value.Kind is EngineEventKind.FlushBegin or EngineEventKind.CompactionBegin)
                {
                    _jobs[job.JobId] = new(job.JobId, value.Kind == EngineEventKind.FlushBegin ? EngineJobKind.Flush : EngineJobKind.Compaction,
                        job.Inputs.Count == 0 ? null : job.Inputs.Min(file => file.Level),
                        job.Inputs.Count == 0 ? 0 : Math.Min(6, job.Inputs.Max(file => file.Level) + (job.Inputs.Min(file => file.Level) == job.Inputs.Max(file => file.Level) ? 1 : 0)), value.Timestamp, job.InputBytes);
                }
                else { _jobs.Remove(job.JobId); }
            }
        }
        Received?.Invoke(value);
    }
}
