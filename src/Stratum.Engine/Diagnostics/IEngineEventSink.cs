namespace Stratum.Engine.Diagnostics;

/// <summary>The producer side of engine events (ARCHITECTURE.md 13 and 14.4).</summary>
/// <remarks>
/// <see cref="Publish"/> is thread-safe, never blocks, never throws for a full queue and never runs a listener
/// callback on the calling thread. The sink stamps the event identifier, the UTC timestamp, the database label and the
/// current version identifier. Exactly the payload that belongs to <c>kind</c> must be non-null: Job for flush and
/// compaction events, Stall for <see cref="EngineEventKind.StallChanged"/>, WalRoll for
/// <see cref="EngineEventKind.WalRolled"/> and Error for <see cref="EngineEventKind.BackgroundError"/>.
/// </remarks>
internal interface IEngineEventSink
{
    /// <summary>Queues one event.</summary>
    /// <param name="kind">The event kind.</param>
    /// <param name="job">The job payload.</param>
    /// <param name="stall">The stall payload.</param>
    /// <param name="walRoll">The WAL roll payload.</param>
    /// <param name="error">The error payload.</param>
    /// <exception cref="ArgumentException">The payloads do not match <paramref name="kind"/>.</exception>
    void Publish(
        EngineEventKind kind,
        JobEventData? job = null,
        StallEventData? stall = null,
        WalRollEventData? walRoll = null,
        ErrorEventData? error = null);
}
