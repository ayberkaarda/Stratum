using System.Buffers;
using System.Globalization;
using Stratum.Engine.IO;
using Stratum.Engine.Primitives;
using Stratum.Engine.Primitives.Comparers;
using Stratum.Engine.SSTable;
using Stratum.Engine.Version;
using Stratum.Engine.Wal;
using Stratum.Engine.Write;

namespace Stratum.Engine.Recovery;

/// <summary>
/// Offline repair (ARCHITECTURE 10): salvages every checksum-valid table block and every complete, valid WAL record,
/// merges them into one internal-key-sorted run, writes fresh level-0 tables with disjoint user-key ranges and
/// installs them with a snapshot manifest, CURRENT and a fresh empty WAL through the normal durability sequence.
/// Nothing is deleted and no surviving sequence is renumbered.
/// </summary>
internal static class DatabaseRepairer
{
    /// <summary>Repairs the database in <paramref name="path"/>.</summary>
    /// <param name="path">The database directory.</param>
    /// <param name="options">The options; read-only options are rejected.</param>
    /// <param name="fileSystem">The file system.</param>
    /// <param name="reportPath">An optional report path outside the directory.</param>
    /// <param name="ct">Honored until the installation starts.</param>
    /// <returns>The report.</returns>
    public static RepairReport Repair(string path, StratumOptions options, IFileSystem fileSystem, string? reportPath,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(fileSystem);
        StratumOptions.Validate(options);
        if (options.ReadOnly)
        {
            throw new StratumException(StratumErrorCode.ReadOnly, "Repair cannot run with read-only options.");
        }

        string directory = Path.GetFullPath(path);
        string? report = reportPath is null ? null : ValidateReportPath(directory, reportPath);
        ct.ThrowIfCancellationRequested();
        bool lockExisted = DatabaseDirectory.Read(fileSystem, directory).HasLock;
        using (fileSystem.AcquireLock(directory))
        {
            var listing = DatabaseDirectory.Read(fileSystem, directory);
            var preserved = new List<string>(listing.AllNames);
            if (!lockExisted)
            {
                preserved.Remove("LOCK");
            }

            RepairReport result = new Session(fileSystem, directory, options).Run(listing, preserved, ct);
            if (report is not null)
            {
                RepairReportWriter.Write(fileSystem, report, result);
            }

            return result;
        }
    }

    /// <summary>Resolves the report path and rejects one inside the database directory.</summary>
    /// <param name="directory">The full database directory.</param>
    /// <param name="reportPath">The requested report path.</param>
    /// <returns>The full report path.</returns>
    /// <exception cref="ArgumentException">The path is empty or inside the database directory.</exception>
    internal static string ValidateReportPath(string directory, string reportPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(reportPath);
        string full = Path.GetFullPath(reportPath);
        string root = Path.TrimEndingDirectorySeparator(directory);
        StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(Path.TrimEndingDirectorySeparator(full), root, comparison)
            || full.StartsWith(root + Path.DirectorySeparatorChar, comparison))
        {
            throw new ArgumentException("The report path must be outside the database directory.", nameof(reportPath));
        }

