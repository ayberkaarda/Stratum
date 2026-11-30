namespace Stratum.Engine.Recovery;

/// <summary>One replay finding of the open that created the database instance.</summary>
/// <param name="FileName">The relative segment name, for example <c>000003.log</c>.</param>
/// <param name="Offset">The start offset of the defect.</param>
/// <param name="DiscardedBytes">The exact number of bytes discarded from the last segment, or dropped from an earlier
/// segment by salvage.</param>
/// <param name="Reason">A description of the defect without key or value content.</param>
/// <param name="Truncated">True when this open truncated the file at <paramref name="Offset"/>.</param>
internal sealed record WalRecoveryFinding(
    string FileName,
    long Offset,
    long DiscardedBytes,
    string Reason,
    bool Truncated);
