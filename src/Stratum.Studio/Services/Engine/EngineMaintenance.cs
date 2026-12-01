using Stratum.Studio.Services.Sessions;

namespace Stratum.Studio.Services.Engine;

internal sealed class EngineMaintenance(IDatabaseAccess access) : IEngineMaintenance
{
    public Task<MaintenanceOutcome> FlushAsync(CancellationToken cancellationToken = default) => ExecuteAsync(async (db, ct) => await db.FlushAsync(ct), cancellationToken);
    public Task<MaintenanceOutcome> CompactRangeAsync(ReadOnlyMemory<byte>? start, ReadOnlyMemory<byte>? end, CancellationToken cancellationToken = default) => ExecuteAsync(async (db, ct) => await db.CompactRangeAsync(start, end, ct), cancellationToken);
    private async Task<MaintenanceOutcome> ExecuteAsync(Func<StratumDb, CancellationToken, ValueTask> work, CancellationToken cancellationToken)
    {
        if (access.SessionId == 0) { return new(false, "No database is open."); }
        if (access.IsReadOnly) { return new(false, "The database is open read-only."); }
        try { return await access.RunAsync(async (db, ct) => { await work(db, ct); return new MaintenanceOutcome(true, null); }, cancellationToken); }
        catch (Exception error) when (error is StratumException or IOException or OperationCanceledException or SessionClosedException) { return new(false, error.Message); }
    }
}
