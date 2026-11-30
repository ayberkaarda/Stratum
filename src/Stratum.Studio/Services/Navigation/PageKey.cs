namespace Stratum.Studio.Services.Navigation;

/// <summary>The sections of the Studio, in navigation order.</summary>
internal enum PageKey
{
    /// <summary>Open, create and close databases.</summary>
    Connection,

    /// <summary>Browse and edit keys.</summary>
    KeyExplorer,

    /// <summary>Acquire and release snapshots.</summary>
    Snapshots,

    /// <summary>The live LSM tree.</summary>
    LsmTree,

    /// <summary>Live engine metrics.</summary>
    Metrics,

    /// <summary>Inspect a table file.</summary>
    SstInspector,

    /// <summary>Inspect write-ahead log segments.</summary>
    WalInspector,

    /// <summary>Run workloads.</summary>
    WorkloadLab,
}