        return full;
    }

    /// <summary>One salvaged operation.</summary>
    private sealed class Salvaged(byte[] key, byte[] value, ulong sequence, EntryType type, ulong source, string sourceName,
        long sourceOffset)
    {
        public byte[] Key { get; } = key;

        public byte[] Value { get; } = value;

        public ulong Sequence { get; } = sequence;

        public EntryType Type { get; } = type;

        public ulong Source { get; } = source;

        public string SourceName { get; } = sourceName;

        public long SourceOffset { get; } = sourceOffset;
    }

    /// <summary>The state of one repair under the database lock.</summary>
    private sealed class Session(IFileSystem fileSystem, string directory, StratumOptions options)
    {
        private readonly FindingList _findings = new();
        private readonly List<Salvaged> _entries = [];
        private readonly InternalKeyComparer _comparer = new(options.Comparer);

        public RepairReport Run(DatabaseDirectory listing, List<string> preserved, CancellationToken ct)
        {
            if (!listing.HasDatabaseFiles)
            {
                _findings.Error(FindingCodes.RepairNothingToSalvage, string.Empty, 0, 0,
                    "The directory holds no recognized database file; nothing was installed.");
                return new RepairReport(false, false, null, 0, preserved, _findings.ToSortedList());
            }

            PreviousState previous = ReadPreviousState(listing);
            ulong highest = Math.Max(listing.HighestNumber, previous.NextFileNumber == 0 ? 0 : previous.NextFileNumber - 1);
            foreach (KeyValuePair<ulong, string> table in listing.Tables)
            {
                ct.ThrowIfCancellationRequested();
                SalvageTable(table.Key, table.Value);
            }

            ulong newestLog = listing.Logs.Count == 0 ? 0 : listing.Logs.Keys.Max();
            foreach (KeyValuePair<ulong, string> log in listing.Logs)
            {
                ct.ThrowIfCancellationRequested();
                SalvageLog(log.Key, log.Value, log.Key == newestLog);
            }

            foreach (DuplicateFile duplicate in listing.Duplicates)
            {
                ct.ThrowIfCancellationRequested();
                _findings.Error(FindingCodes.TraversalIncomplete, duplicate.Name, 0, 0, string.Create(CultureInfo.InvariantCulture,
                    $"The file shares number {duplicate.Number} with another {duplicate.Kind} file; both are repair inputs, and copies of one sequence with different bytes are reported as conflicts."));
                if (duplicate.Kind == DatabaseFileKind.Table)
                {
                    SalvageTable(duplicate.Number, duplicate.Name);
                }
                else if (duplicate.Kind == DatabaseFileKind.Log)
                {
                    SalvageLog(duplicate.Number, duplicate.Name, newest: false);
                }
            }

            foreach (KeyValuePair<ulong, string> temporary in listing.Temporaries)
            {
                _findings.Information(FindingCodes.RepairExcludedFile, temporary.Value, 0, 0,
                    "CURRENT staging files are never repair inputs.");
            }

            foreach (LeveledFile reference in previous.References)
            {
                if (!listing.Tables.ContainsKey(reference.File.Number))
                {
                    _findings.Error(FindingCodes.MissingFile, reference.File.FileName, 0, 0, string.Create(
                        CultureInfo.InvariantCulture,
                        $"The manifest references this table (sequences {reference.File.SmallestSequence}..{reference.File.LargestSequence}), which does not exist; operations only it held are lost."));
                }
            }

            ct.ThrowIfCancellationRequested();
            List<Salvaged> run = Merge(out ulong salvagedLast);
            ulong lastSequence = Math.Max(previous.SequenceBound, salvagedLast);
            ulong manifestNumber = Install(run, highest, lastSequence);
            bool preservedPrefix = previous.Certain && !_findings.HasErrors;
            return new RepairReport(true, preservedPrefix, manifestNumber, run.Count, preserved, _findings.ToSortedList());
        }

        /// <summary>Reads what CURRENT and its manifest still prove: the sequence and file-number high-water marks
        /// (a conservative bound from every decoded edit, certain only for an undamaged manifest) and the table
        /// references, which serve as evidence of missing inputs but never restrict them.</summary>
        private PreviousState ReadPreviousState(DatabaseDirectory listing)
        {
            string? manifestName = null;
            string uncertainty = "CURRENT does not exist";
            if (listing.HasCurrent)
            {
                try
                {
                    manifestName = CurrentFile.Read(fileSystem, directory);
                }
                catch (StratumCorruptionException error)
                {
                    uncertainty = "CURRENT is unusable (" + error.Message + ")";
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    uncertainty = "CURRENT could not be read (" + error.Message + ")";
                }
            }

            var previous = new PreviousState();
            if (manifestName is not null)
            {
                var scratch = new FindingList();
                ManifestState? state = null;
                try
                {
                    using IRandomAccessFile file = fileSystem.OpenFile(Path.Combine(directory, manifestName),
                        writable: false, inspection: true);
                    state = LogVerifier.VerifyManifest(file, manifestName, options, scratch, CancellationToken.None, out _);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    uncertainty = "the manifest " + manifestName + " could not be read (" + error.Message + ")";
                }

                if (state is not null)
                {
                    if (state.IdentityMismatch)
                    {
                        throw new StratumException(StratumErrorCode.IdentityMismatch,
                            "The identities recorded in the manifest differ from the configured comparer or prefix extractor.");
                    }

                    previous.NextFileNumber = state.NextFileNumber ?? 0;
                    previous.SequenceBound = state.LastSequence ?? 0;
                    previous.References = state.GetFiles();
                    previous.Certain = state.IsUsable && state.ReferencesComplete && !scratch.HasErrors;
                    if (!previous.Certain)
                    {
                        uncertainty = string.Create(CultureInfo.InvariantCulture,
                            $"the manifest {manifestName} is damaged (the sequence high-water mark is at least {previous.SequenceBound})");
                    }
                }
            }

            foreach (KeyValuePair<ulong, string> manifest in listing.Manifests)
            {
                _findings.Information(FindingCodes.RepairExcludedFile, manifest.Value, 0, 0, manifest.Value == manifestName
                    ? "The manifest contributes only the previous high-water marks and evidence of missing tables; its file references are not repair inputs."
                    : "A manifest not named by CURRENT is not a repair input.");
            }

            if (!previous.Certain)
            {
                _findings.Warning(FindingCodes.RepairSequenceUncertain, manifestName ?? "CURRENT", 0, 0,
                    "The previous sequence high-water mark is not known exactly because " + uncertainty
                    + "; the repaired database does not preserve the normal batch-prefix contract.");
            }

            return previous;
        }

        private void SalvageTable(ulong number, string name)
        {
            string path = Path.Combine(directory, name);
            IRandomAccessFile file;
            try
            {
                file = fileSystem.OpenFile(path, writable: false, inspection: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                _findings.Error(FindingCodes.RepairExcludedFile, name, 0, 0,
                    "The table could not be opened (" + error.Message + "); its entries are lost.");
                return;
            }

            using (file)
            {
                long length = file.Length;
                string? failure;
                try
                {
                    failure = TableSalvager.VisitDataBlocks(file, name, _comparer,
                        (handle, block) => AddBlock(block, number, name, handle),
                        (handle, reason) => _findings.Error(FindingCodes.RepairBlockUnreadable, name, (long)handle.Offset,
                            (long)handle.Size + TableFormat.BlockTrailerSize,
                            "The data block is unreadable (" + reason + "); its operations are lost and their number and sequences are unknown."));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    failure = "the footer or index could not be read: " + error.Message;
                }

                if (failure is null)
                {
                    ProbeMetadata(path, number, name, length);
                }
                else
                {
                    _findings.Error(FindingCodes.RepairExcludedFile, name, 0, length, string.Create(CultureInfo.InvariantCulture,
                        $"The table's footer or index is unusable ({failure}); all {length} bytes are lost and the number and sequences of their operations are unknown."));
                }
            }
        }

        /// <summary>Checks the identities and metadata blocks of a table with a normal open. An identity mismatch
        /// fails the repair; damaged metadata (a filter, the properties or the metaindex) is reported and the data
        /// blocks are still salvaged through the index.</summary>
        private void ProbeMetadata(string path, ulong number, string name, long length)
        {
            try
            {
                IRandomAccessFile probe = fileSystem.OpenFile(path, writable: false, inspection: true);
                TableReader reader;
                try
                {
                    reader = TableReader.Open(probe, name, number, _comparer, options.PrefixExtractor, blockCache: null);
                }
                catch
                {
                    probe.Dispose();
                    throw;
                }

                reader.Dispose();
            }
            catch (StratumCorruptionException error)
            {
                var located = new FindingList();
                TableChecker.LocateDamage(fileSystem, path, name, length, error, located);
                InspectionFinding damage = located.ToSortedList()[0];
                _findings.Warning(FindingCodes.RepairBlockUnreadable, name, damage.Offset, damage.Length,
                    "A metadata block is damaged (" + error.Message + "); the data blocks are salvaged through the index.");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                _findings.Warning(FindingCodes.RepairBlockUnreadable, name, 0, 0,
                    "The metadata blocks could not be read (" + error.Message + "); the data blocks are salvaged through the index.");
            }
        }

        private void AddBlock(BlockReader block, ulong number, string name, TableBlockHandle handle)
        {
            var iterator = new BlockIterator(_comparer);
            iterator.Reset(block);
            for (iterator.SeekToFirst(); iterator.IsValid; iterator.Next())
            {
                ReadOnlySpan<byte> userKey = InternalKey.Parse(iterator.Key, out ulong sequence, out EntryType type);
                _entries.Add(new Salvaged(userKey.ToArray(), iterator.Value.ToArray(), sequence, type, number, name,
                    (long)handle.Offset));
            }
        }

        private void SalvageLog(ulong number, string name, bool newest)
        {
            IRandomAccessFile file;
            try
            {
                file = fileSystem.OpenFile(Path.Combine(directory, name), writable: false, inspection: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                _findings.Error(FindingCodes.RepairExcludedFile, name, 0, 0,
                    "The write-ahead log segment could not be opened (" + error.Message + "); its records are lost.");
                return;
            }

            using (var captured = new CapturedFile(file, file.Length))
            {
                long length = captured.Length;
                using var reader = new LogReader(captured, name);
                var gap = new Gap(_findings, name);
                ulong last = 0;
                while (true)
                {
                    LogReadResult result;
                    ReadOnlySpan<byte> record;
                    try
                    {
                        result = reader.ReadRecord(out record);
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        // Records before the failure stay salvaged; the unread rest is reported as a gap.
                        gap.Open(captured.LastReadOffset, "The segment could not be read (" + error.Message + ").", framing: false, last);
                        gap.Close(length, null, newest: false);
                        return;
                    }

                    if (result == LogReadResult.EndOfFile)
                    {
                        gap.Close(length, null, newest);
                        return;
                    }

                    if (result == LogReadResult.Defect)
                    {
                        gap.Open(reader.DefectOffset, reader.DefectReason ?? "Framing defect.", framing: true, last);
                        continue;
                    }

                    long offset = reader.RecordOffset;
                    WriteBatchStatus status = WriteBatchFormat.Validate(record, out ulong first, out uint count);
                    if (status != WriteBatchStatus.Valid)
                    {
                        gap.Open(offset, "The record payload is not a valid batch: " + WriteBatchFormat.Describe(status) + ".",
                            framing: false, last);
                        continue;
                    }

                    if (first <= last)
                    {
                        gap.Open(offset, string.Create(CultureInfo.InvariantCulture,
                            $"Out-of-order group: the first sequence {first} does not exceed the preceding record's last sequence {last}."),
                            framing: false, last);
                        continue;
                    }

                    gap.Close(offset, first, newest: false);
                    var batch = new WriteBatchReader(record);
                    ulong sequence = first;
                    while (batch.TryReadNext(out EntryType type, out ReadOnlySpan<byte> key, out ReadOnlySpan<byte> value))
                    {
                        _entries.Add(new Salvaged(key.ToArray(), value.ToArray(), sequence++, type, number, name, offset));
                    }

                    last = first + count - 1;
                }
            }
        }

        /// <summary>Sorts every salvaged operation into internal-key order and removes duplicates of one sequence:
        /// the copy from the higher file number wins, and differing bytes are reported.</summary>
        private List<Salvaged> Merge(out ulong lastSequence)
        {
            IKeyComparer user = options.Comparer;
            _entries.Sort((left, right) =>
            {
                int order = user.Compare(left.Key, right.Key);
                if (order == 0)
                {
                    order = right.Sequence.CompareTo(left.Sequence);
                }

                order = order != 0 ? order : right.Source.CompareTo(left.Source);
                return order != 0 ? order : string.CompareOrdinal(left.SourceName, right.SourceName);
            });
            var run = new List<Salvaged>(_entries.Count);
            lastSequence = 0;
            foreach (Salvaged entry in _entries)
            {
                if (run.Count != 0 && run[^1].Sequence == entry.Sequence && user.Compare(run[^1].Key, entry.Key) == 0)
                {
                    Salvaged kept = run[^1];
                    if (kept.Type != entry.Type || !kept.Value.AsSpan().SequenceEqual(entry.Value))
                    {
                        _findings.Error(FindingCodes.RepairKeyConflict, entry.SourceName, entry.SourceOffset, 0,
                            string.Create(CultureInfo.InvariantCulture,
                                $"Sequence {entry.Sequence} holds different bytes in {kept.SourceName}; the copy from the higher file number {kept.Source} is kept."));
                    }

                    continue;
                }

                run.Add(entry);
                lastSequence = Math.Max(lastSequence, entry.Sequence);
            }

            _entries.Clear();
            return run;
        }

        /// <summary>Writes the outputs and installs them: outputs synced, directory synced, a fresh WAL created and
        /// its name made durable, then a snapshot manifest and CURRENT.</summary>
        private ulong Install(List<Salvaged> run, ulong highest, ulong lastSequence)
        {
            using var versions = VersionSet.CreateEmpty(fileSystem, directory, options);
            if (highest != 0)
            {
                versions.MarkFileNumberUsed(highest);
            }

            List<FileMetadata> outputs = WriteOutputs(versions, run);
            for (int i = 1; i < outputs.Count; i++)
            {
                if (options.Comparer.Compare(outputs[i - 1].LargestUserKey, outputs[i].SmallestUserKey) >= 0)
                {
                    throw new InvalidOperationException("Repair outputs must have disjoint user-key ranges.");
                }
            }

            fileSystem.SyncDirectory(directory);

            // The fresh segment is numbered above every existing file but created only after CURRENT names the new
            // manifest: before that point it would become the newest segment of the original state and turn a torn
            // tail of the original newest segment into earlier-segment damage. A crash after CURRENT and before the
            // segment exists leaves a repaired state whose next writable open creates the segment itself.
            ulong logNumber = versions.AllocateFileNumber();
            var edit = new VersionEdit { LogNumber = logNumber, LastSequence = lastSequence };
            foreach (FileMetadata output in outputs)
            {
                edit.AddNewFile(0, output);
            }

            versions.ApplyRecovered(edit);
            versions.WriteSnapshotManifest();
            using (fileSystem.CreateFile(Path.Combine(directory, DatabaseFileNames.Log((long)logNumber))))
            {
                fileSystem.SyncDirectory(directory);
            }

            return versions.ManifestNumber;
        }

        /// <summary>Writes the run into tables of about <see cref="StratumOptions.TargetFileBytes"/>, cutting only
        /// between distinct user keys.</summary>
        private List<FileMetadata> WriteOutputs(VersionSet versions, List<Salvaged> run)
        {
            var outputs = new List<FileMetadata>();
            var builderOptions = TableBuilderOptions.From(options, TimeProvider.System.GetUtcNow());
            byte[] key = ArrayPool<byte>.Shared.Rent(InternalKey.GetEncodedLength(InternalKey.MaxUserKeyLength));
            try
            {
                int index = 0;
                while (index < run.Count)
                {
                    ulong number = versions.AllocatePendingFileNumber();
                    string name = DatabaseFileNames.Table((long)number);
                    TableBuildResult result;
                    using (IRandomAccessFile file = fileSystem.CreateFile(Path.Combine(directory, name)))
                    using (var builder = new TableBuilder(file, name, builderOptions))
                    {
                        do
                        {
                            Salvaged entry = run[index++];
                            int length = InternalKey.Encode(key, entry.Key, entry.Sequence, entry.Type);
                            builder.Add(key.AsSpan(0, length), entry.Value);
                        }
                        while (index < run.Count && (builder.EstimatedFileSize < options.TargetFileBytes
                            || options.Comparer.Compare(run[index].Key, run[index - 1].Key) == 0));

                        result = builder.Finish();
                    }

                    outputs.Add(new FileMetadata(number, result.FileSize, result.SmallestKey, result.LargestKey,
                        result.SmallestSequence, result.LargestSequence));
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(key);
            }

            return outputs;
        }

    }

    /// <summary>What the previous metadata still proves.</summary>
    private sealed class PreviousState
    {
        public bool Certain { get; set; }

        public ulong SequenceBound { get; set; }

        public ulong NextFileNumber { get; set; }

        public List<LeveledFile> References { get; set; } = [];
    }

    /// <summary>A skipped WAL range, closed at the next accepted record or the end of the segment.</summary>
    private struct Gap(FindingList findings, string name)
    {
        private long _offset = -1;
        private string _reason = string.Empty;
        private bool _framing;
        private ulong _before;

        public void Open(long offset, string reason, bool framing, ulong before)
        {
            if (_offset < 0)
            {
                _offset = offset;
                _reason = reason;
                _framing = framing;
                _before = before;
            }
        }

        public void Close(long end, ulong? nextSequence, bool newest)
        {
            if (_offset < 0)
            {
                return;
            }

            string sequences = nextSequence is { } next && next > _before + 1
                ? string.Create(CultureInfo.InvariantCulture, $" Sequences {_before + 1}..{next - 1} are missing.")
                : nextSequence is null ? " The number and sequences of the skipped operations are unknown."
                : string.Empty;
            string message = string.Create(CultureInfo.InvariantCulture,
                $"{_reason} Bytes {_offset}..{end} are skipped.{sequences}");
            findings.Add(newest && _framing ? FindingSeverity.Warning : FindingSeverity.Error, FindingCodes.RepairWalGap,
                name, _offset, end - _offset, message);
            _offset = -1;
        }
    }
}
