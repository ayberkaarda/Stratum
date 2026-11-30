namespace Stratum.Engine.Write;

/// <summary>
/// A synced prefix of the active write-ahead log segment, captured by <see cref="WriteQueue.SyncBoundaryAsync"/>.
/// </summary>
/// <param name="WalNumber">The number of the segment that was active when the boundary was taken.</param>
/// <param name="Length">The appended length of that segment; every byte below it is durable and belongs to
/// complete records.</param>
internal readonly record struct WalBoundary(ulong WalNumber, long Length);
