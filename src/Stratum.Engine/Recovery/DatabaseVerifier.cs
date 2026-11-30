using System.Globalization;
using Stratum.Engine.IO;
using Stratum.Engine.Primitives.Comparers;
using Stratum.Engine.Read;
using Stratum.Engine.Version;
using Stratum.Engine.Write;

namespace Stratum.Engine.Recovery;

/// <summary>The recognized files of a database directory, by kind and number.</summary>
internal sealed class DatabaseDirectory
{
    /// <summary>Gets every file name in the directory.</summary>
    public List<string> AllNames { get; } = [];

    /// <summary>Gets the tables by number.</summary>
    public SortedDictionary<ulong, string> Tables { get; } = [];

    /// <summary>Gets the write-ahead log segments by number.</summary>
    public SortedDictionary<ulong, string> Logs { get; } = [];

    /// <summary>Gets the manifests by number.</summary>
    public SortedDictionary<ulong, string> Manifests { get; } = [];

    /// <summary>Gets the CURRENT staging files by number.</summary>
    public SortedDictionary<ulong, string> Temporaries { get; } = [];

    /// <summary>Gets the recognized files whose number is already taken by another file of the same kind (for example
    /// <c>000001.log</c> and <c>0000001.log</c>); the canonical name is the primary one.</summary>
    public List<DuplicateFile> Duplicates { get; } = [];

    /// <summary>Gets a value indicating whether CURRENT exists.</summary>
    public bool HasCurrent { get; private set; }

    /// <summary>Gets a value indicating whether LOCK exists.</summary>
    public bool HasLock { get; private set; }

    /// <summary>Gets the largest file number in the directory, 0 when there is none.</summary>
    public ulong HighestNumber { get; private set; }

    /// <summary>Gets a value indicating whether the directory holds any database file other than LOCK.</summary>
    public bool HasDatabaseFiles => HasCurrent || Tables.Count + Logs.Count + Manifests.Count + Temporaries.Count != 0;

    /// <summary>Lists <paramref name="directory"/>.</summary>
    /// <param name="fileSystem">The file system.</param>
    /// <param name="directory">The full directory path.</param>
    /// <returns>The listing.</returns>
    /// <exception cref="InvalidOperationException">The directory does not exist.</exception>
    public static DatabaseDirectory Read(IFileSystem fileSystem, string directory)
    {
        string[] paths;
        try
        {
            paths = fileSystem.ListFiles(directory);
        }
        catch (DirectoryNotFoundException error)
        {
            throw new InvalidOperationException("The database does not exist.", error);
        }

        var listing = new DatabaseDirectory();
        foreach (string path in paths)
        {
            listing.AllNames.Add(Path.GetFileName(path));
        }

        listing.AllNames.Sort(StringComparer.Ordinal);
        // Canonical names first, so the primary file of a number is the one the engine itself would open.
        var ordered = new List<string>(listing.AllNames);
        ordered.Sort((left, right) =>
        {
            int order = IsCanonical(right).CompareTo(IsCanonical(left));
            return order != 0 ? order : string.CompareOrdinal(left, right);
        });
        foreach (string name in ordered)
        {
            if (!DatabaseFileNames.TryParse(name, out DatabaseFileKind kind, out long parsed))
            {
                continue;
            }

            ulong number = (ulong)parsed;
            listing.HighestNumber = Math.Max(listing.HighestNumber, number);
            bool added = kind switch
            {
                DatabaseFileKind.Current => listing.HasCurrent = true,
                DatabaseFileKind.Lock => listing.HasLock = true,
                DatabaseFileKind.Table => listing.Tables.TryAdd(number, name),
                DatabaseFileKind.Log => listing.Logs.TryAdd(number, name),
                DatabaseFileKind.Manifest => listing.Manifests.TryAdd(number, name),
                _ => listing.Temporaries.TryAdd(number, name),
            };
            if (!added)
            {
                listing.Duplicates.Add(new DuplicateFile(kind, number, name));
            }
        }

        return listing;
    }

