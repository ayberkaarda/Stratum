namespace Stratum.Studio.Services.Sessions;

/// <summary>
/// The per-user list of recently used databases, newest first. Members are called on the UI thread
/// and <see cref="Changed"/> is raised on the UI thread.
/// </summary>
internal interface IRecentDatabaseStore
{
    /// <summary>Gets the entries, newest first.</summary>
    IReadOnlyList<RecentDatabase> Items { get; }

    /// <summary>Raised on the UI thread after <see cref="Items"/> changed.</summary>
    event EventHandler? Changed;

    /// <summary>Loads the persisted list.</summary>
    Task LoadAsync(CancellationToken cancellationToken = default);

    /// <summary>Inserts or replaces the entry for <see cref="RecentDatabase.DirectoryPath"/> and persists the list.</summary>
    Task RecordAsync(RecentDatabase entry, CancellationToken cancellationToken = default);

    /// <summary>Removes the entry for <paramref name="directoryPath"/> and persists the list.</summary>
    Task RemoveAsync(string directoryPath, CancellationToken cancellationToken = default);
}
