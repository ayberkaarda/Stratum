namespace Stratum.Studio.Services.Engine;

/// <summary>
/// Polls engine statistics of the open session and tracks running jobs from engine events.
/// <see cref="StatusChanged"/> is raised on the UI thread after every sample and every job change.
/// </summary>
internal interface IEngineMonitor
{
    /// <summary>Gets the latest sample, or <see langword="null"/> while no session is open.</summary>
    EngineStatus? Current { get; }

    /// <summary>Raised on the UI thread after <see cref="Current"/> changed.</summary>
    event EventHandler? StatusChanged;

    /// <summary>Takes a sample now instead of waiting for the next poll.</summary>
    Task RefreshAsync(CancellationToken cancellationToken = default);
}