    private static bool IsCanonical(string name)
    {
        if (!DatabaseFileNames.TryParse(name, out DatabaseFileKind kind, out long number))
        {
            return false;
        }

        return kind switch
        {
            DatabaseFileKind.Table => name == DatabaseFileNames.Table(number),
            DatabaseFileKind.Log => name == DatabaseFileNames.Log(number),
            DatabaseFileKind.Manifest => name == DatabaseFileNames.Manifest(number),
            DatabaseFileKind.Temporary => name == DatabaseFileNames.Temporary(number),
            _ => true,
        };
    }
}

/// <summary>A recognized file whose number another file of the same kind already uses.</summary>
/// <param name="Kind">The file kind.</param>
/// <param name="Number">The shared number.</param>
/// <param name="Name">The non-primary name.</param>
internal readonly record struct DuplicateFile(DatabaseFileKind Kind, ulong Number, string Name);

/// <summary>The files a live verification selected and pinned atomically under the metadata lock.</summary>
internal sealed class LiveCapture : IDisposable
{
    private readonly FilePin _pin;
    private int _disposed;

    private LiveCapture(LsmVersion version, ulong[] walNumbers, ulong manifestNumber, FilePin pin)
    {
        Version = version;
        WalNumbers = walNumbers;
        ManifestNumber = manifestNumber;
        _pin = pin;
    }

    /// <summary>Gets the captured version; the capture holds one reference.</summary>
    public LsmVersion Version { get; }

    /// <summary>Gets the active and immutable WAL numbers in ascending order.</summary>
    public ulong[] WalNumbers { get; }

    /// <summary>Gets the manifest number.</summary>
    public ulong ManifestNumber { get; }

    /// <summary>Acquires the current version and pins its tables, the live WAL segments and the manifest.</summary>
    /// <param name="versions">The started version set.</param>
    /// <returns>The capture; dispose it to release the version and the pin.</returns>
    public static LiveCapture Take(VersionSet versions)
    {
        lock (versions.MetadataLock)
        {
            LsmVersion version = versions.CurrentVersion;
            ReadView view = versions.CurrentView;
            var wals = new List<ulong> { view.Active.WalNumber };
            foreach (MemTableSegment segment in view.Immutables)
            {
                wals.Add(segment.WalNumber);
            }

            wals.Sort();
            ulong manifest = versions.ManifestNumber;
            var tables = new HashSet<ulong>();
            version.AddFileNumbersTo(tables);
            var numbers = new List<ulong>(wals);
            numbers.AddRange(tables);
            if (manifest != 0)
            {
                numbers.Add(manifest);
            }

            version.Acquire();
            return new LiveCapture(version, [.. wals], manifest, versions.PinFiles(numbers.ToArray()));
        }
    }

    /// <summary>Releases the version reference and the pin once.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            Version.Release();
            _pin.Dispose();
        }
    }
}

/// <summary>
/// Verification of a database: offline over a closed directory, or live over the files a session pinned
/// (ARCHITECTURE 9 and 10). Verification never creates, truncates, renames or deletes a file; damage becomes a
/// finding and traversal continues wherever framing allows.
/// </summary>
internal static class DatabaseVerifier
{
    /// <summary>Verifies the closed database in <paramref name="path"/> without a normal open.</summary>
    /// <param name="path">The database directory.</param>
    /// <param name="options">The configured identities.</param>
    /// <param name="fileSystem">The file system.</param>
    /// <param name="ct">Cancellation after locking returns an incomplete report.</param>
    /// <returns>The report.</returns>
    public static async ValueTask<VerifyReport> VerifyOfflineAsync(string path, StratumOptions options,
        IFileSystem fileSystem, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(fileSystem);
        StratumOptions.Validate(options);
        string directory = Path.GetFullPath(path);
        var listing = DatabaseDirectory.Read(fileSystem, directory);
        var findings = new FindingList();
        IDisposable? databaseLock = null;
        if (listing.HasLock)
        {
            databaseLock = fileSystem.AcquireLock(directory, readOnly: true);
        }
        else
        {
            findings.Warning(FindingCodes.LockMissing, "LOCK", 0, 0,
                "The directory has no LOCK file; verification proceeds without the database lock.");
        }

        using (databaseLock)
        {
            var run = new Run(fileSystem, directory, options, findings);
            await run.VerifyOfflineAsync(listing, ct).ConfigureAwait(false);
            return run.CreateReport(ct);
        }
    }

