namespace Stratum;

/// <summary>
/// A read-only view of one write-ahead log segment or manifest.
/// </summary>
/// <remarks>
/// <para>
/// Instances are created only by the engine. The file is opened read-only with a handle that shares read, write and
/// delete access, its length is captured at open (<see cref="CapturedLength"/>), and it is never written, truncated or
/// flushed. Bytes appended after open are not read.
/// </para>
/// <para>
/// <see cref="ReadRecordsAsync"/> yields one <see cref="InspectedLogRecord"/> per complete logical record and one per
/// invalid region (checksum or framing damage, an undecodable payload, or a torn tail at the captured end). Payloads
/// whose checksum does not match are never decoded as trusted entries or edits. After <see cref="DisposeAsync"/>
/// every member throws <see cref="ObjectDisposedException"/>.
/// </para>
/// </remarks>
public abstract class LogInspection : IAsyncDisposable
{
    /// <summary>Initializes a new instance. Only the engine derives from this type.</summary>
    private protected LogInspection()
    {
    }

    /// <summary>Gets the kind of log.</summary>
    /// <exception cref="ObjectDisposedException">The inspection has been disposed.</exception>
    public abstract LogKind Kind { get; }

    /// <summary>Gets the file length captured at open; enumeration and verification never read beyond it.</summary>
    /// <exception cref="ObjectDisposedException">The inspection has been disposed.</exception>
    public abstract long CapturedLength { get; }

    /// <summary>Enumerates the records and invalid regions in file order. Each enumeration reads the file anew.</summary>
    /// <param name="ct">Cancels the enumeration between records.</param>
    /// <returns>The records; decoded memories are owned copies.</returns>
    /// <exception cref="ObjectDisposedException">The inspection has been disposed.</exception>
    public abstract IAsyncEnumerable<InspectedLogRecord> ReadRecordsAsync(CancellationToken ct = default);

    /// <summary>Checks every fragment checksum, record length and payload structure through the captured length.</summary>
    /// <param name="ct">Stops the traversal; the report is then marked incomplete.</param>
    /// <returns>The report; damage is reported as findings, never thrown.</returns>
    /// <exception cref="ObjectDisposedException">The inspection has been disposed.</exception>
    public abstract ValueTask<VerifyReport> VerifyAsync(CancellationToken ct = default);

    /// <summary>Closes the file handle. Calling it more than once has no effect.</summary>
    /// <returns>A task that completes when the handle is closed.</returns>
    public abstract ValueTask DisposeAsync();
}

/// <summary>The kind of a log file.</summary>
public enum LogKind
{
    /// <summary>A write-ahead log segment (<c>NNNNNN.log</c>) whose records are write batches.</summary>
    Wal,

    /// <summary>A manifest (<c>MANIFEST-NNNNNN</c>) whose records are version edits.</summary>
    Manifest,
}

/// <summary>One logical record, or one invalid region, of a log file.</summary>
/// <param name="Offset">The file offset of the first fragment header of the record or of the invalid region.</param>
/// <param name="PhysicalBytes">The bytes the record or region occupies, fragment headers included and block padding
/// excluded.</param>
/// <param name="Checksum"><see cref="ChecksumStatus.Valid"/> when every fragment checksum matched,
/// <see cref="ChecksumStatus.Invalid"/> for a damaged region, <see cref="ChecksumStatus.NotChecked"/> when the
/// region could not be framed (for example a torn header).</param>
/// <param name="TornTail">True when the region is an incomplete final record ending at the captured length.</param>
/// <param name="FirstSequence">The first sequence of a write batch; null for manifests and invalid regions.</param>
/// <param name="Entries">The decoded batch entries of a valid write-ahead log record in batch order, each with its
/// assigned sequence; empty otherwise.</param>
/// <param name="VersionEdit">The decoded edit of a valid manifest record; null otherwise.</param>
/// <param name="Findings">The findings that concern this record or region; empty for a valid record.</param>
public sealed record InspectedLogRecord(
    long Offset,
    long PhysicalBytes,
    ChecksumStatus Checksum,
    bool TornTail,
    ulong? FirstSequence,
    IReadOnlyList<InspectedEntry> Entries,
    VersionEditDescription? VersionEdit,
    IReadOnlyList<InspectionFinding> Findings);

/// <summary>The decoded contents of one manifest record (FORMAT 7).</summary>
/// <param name="IsSnapshot">True for a snapshot edit, which replaces the whole state.</param>
/// <param name="Added">The added files in (level, number) order; keys are user keys.</param>
/// <param name="Removed">The removed files in (level, number) order.</param>
/// <param name="CompactPointers">The compaction pointers in level order.</param>
/// <param name="LogNumber">The first live write-ahead log number, when recorded.</param>
/// <param name="LastSequence">The last assigned sequence, when recorded.</param>
/// <param name="NextFileNumber">The next unused file number, when recorded.</param>
/// <param name="ComparerName">The comparer identity, when recorded.</param>
/// <param name="PrefixExtractorName">The prefix extractor identity, when recorded; empty for none.</param>
public sealed record VersionEditDescription(
    bool IsSnapshot,
    IReadOnlyList<FileDescription> Added,
    IReadOnlyList<RemovedFile> Removed,
    IReadOnlyList<CompactionPointer> CompactPointers,
    ulong? LogNumber,
    ulong? LastSequence,
    ulong? NextFileNumber,
    string? ComparerName,
    string? PrefixExtractorName);

/// <summary>A file removed by a version edit.</summary>
/// <param name="Level">The level, 0 to 6.</param>
/// <param name="Number">The file number.</param>
public sealed record RemovedFile(int Level, ulong Number);
