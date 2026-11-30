namespace Stratum.Studio.Services.Sessions;

/// <summary>Whether an open request may create the database.</summary>
internal enum OpenMode
{
    /// <summary>Open an existing database; fail when the directory holds none.</summary>
    OpenExisting,

    /// <summary>Create a new database; fail when the directory already holds one.</summary>
    CreateNew,
}

/// <summary>A request to open or create the database in <see cref="DirectoryPath"/>.</summary>
internal sealed record OpenRequest(string DirectoryPath, OpenMode Mode, DatabaseOptionsModel Options);

/// <summary>Result of an open request; exactly one of <see cref="Session"/> and <see cref="Failure"/> is set.</summary>
internal sealed record OpenOutcome(SessionInfo? Session, OpenFailure? Failure)
{
    /// <summary>Gets a value indicating whether the database is open.</summary>
    public bool Succeeded => Session is not null;
}

/// <summary>A validation finding for one option, keyed by the <see cref="DatabaseOptionsModel"/> property name.</summary>
internal sealed record OptionIssue(string OptionName, string Message);