    /// <summary>Verifies the files of an open session through a captured boundary.</summary>
    /// <param name="fileSystem">The file system.</param>
    /// <param name="directory">The database directory.</param>
    /// <param name="options">The session options.</param>
    /// <param name="versions">The session's version set.</param>
    /// <param name="writer">The write queue of a writable session, or <see langword="null"/>.</param>
    /// <param name="recoveryFindings">The WAL findings of the open that created the session.</param>
    /// <param name="capture">The pinned files.</param>
    /// <param name="ct">Cancellation returns an incomplete report.</param>
    /// <returns>The report.</returns>
    public static async ValueTask<VerifyReport> VerifyLiveAsync(IFileSystem fileSystem, string directory,
        StratumOptions options, VersionSet versions, WriteQueue? writer,
        IReadOnlyList<WalRecoveryFinding> recoveryFindings, LiveCapture capture, CancellationToken ct)
    {
        var findings = new FindingList();
        var run = new Run(fileSystem, directory, options, findings);
        long discarded = 0;
        foreach (WalRecoveryFinding finding in recoveryFindings)
        {
            discarded += finding.DiscardedBytes;
            findings.Warning(FindingCodes.RecoveryDiscarded, finding.FileName, finding.Offset, finding.DiscardedBytes,
                string.Create(CultureInfo.InvariantCulture,
                    $"The open of this session discarded {finding.DiscardedBytes} bytes: {finding.Reason}."));
        }

        run.DiscardedWalBytes = discarded;
        WalBoundary? boundary = null;
        if (writer is not null)
        {
            try
            {
                boundary = await writer.SyncBoundaryAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return run.CreateReport(ct);
            }
        }

        long manifestLength = -1;
        if (versions.TryCaptureManifestBoundary(out ulong manifestNumber, out long length)
            && manifestNumber == capture.ManifestNumber)
        {
            manifestLength = length;
        }

        await run.VerifyLiveAsync(capture, boundary, writer is null, manifestLength, ct).ConfigureAwait(false);
        return run.CreateReport(ct);
    }

    /// <summary>The state of one verification.</summary>
    private sealed class Run(IFileSystem fileSystem, string directory, StratumOptions options, FindingList findings)
    {
        private readonly TraversalCounters _counters = new();
        private readonly InternalKeyComparer _comparer = new(options.Comparer);
        private bool _complete = true;

        public long DiscardedWalBytes { get; set; }

        public VerifyReport CreateReport(CancellationToken ct)
        {
            if (ct.IsCancellationRequested)
            {
                _complete = false;
                findings.Warning(FindingCodes.TraversalIncomplete, string.Empty, 0, 0,
                    "Verification was canceled before every file was traversed.");
            }

            return new VerifyReport(_complete, !findings.HasErrors, _counters.Files, _counters.Bytes, DiscardedWalBytes,
                findings.ToSortedList());
        }

