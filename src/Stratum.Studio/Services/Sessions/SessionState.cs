namespace Stratum.Studio.Services.Sessions;

/// <summary>Lifecycle of the single database session the Studio holds.</summary>
internal enum SessionState
{
    /// <summary>No database is open.</summary>
    Closed,

    /// <summary>An open request is running.</summary>
    Opening,

    /// <summary>A database is open and holds its directory lock.</summary>
    Open,

    /// <summary>The session drains accepted work and releases the database.</summary>
    Closing,
}
