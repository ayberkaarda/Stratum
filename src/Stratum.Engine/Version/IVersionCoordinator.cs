using Stratum.Engine.Read;

namespace Stratum.Engine.Version;

/// <summary>
/// The version coordinator seen by background jobs: metadata mutex, current version and view, file-number
/// reservation and the serialized metadata installer (ARCHITECTURE.md 2, 4 and 8).
/// </summary>
/// <remarks>
/// <para>
/// <see cref="MetadataLock"/> is short: it is never held across file I/O, listener callbacks or waits for queue space.
/// <see cref="CurrentVersion"/> and <see cref="CurrentView"/> return the published objects without adding a
/// reference and are meaningful only while the caller holds <see cref="MetadataLock"/>; a caller that keeps either
/// beyond the critical section acquires a reference inside it.
/// </para>
/// <para>
/// <see cref="LogAndApply"/> serializes installations. It must be called without holding <see cref="MetadataLock"/>,
/// performs synchronous manifest I/O, and fail-stops the coordinator on any I/O failure.
/// </para>
/// </remarks>
internal interface IVersionCoordinator
{
    /// <summary>Gets the metadata mutex.</summary>
    Lock MetadataLock { get; }

    /// <summary>Gets the current version without adding a reference; read under <see cref="MetadataLock"/>.</summary>
    LsmVersion CurrentVersion { get; }

    /// <summary>Gets the current read view without adding a reference; read under
    /// <see cref="MetadataLock"/>.</summary>
    ReadView CurrentView { get; }

    /// <summary>Gets the published visible sequence (acquire load).</summary>
    ulong VisibleSequence { get; }

    /// <summary>Gets the durable log number (acquire load): WAL segments below it hold no live data.</summary>
    ulong LogNumber { get; }

    /// <summary>Gets the signal pulsed after every view publication, installation and fault.</summary>
    ChangeSignal Changed { get; }

    /// <summary>Gets the failure that stopped metadata installation, or <see langword="null"/>.</summary>
    Exception? Failure { get; }

    /// <summary>Reserves a new file number and registers it as a pending output, which obsolete-file collection
    /// never deletes until <see cref="ReleasePendingFileNumber"/>.</summary>
    /// <returns>The reserved number.</returns>
    /// <exception cref="StratumException"><see cref="StratumErrorCode.BackgroundFailure"/> after a fault.</exception>
    ulong AllocatePendingFileNumber();

    /// <summary>Clears the pending status of a reserved number; idempotent. Call it after the installation that
    /// references the file was published, or after a failed job left the file unreferenced.</summary>
    /// <param name="number">The reserved number.</param>
    void ReleasePendingFileNumber(ulong number);

    /// <summary>Appends <paramref name="edit"/> to the manifest, syncs it and atomically publishes the resulting
    /// version and read view.</summary>
    /// <param name="edit">The proposed edit: file additions and removals and compact pointers only. LogNumber,
    /// NextFileNumber and LastSequence must be unset; the installer fills them from current coordinator
    /// state.</param>
    /// <param name="flushedMemTable">The oldest immutable MemTable whose contents the edit installs, removed from
    /// the published view in the same publication; <see langword="null"/> for a compaction.</param>
    /// <returns>The new current version (no reference added).</returns>
    /// <exception cref="ArgumentException">The edit sets a coordinator-owned field, or
    /// <paramref name="flushedMemTable"/> is not the oldest immutable MemTable of the current view.</exception>
    /// <exception cref="InvalidOperationException">The edit deletes a file absent from the current version or adds
    /// a number already present.</exception>
    /// <exception cref="StratumException"><see cref="StratumErrorCode.BackgroundFailure"/> after an earlier
    /// fault.</exception>
    LsmVersion LogAndApply(VersionEdit edit, MemTableSegment? flushedMemTable);
}
