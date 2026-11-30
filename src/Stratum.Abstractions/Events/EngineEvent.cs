namespace Stratum;

/// <summary>
/// An immutable engine event. Exactly the payload that matches <see cref="Kind"/> is non-null.
/// </summary>
/// <param name="Id">The monotonically increasing event identifier; gaps reveal dropped events.</param>
/// <param name="Timestamp">The UTC time at which the event was raised.</param>
/// <param name="DatabaseLabel">The configured <see cref="StratumOptions.MetricsLabel"/>.</param>
/// <param name="VersionId">The identifier of the published version when the event was raised.</param>
/// <param name="Kind">The event kind.</param>
/// <param name="Job">The flush or compaction payload.</param>
/// <param name="Stall">The stall transition payload.</param>
/// <param name="WalRoll">The write-ahead log rotation payload.</param>
/// <param name="Error">The background error payload.</param>
public sealed record EngineEvent(
    ulong Id,
    DateTimeOffset Timestamp,
    string DatabaseLabel,
    ulong VersionId,
    EngineEventKind Kind,
    JobEventData? Job,
    StallEventData? Stall,
    WalRollEventData? WalRoll,
    ErrorEventData? Error);

/// <summary>
/// Flush or compaction details. Begin events have <see cref="JobStatus.Running"/>, no outputs and zero duration.
/// </summary>
/// <param name="JobId">The job identifier.</param>
/// <param name="Status">The job status.</param>
/// <param name="Inputs">The input tables; empty for a flush, whose input is a MemTable.</param>
/// <param name="Outputs">The installed output tables.</param>
/// <param name="InputBytes">The input size in bytes.</param>
/// <param name="OutputBytes">The output size in bytes.</param>
/// <param name="Duration">The elapsed job time.</param>
public sealed record JobEventData(
    ulong JobId,
    JobStatus Status,
    IReadOnlyList<FileDescription> Inputs,
    IReadOnlyList<FileDescription> Outputs,
    long InputBytes,
    long OutputBytes,
    TimeSpan Duration);

/// <summary>
/// A write stall transition.
/// </summary>
/// <param name="Previous">The state before the transition.</param>
/// <param name="Current">The state after the transition.</param>
/// <param name="Reason">The cause of the transition.</param>
public sealed record StallEventData(StallState Previous, StallState Current, string Reason);

/// <summary>
/// A write-ahead log rotation.
/// </summary>
/// <param name="PreviousNumber">The file number of the sealed segment.</param>
/// <param name="CurrentNumber">The file number of the new active segment.</param>
public sealed record WalRollEventData(ulong PreviousNumber, ulong CurrentNumber);

/// <summary>
/// A background failure or recovery finding.
/// </summary>
/// <param name="Operation">The failed operation, for example <c>recovery</c>.</param>
/// <param name="Code">The typed error code.</param>
/// <param name="Message">A description that contains no key or value content.</param>
/// <param name="FileName">The affected file name relative to the database directory, if any.</param>
/// <param name="Offset">The affected byte offset, if any.</param>
/// <param name="DiscardedBytes">The exact number of bytes discarded by recovery, if any.</param>
public sealed record ErrorEventData(
    string Operation,
    string Code,
    string Message,
    string? FileName = null,
    long? Offset = null,
    long? DiscardedBytes = null);
