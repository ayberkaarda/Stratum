namespace Stratum;

/// <summary>
/// Durability requirement applied to a write before it is acknowledged.
/// </summary>
/// <remarks>
/// When requests with different modes share a commit group, the strongest mode governs the group:
/// <see cref="Always"/> is stronger than <see cref="Interval"/>, which is stronger than <see cref="None"/>.
/// </remarks>
public enum SyncMode
{
    /// <summary>The write is acknowledged after append and publication; no sync is scheduled on its behalf.</summary>
    None,

    /// <summary>The write is acknowledged after append and publication; a periodic timer syncs dirty logs.</summary>
    Interval,

    /// <summary>The write-ahead log is flushed to stable storage before the write becomes visible and is acknowledged.</summary>
    Always,
}
