namespace Stratum.Studio.Services.Writes;

internal enum BatchOperationKind { Put, Delete }
internal sealed record BatchOperation(BatchOperationKind Kind, ReadOnlyMemory<byte> Key, ReadOnlyMemory<byte> Value);
internal enum WriteFailureKind { NoSession, ReadOnly, TooLarge, BackgroundFailure, Io, Canceled, OutcomeUnknown }
internal sealed record WriteOutcome(bool Succeeded, WriteFailureKind? Failure, string? Message, ulong VisibleSequenceAfter)
{
    public long SessionId { get; init; }
    public bool SessionChanged { get; init; }
}
internal interface IKeyWriter
{
    Task<WriteOutcome> PutAsync(ReadOnlyMemory<byte> key, ReadOnlyMemory<byte> value, SyncMode? sync = null, CancellationToken cancellationToken = default);
    Task<WriteOutcome> DeleteAsync(ReadOnlyMemory<byte> key, SyncMode? sync = null, CancellationToken cancellationToken = default);
    Task<WriteOutcome> ApplyBatchAsync(IReadOnlyList<BatchOperation> operations, SyncMode? sync = null, CancellationToken cancellationToken = default);
}
