using Stratum.Studio.Services.Sessions;
using Stratum.Studio.Services.Threading;

namespace Stratum.Studio.Services.Snapshots;

internal sealed class SnapshotService(IDatabaseAccess access, IUiDispatcher dispatcher) : ISnapshotService
{
    private readonly Dictionary<SnapshotId, SnapshotLease> _handles = [];
    private long _nextId;
    public IReadOnlyList<SnapshotInfo> Snapshots { get; private set; } = [];
    public event EventHandler? Changed;

    public async Task<SnapshotInfo> AcquireAsync(string label, CancellationToken cancellationToken = default)
    {
        long sessionId = access.SessionId;
        Snapshot snapshot;
        try { snapshot = await access.RunAsync((database, _) => database.AcquireSnapshot(), cancellationToken); }
        catch (StratumException error) { throw new DatabaseOperationException(error.Message, error); }
        if (sessionId != access.SessionId) { await Task.Run(snapshot.Dispose, CancellationToken.None); throw new SessionClosedException(); }
        SnapshotId id = new(++_nextId);
        SnapshotInfo info = new(id, string.IsNullOrWhiteSpace(label) ? $"snapshot {id.Value}" : label.Trim(), snapshot.Sequence, snapshot.CreatedAt, 0) { SessionId = sessionId };
        SnapshotLease lease = new(snapshot, info, this, access, dispatcher);
        access.Register(lease);
        await dispatcher.InvokeAsync(() => { _handles.Add(id, lease); Publish(); });
        return info;
    }

    public async Task ReleaseAsync(SnapshotId id, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_handles.TryGetValue(id, out SnapshotLease? lease))
        {
            await dispatcher.InvokeAsync(() => { lease.Released = true; Publish(); });
            if (lease.Info.ExplorerCount == 0) { await lease.DisposeAsync(); }
        }
    }

    internal SnapshotLease Retain(SnapshotId id)
    {
        if (!_handles.TryGetValue(id, out SnapshotLease? lease) || lease.Released) { throw new InvalidOperationException("The snapshot has been released."); }
        lease.Info = lease.Info with { ExplorerCount = lease.Info.ExplorerCount + 1 };
        Publish();
        return lease;
    }

    internal async ValueTask DropAsync(SnapshotLease lease)
    {
        await dispatcher.InvokeAsync(() => { lease.Info = lease.Info with { ExplorerCount = Math.Max(0, lease.Info.ExplorerCount - 1) }; Publish(); });
        if (lease.Released && lease.Info.ExplorerCount == 0) { await lease.DisposeAsync(); }
    }

    private void Publish()
    {
        Snapshots = _handles.Values.Where(lease => !lease.Released).Select(lease => lease.Info).OrderBy(info => info.Sequence).ThenBy(info => info.Id.Value).ToArray();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    internal sealed class SnapshotLease(Snapshot handle, SnapshotInfo info, SnapshotService owner, IDatabaseAccess access, IUiDispatcher dispatcher) : IAsyncDisposable
    {
        private int _disposed;
        public Snapshot Handle { get; } = handle;
        public SnapshotInfo Info { get; set; } = info;
        public bool Released { get; set; }
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) { return; }
            await Task.Run(Handle.Dispose);
            access.Unregister(this);
            await dispatcher.InvokeAsync(() => { owner._handles.Remove(Info.Id); owner.Publish(); });
        }
    }
}