        public async ValueTask VerifyOfflineAsync(DatabaseDirectory listing, CancellationToken ct)
        {
            ManifestState? state = null;
            string? manifestName = ReadCurrent(listing);
            if (manifestName is not null && !ct.IsCancellationRequested)
            {
                state = VerifyManifest(manifestName, -1, ct);
            }

            if (ct.IsCancellationRequested)
            {
                return;
            }

            if (!await VerifyDuplicatesAsync(listing, ct).ConfigureAwait(false))
            {
                return;
            }

            List<KeyValuePair<ulong, string>> logs;
            if (state is { IsUsable: true, ReferencesComplete: true })
            {
                foreach (LeveledFile file in state.GetFiles())
                {
                    if (!await VerifyTableAsync(file.File.FileName, file.File, ct).ConfigureAwait(false))
                    {
                        return;
                    }
                }

                ulong logNumber = state.LogNumber!.Value;
                logs = [];
                foreach (KeyValuePair<ulong, string> log in listing.Logs)
                {
                    if (log.Key >= logNumber)
                    {
                        logs.Add(log);
                    }
                }

                if (logs.Count == 0)
                {
                    // An interrupted creation or repair can leave no segment yet; a writable open creates one.
                    findings.Warning(FindingCodes.MissingFile, DatabaseFileNames.Log((long)logNumber), 0, 0,
                        "No write-ahead log segment from the manifest log number on exists; a writable open creates one.");
                }
                else if (logs[0].Key != logNumber)
                {
                    findings.Error(FindingCodes.MissingFile, DatabaseFileNames.Log((long)logNumber), 0, 0,
                        "The write-ahead log segment named by the manifest log number does not exist although later segments do.");
                }
            }
            else
            {
                _complete = false;
                findings.Warning(FindingCodes.TraversalIncomplete, string.Empty, 0, 0,
                    "CURRENT or the manifest is unusable or lost records: every table and log is checked standalone and reference checks are skipped.");
                foreach (KeyValuePair<ulong, string> table in listing.Tables)
                {
                    if (!await VerifyTableAsync(table.Value, null, ct).ConfigureAwait(false))
                    {
                        return;
                    }
                }

                logs = [.. listing.Logs];
            }

            ulong last = 0;
            for (int i = 0; i < logs.Count; i++)
            {
                bool tail = i == logs.Count - 1;
                if (!VerifyLog(logs[i].Value, -1, tail, ref last, out long discarded, out long discardOffset, ct))
                {
                    return;
                }

                if (tail && discarded > 0)
                {
                    DiscardedWalBytes = discarded;
                    findings.Warning(FindingCodes.RecoveryDiscarded, logs[i].Value, discardOffset, discarded,
                        string.Create(CultureInfo.InvariantCulture,
                            $"A writable open would discard the final {discarded} bytes of the newest segment."));
                }
            }
        }

        /// <summary>Checks each file that shares its number with another file of its kind on its own; recovery opens only
        /// one of them, so the ambiguity itself is an error.</summary>
        private async ValueTask<bool> VerifyDuplicatesAsync(DatabaseDirectory listing, CancellationToken ct)
        {
            foreach (DuplicateFile duplicate in listing.Duplicates)
            {
                _complete = false;
                findings.Error(FindingCodes.TraversalIncomplete, duplicate.Name, 0, 0, string.Create(CultureInfo.InvariantCulture,
                    $"The file shares number {duplicate.Number} with another {duplicate.Kind} file; recovery uses only one of them, so this one is checked on its own."));
                if (duplicate.Kind == DatabaseFileKind.Table
                    && !await VerifyTableAsync(duplicate.Name, null, ct).ConfigureAwait(false))
                {
                    return false;
                }

                ulong own = 0;
                if (duplicate.Kind == DatabaseFileKind.Log && !VerifyLog(duplicate.Name, -1, false, ref own, out _, out _, ct))
                {
                    return false;
                }
            }

            return true;
        }

        public async ValueTask VerifyLiveAsync(LiveCapture capture, WalBoundary? boundary, bool readOnly,
            long manifestLength, CancellationToken ct)
        {
            string manifestName = DatabaseFileNames.Manifest((long)capture.ManifestNumber);
            VerifyManifest(manifestName, manifestLength, ct);
            LsmVersion version = capture.Version;
            // A captured version holds well-formed compact pointers by construction; the replayed manifest above checks
            // the persisted ones.
            var files = new List<LeveledFile>();
            for (int level = 0; level < LsmVersion.LevelCount; level++)
            {
                foreach (FileMetadata file in version.GetFiles(level))
                {
                    files.Add(new LeveledFile(level, file));
                }
            }

            LevelChecker.Check(files, _comparer, presorted: true, manifestName, findings);
            foreach (LeveledFile file in files)
            {
                if (ct.IsCancellationRequested
                    || !await VerifyTableAsync(file.File.FileName, file.File, ct).ConfigureAwait(false))
                {
                    return;
                }
            }

            ulong last = 0;
            for (int i = 0; i < capture.WalNumbers.Length; i++)
            {
                ulong number = capture.WalNumbers[i];
                long captured = boundary is { } synced && synced.WalNumber == number ? synced.Length : -1;
                bool tail = readOnly && i == capture.WalNumbers.Length - 1;
                if (!VerifyLog(DatabaseFileNames.Log((long)number), captured, tail, ref last, out _, out _, ct))
                {
                    return;
                }
            }
        }

