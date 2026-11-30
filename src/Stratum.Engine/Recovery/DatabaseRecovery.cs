using System.Globalization;
using Stratum.Engine.Compaction;
using Stratum.Engine.IO;
using Stratum.Engine.MemTable;
using Stratum.Engine.Primitives.Comparers;
using Stratum.Engine.Read;
using Stratum.Engine.SSTable;
using Stratum.Engine.Version;

namespace Stratum.Engine.Recovery;

/// <summary>
/// Creates or recovers the durable state of a locked database directory (ARCHITECTURE 9): CURRENT and manifest replay
/// through <see cref="VersionSet"/>, WAL replay of every live segment into its own MemTable, recovery flushes and the
/// fresh snapshot manifest of a writable open.
/// </summary>
/// <remarks>
/// <para>
/// A writable open flushes every recovered segment except the last into a level-0 table, keeps the last segment and
/// its MemTable active when the MemTable is below <see cref="StratumOptions.MemTableBytes"/> (appending after its
/// validated length) and otherwise flushes it too and creates a fresh durably named segment. It then writes a fresh
/// snapshot manifest and replaces CURRENT; until that commit nothing is appended to the old manifest and every
/// replayed segment and recovery output stays protected, so an interrupted recovery can safely repeat.
/// </para>
/// <para>
/// A read-only open performs no write of any kind: segments are replayed in memory with the same cutoffs and every
/// segment keeps its own MemTable, the last one active and the earlier ones as immutable MemTables.
/// </para>
/// </remarks>
internal static class DatabaseRecovery
{
    /// <summary>Creates or recovers the database in <paramref name="directory"/>, whose lock the caller holds.</summary>
    /// <param name="fileSystem">The file system.</param>
    /// <param name="directory">The full database directory path.</param>
    /// <param name="options">The validated options.</param>
    /// <param name="manifestRollBytes">The manifest size that triggers a roll.</param>
    /// <param name="timeProvider">The clock for recovery table creation times.</param>
    /// <returns>The recovered state; the version set is not started yet.</returns>
    /// <exception cref="InvalidOperationException">The database does not exist and may not be created, or it exists
    /// and <see cref="StratumOptions.ErrorIfExists"/> is set.</exception>
    /// <exception cref="StratumCorruptionException">The stored state is damaged beyond the recovery policy.</exception>
    /// <exception cref="StratumException"><see cref="StratumErrorCode.IdentityMismatch"/> for a different comparer
    /// or prefix extractor.</exception>
    public static RecoveredDatabase Open(IFileSystem fileSystem, string directory, StratumOptions options,
        long manifestRollBytes, TimeProvider timeProvider)
    {
        var listing = DirectoryListing.Read(fileSystem, directory);
        if (!listing.HasCurrent)
        {
            return Create(fileSystem, directory, options, manifestRollBytes, listing);
        }

        if (options.ErrorIfExists)
        {
            throw new InvalidOperationException("The database already exists.");
        }

        var versions = VersionSet.Recover(fileSystem, directory, options, manifestRollBytes);
        var session = new RecoverySession(fileSystem, directory, options, versions, timeProvider);
        try
        {
            if (!options.ReadOnly)
            {
                foreach (DirectoryEntry entry in listing.Numbered)
                {
                    versions.MarkFileNumberUsed((ulong)entry.Number);
                }
            }

            CheckReferencedTables(versions.CurrentVersion, listing);
            List<WalSegment> segments = listing.SegmentsFrom(versions.LogNumber);
            return options.ReadOnly ? session.ReplayReadOnly(segments) : session.ReplayWritable(segments);
        }
        catch
        {
            session.Abandon();
            throw;
        }
    }

    private static RecoveredDatabase Create(IFileSystem fileSystem, string directory, StratumOptions options,
        long manifestRollBytes, DirectoryListing listing)
    {
        // Only an interrupted creation may lack CURRENT: nothing but LOCK, staging files, manifests and empty
        // segments. Any other file, including an unrelated one, makes the missing CURRENT corruption; nothing is
        // deleted then.
        if (listing.UnrecognizedName is { } unrelated)
        {
            throw new StratumCorruptionException(
                "CURRENT is missing although the directory holds the unrelated file " + unrelated + ".", "CURRENT");
        }

        foreach (DirectoryEntry entry in listing.Numbered)
        {
            if (entry.Kind == DatabaseFileKind.Table
                || (entry.Kind == DatabaseFileKind.Log && FileLength(fileSystem, directory, entry.Name) != 0))
            {
                throw new StratumCorruptionException(
                    "CURRENT is missing although the database holds " + entry.Name + ".", "CURRENT");
            }
        }

        if (options.ReadOnly || !options.CreateIfMissing)
        {
            throw new InvalidOperationException("The database does not exist.");
        }

        var versions = VersionSet.CreateEmpty(fileSystem, directory, options, manifestRollBytes);
        IRandomAccessFile? file = null;
        try
        {
            if (listing.Numbered.Count != 0)
            {
                foreach (DirectoryEntry entry in listing.Numbered)
                {
                    versions.MarkFileNumberUsed((ulong)entry.Number);
                    fileSystem.DeleteFile(Path.Combine(directory, entry.Name));
                }

                fileSystem.SyncDirectory(directory);
            }

            ulong number = versions.AllocateFileNumber();
            file = CreateSegment(fileSystem, directory, number);
            versions.ApplyRecovered(new VersionEdit { LogNumber = number, LastSequence = 0 });
            versions.WriteSnapshotManifest();
            var active = new MemTableSegment(NewTable(options, number), number);
            return new RecoveredDatabase(versions, active, [], file, 0, 0, []);
        }
        catch
        {
            file?.Dispose();
            versions.Dispose();
            throw;
        }
    }

