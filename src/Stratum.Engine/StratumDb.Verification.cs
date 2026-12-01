using Stratum.Engine.IO;
using Stratum.Engine.Recovery;

namespace Stratum;

public sealed partial class StratumDb
{
    /// <summary>
    /// Verifies every live file of this session: each table (block checksums, index, filters, properties and the
    /// manifest metadata), each live write-ahead log segment and the manifest (checksums, framing, record limits,
    /// batch and edit decoding, sequence continuity), the per-level ordering invariants and the stored identities.
    /// </summary>
    /// <remarks>
    /// The files are selected and pinned atomically, so collection cannot remove them while they are checked; writes
    /// may continue. A writable session syncs the active segment once to establish the boundary it verifies (the only
    /// durability operation); a read-only session performs no write or sync and checks the current file lengths.
    /// Validation never changes a file.
    /// <example>
    /// <code>
    /// VerifyReport report = await db.VerifyAsync();
    /// if (!report.Complete) { /* canceled before every file was checked */ }
    /// </code>
    /// </example>
    /// </remarks>
    /// <param name="ct">Cancellation returns a report with <see cref="VerifyReport.Complete"/> false.</param>
    /// <returns>The report; <see cref="VerifyReport.DiscardedWalBytes"/> is what the open of this session
    /// discarded.</returns>
    /// <exception cref="StratumException"><see cref="StratumErrorCode.Disposed"/>, or
    /// <see cref="StratumErrorCode.Io"/> or <see cref="StratumErrorCode.BackgroundFailure"/> when the write-ahead log
    /// boundary cannot be synced.</exception>
    public async ValueTask<VerifyReport> VerifyAsync(CancellationToken ct = default)
    {
        LiveCapture capture;
        EnterCall();
        try
        {
            capture = LiveCapture.Take(_versions);
        }
        finally
        {
            ExitCall();
        }

        using (capture)
        {
            return await DatabaseVerifier.VerifyLiveAsync(_fileSystem, _directory, _options, _versions, _writer,
                _findings, capture, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Verifies the closed database in <paramref name="path"/> without a normal open: CURRENT, the manifest it names,
    /// every referenced table and every write-ahead log segment from the log number on. Damage to CURRENT, the manifest
    /// or a segment becomes a finding; when CURRENT or the manifest is unusable every table and segment is checked on
    /// its own. Nothing in the directory is created, changed or deleted.
    /// </summary>
    /// <param name="path">The database directory.</param>
    /// <param name="options">The comparer and prefix extractor identities to check against.</param>
    /// <param name="ct">Cancellation returns a report with <see cref="VerifyReport.Complete"/> false.</param>
    /// <returns>The report; <see cref="VerifyReport.DiscardedWalBytes"/> is what a later writable open would
    /// discard.</returns>
    /// <exception cref="ArgumentException">The path is empty or an option is invalid.</exception>
    /// <exception cref="InvalidOperationException">The database does not exist.</exception>
    /// <exception cref="DatabaseLockedException">The database is open.</exception>
    public static ValueTask<VerifyReport> VerifyAsync(string path, StratumOptions options, CancellationToken ct = default) =>
        VerifyAsync(path, options, new PhysicalFileSystem(), ct);

    /// <summary>
    /// Rebuilds the database in <paramref name="path"/> from its surviving tables and write-ahead log segments and
    /// installs a fresh manifest; no file is deleted (ARCHITECTURE 10).
    /// </summary>
    /// <remarks>
    /// Run it only on a closed database, typically after <see cref="VerifyAsync(string, StratumOptions, CancellationToken)"/>
    /// reported damage. Data in a damaged range cannot be recovered; the report lists every lost range.
    /// Once the installation of the new manifest has started, cancellation is no longer honored.
    /// <example>
    /// <code>
    /// RepairReport report = await StratumDb.RepairAsync("data/mydb", new StratumOptions(), "repair-report.json");
    /// </code>
    /// </example>
    /// </remarks>
    /// <param name="path">The database directory.</param>
    /// <param name="options">The options; the identities must match the stored ones.</param>
    /// <param name="reportPath">An optional path outside the database directory that receives the report as JSON.</param>
    /// <param name="ct">Honored until the installation starts.</param>
    /// <returns>The report: what was installed, what was preserved and every range that was lost.</returns>
    /// <exception cref="ArgumentException">The path is empty, an option is invalid or the report path is inside the
    /// database directory.</exception>
    /// <exception cref="InvalidOperationException">The database does not exist.</exception>
    /// <exception cref="DatabaseLockedException">The database is open.</exception>
    /// <exception cref="StratumException"><see cref="StratumErrorCode.ReadOnly"/> for read-only options, or
    /// <see cref="StratumErrorCode.IdentityMismatch"/> when a stored identity differs.</exception>
    public static ValueTask<RepairReport> RepairAsync(string path, StratumOptions options, string? reportPath = null,
        CancellationToken ct = default) =>
        RepairAsync(path, options, new PhysicalFileSystem(), reportPath, ct);

    /// <summary>Verifies the closed database through <paramref name="fileSystem"/>.</summary>
    /// <param name="path">The database directory.</param>
    /// <param name="options">The identities.</param>
    /// <param name="fileSystem">The file system.</param>
    /// <param name="ct">Cancellation returns an incomplete report.</param>
    /// <returns>The report.</returns>
    internal static ValueTask<VerifyReport> VerifyAsync(string path, StratumOptions options, IFileSystem fileSystem,
        CancellationToken ct = default) =>
        DatabaseVerifier.VerifyOfflineAsync(path, options, fileSystem, ct);

    /// <summary>Repairs the database through <paramref name="fileSystem"/>.</summary>
    /// <param name="path">The database directory.</param>
    /// <param name="options">The options.</param>
    /// <param name="fileSystem">The file system.</param>
    /// <param name="reportPath">An optional report path outside the directory.</param>
    /// <param name="ct">Honored until the installation starts.</param>
    /// <returns>The report.</returns>
    internal static ValueTask<RepairReport> RepairAsync(string path, StratumOptions options, IFileSystem fileSystem,
        string? reportPath = null, CancellationToken ct = default)
    {
        try
        {
            return ValueTask.FromResult(DatabaseRepairer.Repair(path, options, fileSystem, reportPath, ct));
        }
        catch (Exception exception)
        {
            return ValueTask.FromException<RepairReport>(exception);
        }
    }
}