        private string? ReadCurrent(DatabaseDirectory listing)
        {
            if (!listing.HasCurrent)
            {
                findings.Error(FindingCodes.CurrentInvalid, "CURRENT", 0, 0, "CURRENT does not exist.");
                return null;
            }

            _counters.Files++;
            try
            {
                string name = CurrentFile.Read(fileSystem, directory);
                _counters.Bytes += name.Length + 1;
                return name;
            }
            catch (StratumCorruptionException error)
            {
                findings.Error(FindingCodes.CurrentInvalid, "CURRENT", 0, 0, error.Message);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                _complete = false;
                findings.Error(FindingCodes.CurrentInvalid, "CURRENT", 0, 0, "CURRENT could not be read: " + error.Message);
            }

            return null;
        }

        private ManifestState? VerifyManifest(string name, long capturedLength, CancellationToken ct)
        {
            CapturedFile? file = Open(name, capturedLength, "manifest");
            if (file is null)
            {
                return null;
            }

            using (file)
            {
                ManifestState state = LogVerifier.VerifyManifest(file, name, options, findings, ct, out bool complete);
                _complete &= complete;
                Count(file, name);
                return state;
            }
        }

        private bool VerifyLog(string name, long capturedLength, bool tail, ref ulong lastSequence,
            out long discarded, out long discardOffset, CancellationToken ct)
        {
            discarded = 0;
            discardOffset = 0;
            CapturedFile? file = Open(name, capturedLength, "write-ahead log segment");
            if (file is null)
            {
                return !ct.IsCancellationRequested;
            }

            using (file)
            {
                try
                {
                    WalTraversal traversal = LogVerifier.VerifyWal(file, name, tail, lastSequence, findings, ct);
                    lastSequence = traversal.LastSequence;
                    discarded = traversal.DiscardedBytes;
                    discardOffset = file.Length - discarded;
                    Count(file, name);
                    if (!traversal.Complete)
                    {
                        _complete = false;
                    }

                    return traversal.Complete;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    Unreadable(name, error);
                    return true;
                }
            }
        }

        private async ValueTask<bool> VerifyTableAsync(string name, FileMetadata? expected, CancellationToken ct)
        {
            if (ct.IsCancellationRequested)
            {
                return false;
            }

            bool complete = await TableChecker.VerifyAsync(fileSystem, directory, name, expected, options, findings,
                _counters, ct).ConfigureAwait(false);
            if (!complete)
            {
                _complete = false;
            }

            return complete || !ct.IsCancellationRequested;
        }

        private CapturedFile? Open(string name, long capturedLength, string kind)
        {
            string path = Path.Combine(directory, name);
            if (!fileSystem.FileExists(path))
            {
                findings.Error(FindingCodes.MissingFile, name, 0, 0, "The " + kind + " does not exist.");
                return null;
            }

            IRandomAccessFile? file = null;
            try
            {
                file = fileSystem.OpenFile(path, writable: false, inspection: true);
                return new CapturedFile(file, capturedLength >= 0 ? capturedLength : file.Length);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                file?.Dispose();
                Unreadable(name, error);
                return null;
            }
        }

        private void Count(CapturedFile file, string name)
        {
            _counters.Files++;
            _counters.Bytes += file.BytesRead;
            if (file.Shortened || file.CurrentLength < file.Length)
            {
                findings.Error(FindingCodes.FileLengthChanged, name, 0, file.Length, string.Create(
                    CultureInfo.InvariantCulture,
                    $"The file became shorter than the {file.Length} bytes captured for verification."));
            }
        }

        private void Unreadable(string name, Exception error)
        {
            _complete = false;
            findings.Error(FindingCodes.TraversalIncomplete, name, 0, 0, "The file could not be read: " + error.Message);
        }
    }
}
