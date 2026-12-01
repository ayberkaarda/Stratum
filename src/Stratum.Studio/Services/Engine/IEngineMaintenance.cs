namespace Stratum.Studio.Services.Engine;

internal sealed record MaintenanceOutcome(bool Succeeded, string? Message);
internal interface IEngineMaintenance
{
    Task<MaintenanceOutcome> FlushAsync(CancellationToken cancellationToken = default);
    Task<MaintenanceOutcome> CompactRangeAsync(ReadOnlyMemory<byte>? start, ReadOnlyMemory<byte>? end, CancellationToken cancellationToken = default);
}