    private static void CheckReferencedTables(LsmVersion version, DirectoryListing listing)
    {
        for (int level = 0; level < LsmVersion.LevelCount; level++)
        {
            foreach (FileMetadata table in version.GetFiles(level))
            {
                if (!listing.ContainsTable(table.Number))
                {
                    throw new StratumCorruptionException("The manifest references a missing table.", table.FileName);
                }
            }
        }
    }

    private static long FileLength(IFileSystem fileSystem, string directory, string name)
    {
        using IRandomAccessFile file = fileSystem.OpenFile(Path.Combine(directory, name));
        return file.Length;
    }

    private static IRandomAccessFile CreateSegment(IFileSystem fileSystem, string directory, ulong number)
    {
        IRandomAccessFile file = fileSystem.CreateFile(Path.Combine(directory, DatabaseFileNames.Log((long)number)));
        try
        {
            fileSystem.SyncDirectory(directory);
            return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    private static SkipListMemTable NewTable(StratumOptions options, ulong walNumber) =>
        new(new InternalKeyComparer(options.Comparer), (uint)walNumber);

    /// <summary>The mutable state of one recovery: owned resources are released by <see cref="Abandon"/> on
    /// failure.</summary>
    private sealed class RecoverySession(IFileSystem fileSystem, string directory, StratumOptions options,
        VersionSet versions, TimeProvider timeProvider)
    {
        private readonly List<WalRecoveryFinding> _findings = [];
        private readonly List<ulong> _pending = [];
        private IRandomAccessFile? _file;
        private ulong _lastSequence;

        public RecoveredDatabase ReplayReadOnly(List<WalSegment> segments)
        {
            var immutables = new List<MemTableSegment>(segments.Count);
            MemTableSegment? active = null;
            for (int index = 0; index < segments.Count; index++)
            {
                bool last = index == segments.Count - 1;
                MemTableSegment segment = Replay(segments[index], last, writable: false, keepOpen: false);
                if (last)
                {
                    active = segment;
                }
                else
                {
                    immutables.Insert(0, segment);
                }
            }

            ulong logNumber = Math.Max(1, versions.LogNumber);
            active ??= new MemTableSegment(NewTable(options, logNumber), logNumber);
            ulong visible = Math.Max(versions.LastSequence, _lastSequence);
            return new RecoveredDatabase(versions, active, immutables, null, 0, visible, [.. _findings]);
        }

        public RecoveredDatabase ReplayWritable(List<WalSegment> segments)
        {
            MemTableSegment? active = null;
            for (int index = 0; index < segments.Count; index++)
            {
                bool last = index == segments.Count - 1;
                MemTableSegment segment = Replay(segments[index], last, writable: true, keepOpen: last);
                if (!last)
                {
                    // An earlier segment is never kept: its records become a level-0 table and LogNumber moves on.
                    Flush(segment, new VersionEdit { LogNumber = (ulong)segments[index + 1].Number });
                }
                else if (segment.Table.ApproximateMemoryUsage < options.MemTableBytes)
                {
                    active = segment;
                }
                else
                {
                    _file!.Dispose();
                    _file = null;
                    Flush(segment, new VersionEdit());
                }
            }

            long length = 0;
            if (active is null)
            {
                ulong number = versions.AllocateFileNumber();
                _file = CreateSegment(fileSystem, directory, number);
                active = new MemTableSegment(NewTable(options, number), number);
            }
            else
            {
                length = _file!.Length;
            }

            ulong visible = Math.Max(versions.LastSequence, _lastSequence);
            versions.ApplyRecovered(new VersionEdit { LogNumber = active.WalNumber, LastSequence = visible });
            versions.WriteSnapshotManifest();
            foreach (ulong number in _pending)
            {
                versions.ReleasePendingFileNumber(number);
            }

            _pending.Clear();
            IRandomAccessFile file = _file!;
            _file = null;
            return new RecoveredDatabase(versions, active, [], file, length, visible, [.. _findings]);
        }

        public void Abandon()
        {
            _file?.Dispose();
            versions.Dispose();
        }

        private MemTableSegment Replay(WalSegment segment, bool last, bool writable, bool keepOpen)
        {
            SkipListMemTable table = NewTable(options, (ulong)segment.Number);
            IRandomAccessFile file = fileSystem.OpenFile(Path.Combine(directory, segment.FileName), writable && last);
            try
            {
                WalReplay.ReplaySegment(file, segment.FileName, last, writable, options.ParanoidChecks, table, _findings,
                    ref _lastSequence);
            }
            catch
            {
                file.Dispose();
                throw;
            }

            if (keepOpen)
            {
                _file = file;
            }
            else
            {
                file.Dispose();
            }

            return new MemTableSegment(table, (ulong)segment.Number);
        }

        private void Flush(MemTableSegment segment, VersionEdit edit)
        {
            ulong number = versions.AllocatePendingFileNumber();
            _pending.Add(number);
            FileMetadata? table = FlushJob.WriteLevel0Table(fileSystem, directory, number, segment.Table,
                TableBuilderOptions.From(options, timeProvider.GetUtcNow()), CancellationToken.None);
            if (table is not null)
            {
                edit.AddNewFile(0, table);
            }

            versions.ApplyRecovered(edit);
        }
    }

    /// <summary>The recognized files of a database directory.</summary>
    private sealed class DirectoryListing
    {
        private readonly HashSet<long> _tables = [];
        private readonly List<WalSegment> _logs = [];

        public bool HasCurrent { get; private set; }

        public string? UnrecognizedName { get; private set; }

        public List<DirectoryEntry> Numbered { get; } = [];

        public static DirectoryListing Read(IFileSystem fileSystem, string directory)
        {
            var listing = new DirectoryListing();
            foreach (string path in fileSystem.ListFiles(directory))
            {
                string name = Path.GetFileName(path);
                if (!DatabaseFileNames.TryParse(name, out DatabaseFileKind kind, out long number))
                {
                    listing.UnrecognizedName ??= name;
                    continue;
                }

                switch (kind)
                {
                    case DatabaseFileKind.Current:
                        listing.HasCurrent = true;
                        break;
                    case DatabaseFileKind.Lock:
                        break;
                    default:
                        listing.Numbered.Add(new DirectoryEntry(kind, number, name));
                        if (kind == DatabaseFileKind.Table)
                        {
                            listing._tables.Add(number);
                        }
                        else if (kind == DatabaseFileKind.Log)
                        {
                            listing._logs.Add(new WalSegment(number, name));
                        }

                        break;
                }
            }

            listing._logs.Sort(static (left, right) => left.Number.CompareTo(right.Number));
            return listing;
        }

        public bool ContainsTable(ulong number) => _tables.Contains((long)number);

        public List<WalSegment> SegmentsFrom(ulong logNumber)
        {
            var segments = new List<WalSegment>();
            foreach (WalSegment segment in _logs)
            {
                if ((ulong)segment.Number < logNumber)
                {
                    continue;
                }

                if (segments.Count != 0 && segments[^1].Number == segment.Number)
                {
                    throw new StratumCorruptionException(string.Create(CultureInfo.InvariantCulture,
                        $"The write-ahead log segments {segments[^1].FileName} and {segment.FileName} share one file number."),
                        segment.FileName);
                }

                segments.Add(segment);
            }

            return segments;
        }
    }

    private readonly record struct DirectoryEntry(DatabaseFileKind Kind, long Number, string Name);
}

/// <summary>The state produced by <see cref="DatabaseRecovery.Open"/>; ownership passes to the caller.</summary>
/// <param name="Versions">The recovered version set, not started.</param>
/// <param name="Active">The active MemTable segment.</param>
/// <param name="ImmutablesNewestFirst">The immutable MemTables of a read-only open, newest first; empty when
/// writable.</param>
/// <param name="ActiveFile">The writable segment of <paramref name="Active"/>; null for a read-only open.</param>
/// <param name="ActiveLength">The validated, durable length of <paramref name="ActiveFile"/>.</param>
/// <param name="VisibleSequence">The recovered visible sequence: the manifest LastSequence or the last accepted WAL
/// sequence, whichever is larger.</param>
/// <param name="Findings">The WAL replay findings in file order.</param>
internal sealed record RecoveredDatabase(
    VersionSet Versions,
    MemTableSegment Active,
    IReadOnlyList<MemTableSegment> ImmutablesNewestFirst,
    IRandomAccessFile? ActiveFile,
    long ActiveLength,
    ulong VisibleSequence,
    WalRecoveryFinding[] Findings);
