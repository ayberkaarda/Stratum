using Stratum.Engine.Cache;
using Stratum.Engine.IO;
using Stratum.Engine.MemTable;
using Stratum.Engine.Primitives;
using Stratum.Engine.Read;
using Stratum.Engine.Recovery;
using Stratum.Engine.Version;
using Stratum.Engine.Wal;
using Stratum.Engine.Write;

namespace Stratum.Engine.Tests.Compaction;

/// <summary>Builds and recovers databases through the production version set and WAL replay.</summary>
internal static class ProductionVersions
{
    /// <summary>Encodes one WAL record payload for a batch of entries with consecutive sequences.</summary>
    public static byte[] Record(IReadOnlyList<Entry> batch)
    {
        using var writeBatch = new WriteBatch();
        foreach (Entry entry in batch)
        {
            if (entry.Type == Stratum.EntryType.Put)
            {
                writeBatch.Put(CompactionTestKit.Bytes(entry.Key), CompactionTestKit.Bytes(entry.Value));
            }
            else
            {
                writeBatch.Delete(CompactionTestKit.Bytes(entry.Key));
            }
        }

        writeBatch.GetShape(out int count, out int size);
        byte[] record = new byte[size];
        Assert.True(writeBatch.TryCopyTo(record, out _, out _));
        WriteBatchFormat.WriteHeader(record, batch[0].Sequence, (uint)count);
        return record;
    }

    /// <summary>Writes a durable WAL segment holding every batch as one record.</summary>
    public static void WriteWal(CompactionTestKit kit, ulong number, IReadOnlyList<IReadOnlyList<Entry>> batches)
    {
        using (IRandomAccessFile file = kit.FileSystem.CreateFile(WalPath(kit, number)))
        using (var writer = new LogWriter(file))
        {
            foreach (IReadOnlyList<Entry> batch in batches)
            {
                writer.AddRecord(Record(batch));
            }

            writer.Sync();
        }

        kit.FileSystem.SyncDirectory(kit.Directory);
    }

    public static string WalPath(CompactionTestKit kit, ulong number) =>
        Path.Combine(kit.Directory, DatabaseFileNames.Log((long)number));

    /// <summary>Replays one WAL segment read-only through the production replay into a new MemTable.</summary>
    public static MemTableSegment Replay(IFileSystem fileSystem, CompactionTestKit kit, ulong number, ref ulong lastSequence)
    {
        var table = new SkipListMemTable(kit.Comparer, (uint)number);
        var findings = new List<WalRecoveryFinding>();
        using IRandomAccessFile file = fileSystem.OpenFile(WalPath(kit, number));
        WalReplay.ReplaySegment(file, DatabaseFileNames.Log((long)number), last: false, writable: false,
            paranoidChecks: true, table, findings, ref lastSequence);
        Assert.Empty(findings);
        return new MemTableSegment(table, number);
    }

    /// <summary>Creates a started version set: tables installed, LogNumber set, a snapshot manifest and CURRENT
    /// written, the view published.</summary>
    public static VersionSet Create(CompactionTestKit kit, IFileSystem fileSystem, ulong logNumber,
        MemTableSegment active, IReadOnlyList<MemTableSegment> immutablesNewestFirst, ulong visibleSequence,
        params (int Level, FileMetadata File)[] files)
    {
        var versions = VersionSet.CreateEmpty(fileSystem, kit.Directory, kit.Options);
        var edit = new VersionEdit { LogNumber = logNumber, LastSequence = visibleSequence };
        foreach ((int level, FileMetadata file) in files)
        {
            versions.MarkFileNumberUsed(file.Number);
            edit.AddNewFile(level, file);
        }

        versions.MarkFileNumberUsed(active.WalNumber);
        versions.ApplyRecovered(edit);
        versions.WriteSnapshotManifest();
        versions.Start(active, immutablesNewestFirst, visibleSequence);
        return versions;
    }

    /// <summary>Recovers the version set and every WAL segment at or above its LogNumber; returns every entry
    /// visible in tables and MemTables, plus the recovered LogNumber and version.</summary>
    public static List<Entry> RecoverEntries(CompactionTestKit kit, ulong[] walNumbers, out ulong logNumber,
        out List<FileMetadata>[] levels)
    {
        using var recovered = VersionSet.Recover(kit.FileSystem, kit.Directory, kit.Options);
        logNumber = recovered.LogNumber;
        levels = new List<FileMetadata>[LsmVersion.LevelCount];
        var entries = new List<Entry>();
        using var tables = new TableCache(kit.FileSystem, kit.Directory, 4, kit.Comparer, null, null);
        for (int level = 0; level < LsmVersion.LevelCount; level++)
        {
            levels[level] = [.. recovered.CurrentVersion.GetFiles(level)];
            foreach (FileMetadata file in levels[level])
            {
                Assert.True(kit.FileSystem.FileExists(kit.PathOf(file.Number)), $"{file.FileName} is missing");
                Assert.Equal(file.Size, FlushJobTests.ReadAll(kit.FileSystem, kit.PathOf(file.Number)).Length);
                entries.AddRange(kit.ReadTable(file.Number, tables));
            }
        }

        ulong last = 0;
        foreach (ulong number in walNumbers)
        {
            if (number >= logNumber)
            {
                Assert.True(kit.FileSystem.FileExists(WalPath(kit, number)), $"WAL {number} is missing");
                MemTableSegment segment = Replay(kit.FileSystem, kit, number, ref last);
                MemTableIterator cursor = segment.Table.CreateIterator();
                for (cursor.SeekToFirst(); cursor.IsValid; cursor.Next())
                {
                    entries.Add(new Entry(CompactionTestKit.Text(cursor.UserKey), InternalKey.GetSequence(cursor.Trailer),
                        InternalKey.GetEntryType(cursor.Trailer), CompactionTestKit.Text(cursor.Value)));
                }
            }
        }

        return entries;
    }

    /// <summary>The newest entry per user key, with a deleted key absent.</summary>
    public static List<Entry> Newest(IEnumerable<Entry> entries)
    {
        var sorted = new List<Entry>(entries);
        sorted.Sort(CompactionTestKit.CompareEntries);
        var newest = new List<Entry>();
        string? previous = null;
        foreach (Entry entry in sorted)
        {
            if (entry.Key != previous && entry.Type == Stratum.EntryType.Put)
            {
                newest.Add(entry);
            }

            previous = entry.Key;
        }

        return newest;
    }
}
