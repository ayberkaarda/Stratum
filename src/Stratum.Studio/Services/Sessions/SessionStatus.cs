namespace Stratum.Studio.Services.Sessions;

/// <summary>Identity of an open session. <see cref="SessionId"/> grows with every open.</summary>
internal sealed record SessionInfo(
    long SessionId,
    string Name,
    string DirectoryPath,
    bool IsReadOnly,
    string MetricsLabel,
    DateTimeOffset OpenedAt);

/// <summary>Accepted work that a clean close still has to drain.</summary>
internal sealed record PendingWork(int WriteRequests, long WriteBytes, int ImmutableMemTables, int RunningJobs)
{
    /// <summary>Gets the value for a session without outstanding work.</summary>
    public static PendingWork None { get; } = new(0, 0, 0, 0);

    /// <summary>Gets a value indicating whether nothing remains to drain.</summary>
    public bool IsIdle => WriteRequests == 0 && ImmutableMemTables == 0 && RunningJobs == 0;
}

/// <summary>Outcome of the most recent close.</summary>
internal sealed record CloseSummary(
    string Name,
    string DirectoryPath,
    bool Clean,
    int DrainedWriteRequests,
    DateTimeOffset ClosedAt,
    string? Error);

/// <summary>Why an open request failed.</summary>
internal enum OpenFailureKind
{
    /// <summary>Another process or session holds the directory lock.</summary>
    Locked,

    /// <summary>The directory holds no database and creation was not requested.</summary>
    NotFound,

    /// <summary>Creation was requested but the directory already holds a database.</summary>
    AlreadyExists,

    /// <summary>The comparer or prefix extractor does not match the persisted identity.</summary>
    IdentityMismatch,

    /// <summary>Recovery found corruption.</summary>
    Corruption,

    /// <summary>The options failed validation.</summary>
    InvalidOptions,

    /// <summary>An I/O error occurred.</summary>
    Io,

    /// <summary>The request was canceled.</summary>
    Canceled,
}

/// <summary>A failed open request.</summary>
internal sealed record OpenFailure(OpenFailureKind Kind, string DirectoryPath, string Message);

/// <summary>
/// Immutable view of the session. <see cref="Session"/> is set while <see cref="State"/> is
/// <see cref="SessionState.Open"/> or <see cref="SessionState.Closing"/>.
/// </summary>
internal sealed record SessionStatus(
    SessionState State,
    SessionInfo? Session,
    PendingWork ClosingWork,
    CloseSummary? LastClose,
    OpenFailure? LastFailure)
{
    /// <summary>Gets the status before any database was opened.</summary>
    public static SessionStatus Initial { get; } = new(SessionState.Closed, null, PendingWork.None, null, null);

    /// <summary>Gets a value indicating whether a database is open for use.</summary>
    public bool IsOpen => State == SessionState.Open && Session is not null;
}
