using Stratum.Engine.Diagnostics.Inspection;
using Stratum.Engine.IO;
using Stratum.Engine.Read;
using Stratum.Engine.Version;

namespace Stratum;

public sealed partial class StratumDb
{
    /// <summary>Opens a live table and prevents collection until the inspection is disposed.</summary>
    /// <remarks>Dispose the inspection promptly: it pins the file, which delays its removal after compaction.</remarks>
    /// <param name="fileNumber">The number of a table referenced by the current version.</param>
    /// <param name="options">The inspection options; null uses the comparer and prefix extractor of the database.</param>
    /// <param name="ct">Cancels the open.</param>
    /// <returns>The inspection of the table.</returns>
    /// <exception cref="ArgumentOutOfRangeException">No live table has this number.</exception>
    /// <exception cref="StratumException"><see cref="StratumErrorCode.Disposed"/> when the database is disposed.</exception>
    public ValueTask<SstInspection> OpenSstAsync(ulong fileNumber, InspectionOptions? options = null,
        CancellationToken ct = default) => OpenLiveTable(fileNumber, options, ct);

    private async ValueTask<SstInspection> OpenLiveTable(ulong fileNumber, InspectionOptions? options, CancellationToken ct)
    {
        EnterCall();
        try
        {
            FilePin pin;
            lock (_versions.MetadataLock)
            {
                bool found = false;
                for (int level = 0; level < LsmVersion.LevelCount; level++)
                {
                    found |= _versions.CurrentVersion.ContainsFile(level, fileNumber);
                }

                if (!found)
                {
                    throw new ArgumentOutOfRangeException(nameof(fileNumber));
                }

                pin = _versions.PinFiles([fileNumber]);
            }

            try
            {
                var inspection = (TableInspection)await StratumInspection.OpenSstAsync(
                    Path.Combine(_directory, DatabaseFileNames.Table((long)fileNumber)), InspectionDefaults(options),
                    _fileSystem, ct).ConfigureAwait(false);
                inspection.Pin = pin;
                return inspection;
            }
            catch
            {
                pin.Dispose();
                throw;
            }
        }
        finally { ExitCall(); }
    }

    /// <summary>Opens an active or immutable WAL and prevents its collection.</summary>
    /// <remarks>The inspection of the active segment reads the bytes written so far; writes may continue.</remarks>
    /// <param name="fileNumber">The number of the active or a sealed write-ahead log segment.</param>
    /// <param name="options">The inspection options; null uses the comparer and prefix extractor of the database.</param>
    /// <param name="ct">Cancels the open.</param>
    /// <returns>The inspection of the segment.</returns>
    /// <exception cref="ArgumentOutOfRangeException">No live segment has this number.</exception>
    /// <exception cref="StratumException"><see cref="StratumErrorCode.Disposed"/> when the database is disposed.</exception>
    public ValueTask<LogInspection> OpenWalAsync(ulong fileNumber, InspectionOptions? options = null,
        CancellationToken ct = default) => OpenLiveLog(fileNumber, false, options, ct);

    /// <summary>Opens the live manifest and prevents its collection.</summary>
    /// <param name="options">The inspection options; null uses the comparer and prefix extractor of the database.</param>
    /// <param name="ct">Cancels the open.</param>
    /// <returns>The inspection of the manifest.</returns>
    /// <exception cref="StratumException"><see cref="StratumErrorCode.Disposed"/> when the database is disposed.</exception>
    public ValueTask<LogInspection> OpenManifestAsync(InspectionOptions? options = null,
        CancellationToken ct = default) => OpenLiveLog(0, true, options, ct);

    private async ValueTask<LogInspection> OpenLiveLog(ulong fileNumber, bool manifest, InspectionOptions? options,
        CancellationToken ct)
    {
        EnterCall();
        try
        {
            FilePin pin;
            bool walTail = false;
            lock (_versions.MetadataLock)
            {
                if (manifest)
                {
                    fileNumber = _versions.ManifestNumber;
                }
                else
                {
                    ReadView view = _versions.CurrentView;
                    bool found = view.Active.WalNumber == fileNumber;
                    foreach (MemTableSegment segment in view.Immutables)
                    {
                        found |= segment.WalNumber == fileNumber;
                    }

                    walTail = view.Active.WalNumber == fileNumber;
                    if (!found || !_fileSystem.FileExists(Path.Combine(_directory, DatabaseFileNames.Log((long)fileNumber))))
                    {
                        throw new ArgumentOutOfRangeException(nameof(fileNumber));
                    }
                }

                pin = _versions.PinFiles([fileNumber]);
            }

            try
            {
                string path = Path.Combine(_directory, manifest ? DatabaseFileNames.Manifest((long)fileNumber)
                    : DatabaseFileNames.Log((long)fileNumber));
                LogInspection result = manifest
                    ? await StratumInspection.OpenManifestAsync(path, InspectionDefaults(options), _fileSystem, ct).ConfigureAwait(false)
                    : await StratumInspection.OpenWalAsync(path, InspectionDefaults(options), _fileSystem, ct).ConfigureAwait(false);
                var inspection = (SegmentInspection)result;
                inspection.IsWalTail = walTail;
                inspection.Pin = pin;
                return inspection;
            }
            catch
            {
                pin.Dispose();
                throw;
            }
        }
        finally { ExitCall(); }
    }

    private InspectionOptions InspectionDefaults(InspectionOptions? options) => options ?? new InspectionOptions
    {
        Comparer = _options.Comparer,
        PrefixExtractor = _options.PrefixExtractor,
    };
}
