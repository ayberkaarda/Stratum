namespace Stratum;

/// <summary>
/// Stable classification of storage errors reported through <see cref="StratumException"/>.
/// </summary>
public enum StratumErrorCode
{
    /// <summary>The database directory is locked by another open database. Reported by <see cref="DatabaseLockedException"/>.</summary>
    Locked,

    /// <summary>Persisted bytes failed validation. Reported by <see cref="StratumCorruptionException"/>.</summary>
    Corruption,

    /// <summary>An operating-system I/O operation failed.</summary>
    Io,

    /// <summary>A persisted comparer or prefix-extractor identity does not match the configured one.</summary>
    IdentityMismatch,

    /// <summary>A background failure stopped writes and metadata installation for this database instance.</summary>
    BackgroundFailure,

    /// <summary>The 56-bit sequence space is exhausted; no further writes are accepted.</summary>
    SequenceExhausted,

    /// <summary>A write, flush, compaction or repair operation was attempted on a read-only database.</summary>
    ReadOnly,

    /// <summary>The database is shutting down or has been disposed.</summary>
    Disposed,
}
