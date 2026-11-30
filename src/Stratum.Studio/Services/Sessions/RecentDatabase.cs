namespace Stratum.Studio.Services.Sessions;

/// <summary>How the Studio last left a recent database.</summary>
internal enum RecentDatabaseState
{
    /// <summary>The last session closed cleanly.</summary>
    ClosedCleanly,

    /// <summary>The last session ended without a clean close; the next open replays the WAL.</summary>
    NotClosedCleanly,

    /// <summary>The last open failed because another process held the lock.</summary>
    LockedByAnotherProcess,

    /// <summary>The last session was read-only.</summary>
    OpenedReadOnly,

    /// <summary>The last open failed for another reason.</summary>
    OpenFailed,
}

/// <summary>An entry of the per-user recent database list.</summary>
internal sealed record RecentDatabase(
    string DirectoryPath,
    string Name,
    DateTimeOffset LastUsedAt,
    long? SizeBytes,
    RecentDatabaseState State);
