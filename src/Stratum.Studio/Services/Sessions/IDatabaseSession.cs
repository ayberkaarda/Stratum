namespace Stratum.Studio.Services.Sessions;

/// <summary>
/// Owns the one open database of the Studio. Every member is called on the UI thread; engine work
/// runs on background tasks and <see cref="StatusChanged"/> is raised on the UI thread after
/// <see cref="Status"/> changed.
/// </summary>
internal interface IDatabaseSession
{
    /// <summary>Gets the current status.</summary>
    SessionStatus Status { get; }

    /// <summary>Gets the options used to open the current session; read only while open.</summary>
    DatabaseOptionsModel Options { get; }

    /// <summary>Raised on the UI thread after <see cref="Status"/> changed.</summary>
    event EventHandler? StatusChanged;

    /// <summary>Describes <paramref name="directoryPath"/> without opening it.</summary>
    Task<DirectoryProbe> ProbeAsync(string directoryPath, CancellationToken cancellationToken = default);

    /// <summary>Validates <paramref name="options"/> with the engine rules; an empty list means valid.</summary>
    IReadOnlyList<OptionIssue> Validate(DatabaseOptionsModel options);

    /// <summary>
    /// Opens or creates a database. An open session is closed cleanly first. Failures are returned,
    /// not thrown, and recorded in <see cref="SessionStatus.LastFailure"/>.
    /// </summary>
    Task<OpenOutcome> OpenAsync(OpenRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Closes the session cleanly: dependent resources are released first, then accepted work drains
    /// while <see cref="SessionStatus.ClosingWork"/> reports what remains. Returns <see langword="null"/>
    /// when no session was open.
    /// </summary>
    Task<CloseSummary?> CloseAsync(CancellationToken cancellationToken = default);
}
