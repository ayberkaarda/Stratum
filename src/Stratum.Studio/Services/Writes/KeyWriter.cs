using Stratum.Studio.Services.Sessions;

namespace Stratum.Studio.Services.Writes;

internal sealed class KeyWriter(IDatabaseAccess access, Func<StratumDb, WriteBatch, WriteOptions, CancellationToken, ValueTask>? submit = null) : IKeyWriter
{
    public Task<WriteOutcome> PutAsync(ReadOnlyMemory<byte> key, ReadOnlyMemory<byte> value, SyncMode? sync = null, CancellationToken cancellationToken = default) =>
        ApplyBatchAsync([new(BatchOperationKind.Put, key, value)], sync, cancellationToken);
    public Task<WriteOutcome> DeleteAsync(ReadOnlyMemory<byte> key, SyncMode? sync = null, CancellationToken cancellationToken = default) =>
        ApplyBatchAsync([new(BatchOperationKind.Delete, key, ReadOnlyMemory<byte>.Empty)], sync, cancellationToken);

    public async Task<WriteOutcome> ApplyBatchAsync(IReadOnlyList<BatchOperation> operations, SyncMode? sync = null, CancellationToken cancellationToken = default)
    {
        if (access.SessionId == 0) { return new(false, WriteFailureKind.NoSession, "No database is open.", 0); }
        if (access.IsReadOnly) { return new(false, WriteFailureKind.ReadOnly, "The database is read-only.", 0) { SessionId = access.SessionId }; }
        long id = access.SessionId;
        bool committed = false;
        bool submitted = false;
        try
        {
            ulong sequence = await access.RunAsync<ulong>(async (database, token) =>
            {
                using WriteBatch batch = new();
                foreach (BatchOperation operation in operations)
                {
                    token.ThrowIfCancellationRequested();
                    if (operation.Kind == BatchOperationKind.Put) { batch.Put(operation.Key.Span, operation.Value.Span); }
                    else { batch.Delete(operation.Key.Span); }
                }
                token.ThrowIfCancellationRequested();
                submitted = true;
                WriteOptions options = new() { SyncMode = sync };
                if (submit is null) { await database.WriteAsync(batch, options, token).ConfigureAwait(false); }
                else { await submit(database, batch, options, token).ConfigureAwait(false); }
                committed = true;
                return database.GetStats().VisibleSequence;
            }, cancellationToken);
            return new(true, null, id == access.SessionId ? null : "Write committed; the database session changed.", sequence) { SessionId = id, SessionChanged = id != access.SessionId };
        }
        catch (Exception error) when (error is SessionClosedException or StratumException or IOException or ArgumentException or OperationCanceledException)
        {
            if (committed) { return new(true, null, "Write committed; the database session changed before statistics were read.", 0) { SessionId = id, SessionChanged = true }; }
            if (submitted && error is OperationCanceledException)
            {
                return new(false, WriteFailureKind.OutcomeUnknown, "Write outcome unknown — may be durable. Reopen and verify before retrying.", 0) { SessionId = id, SessionChanged = id != access.SessionId };
            }
            WriteFailureKind kind = error switch
            {
                SessionClosedException => WriteFailureKind.NoSession,
                OperationCanceledException => WriteFailureKind.Canceled,
                ArgumentException => WriteFailureKind.TooLarge,
                StratumException { Code: StratumErrorCode.ReadOnly } => WriteFailureKind.ReadOnly,
                StratumException { Code: StratumErrorCode.BackgroundFailure } => WriteFailureKind.BackgroundFailure,
                _ => WriteFailureKind.Io,
            };
            return new(false, kind, error.Message, 0) { SessionId = id };
        }
    }
}
