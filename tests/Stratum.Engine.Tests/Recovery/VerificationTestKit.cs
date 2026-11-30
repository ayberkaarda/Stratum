using Stratum.Engine.IO;
using Stratum.Engine.Version;
using Stratum.Engine.Wal;
using static Stratum.Engine.Tests.Database.DatabaseTestKit;
using static Stratum.Engine.Tests.Database.LsmTestSupport;

namespace Stratum.Engine.Tests.Recovery;

/// <summary>Builds databases and damages their files for verification and repair tests.</summary>
internal static class VerificationTestKit
{
    /// <summary>Options with small MemTables and tables and no automatic level-0 compaction.</summary>
    internal static StratumOptions Quiet() => Small() with { L0CompactionTrigger = 64, L0SlowdownTrigger = 128, L0StopTrigger = 256 };

    /// <summary>Creates a closed database with <paramref name="count"/> keys flushed into one table per
    /// <paramref name="flushes"/> round, plus <paramref name="unflushed"/> keys left in the write-ahead log.</summary>
    internal static async Task<SortedDictionary<string, string>> CreateAsync(InMemoryFileSystem fileSystem, string path,
        int count = 40, int flushes = 2, int unflushed = 5, StratumOptions? options = null)
    {
        var model = new SortedDictionary<string, string>(StringComparer.Ordinal);
        await using StratumDb db = await OpenAsync(fileSystem, path, options ?? Quiet());
        int next = 0;
        for (int round = 0; round < flushes; round++)
        {
            for (int i = 0; i < count; i++)
            {
                string key = Key((next + i) % (count * flushes));
                string value = "value-" + round + "-" + i;
                await PutAsync(db, key, value);
                model[key] = value;
            }

            next += count / 2;
            await db.FlushAsync(Token);
        }

        for (int i = 0; i < unflushed; i++)
        {
            string key = "tail-" + i;
            await PutAsync(db, key, "tail-value-" + i, SyncMode.Always);
            model[key] = "tail-value-" + i;
        }

        return model;
    }

    /// <summary>Gets every file of the directory with its bytes.</summary>
    internal static SortedDictionary<string, byte[]> Snapshot(IFileSystem fileSystem, string directory)
    {
        var files = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (string file in fileSystem.ListFiles(directory))
        {
            // LOCK is empty and an open session holds it exclusively.
            string name = Path.GetFileName(file);
            files[name] = name == "LOCK" ? [] : ReadFile(fileSystem, file);
        }

        return files;
    }

    internal static void AssertUnchanged(SortedDictionary<string, byte[]> before, IFileSystem fileSystem, string directory)
    {
        SortedDictionary<string, byte[]> after = Snapshot(fileSystem, directory);
        Assert.Equal(before.Keys, after.Keys);
        foreach ((string name, byte[] bytes) in before)
        {
            Assert.True(bytes.AsSpan().SequenceEqual(after[name]), name + " changed.");
        }
    }

    internal static void FlipByte(IFileSystem fileSystem, string path, long offset)
    {
        byte[] bytes = ReadFile(fileSystem, path);
        Overwrite(fileSystem, path, offset, [(byte)(bytes[offset] ^ 0x5A)]);
    }

    internal static string TablePath(IFileSystem fileSystem, string directory, int index = 0) =>
        Path.Combine(directory, FilesOfKind(fileSystem, directory, DatabaseFileKind.Table)[index]);

    internal static string ManifestPath(IFileSystem fileSystem, string directory) =>
        Path.Combine(directory, CurrentFile.Read(fileSystem, directory));

    /// <summary>Gets the blocks of a table as the inspection service describes them.</summary>
    internal static async Task<(IReadOnlyList<BlockDescription> Blocks, SstFooter Footer)> DescribeAsync(
        IFileSystem fileSystem, string path)
    {
        await using SstInspection inspection = await StratumInspection.OpenSstAsync(path, null, fileSystem, Token);
        return (inspection.Blocks, inspection.Footer);
    }

    internal static BlockDescription Block(IReadOnlyList<BlockDescription> blocks, BlockKind kind) =>
        blocks.First(block => block.Kind == kind);

    /// <summary>Reads the live table metadata recorded by the current manifest.</summary>
    internal static List<(int Level, FileMetadata File)> LiveTables(IFileSystem fileSystem, string directory,
        StratumOptions? options = null)
    {
        using var versions = VersionSet.Recover(fileSystem, directory, options ?? new StratumOptions());
        var files = new List<(int, FileMetadata)>();
        for (int level = 0; level < LsmVersion.LevelCount; level++)
        {
            foreach (FileMetadata file in versions.CurrentVersion.GetFiles(level))
            {
                files.Add((level, file));
            }
        }

        return files;
    }

    /// <summary>Writes a manifest of raw edits and points CURRENT at it.</summary>
    internal static string WriteManifest(InMemoryFileSystem fileSystem, string directory, long number, params VersionEdit[] edits)
    {
        string name = DatabaseFileNames.Manifest(number);
        WriteRawLog(fileSystem, directory, name, Array.ConvertAll(edits, edit => edit.Encode()));
        CurrentFile.Replace(fileSystem, directory, number, number + 1);
        return name;
    }

    /// <summary>Writes framed records under an explicit name.</summary>
    internal static long[] WriteRawLog(IFileSystem fileSystem, string directory, string name, params byte[][] records)
    {
        long[] offsets = new long[records.Length + 1];
        using IRandomAccessFile file = fileSystem.CreateFile(Path.Combine(directory, name));
        using (var writer = new LogWriter(file, maxRecordLength: 1024 * 1024 * 1024))
        {
            for (int index = 0; index < records.Length; index++)
            {
                offsets[index] = writer.Length;
                writer.AddRecord(records[index]);
            }

            offsets[records.Length] = writer.Length;
            writer.Sync();
        }

        fileSystem.SyncDirectory(directory);
        return offsets;
    }

    /// <summary>A snapshot edit with the default identities.</summary>
    internal static VersionEdit SnapshotEdit(ulong logNumber, ulong nextFileNumber, ulong lastSequence,
        params (int Level, FileMetadata File)[] files)
    {
        var edit = new VersionEdit
        {
            IsSnapshot = true,
            ComparerName = BytewiseKeyComparer.Instance.Name,
            LogNumber = logNumber,
            NextFileNumber = nextFileNumber,
            LastSequence = lastSequence,
            PrefixExtractorName = string.Empty,
        };
        foreach ((int level, FileMetadata file) in files)
        {
            edit.AddNewFile(level, file);
        }

        return edit;
    }

    internal static InspectionFinding Single(VerifyReport report, string code) =>
        Assert.Single(report.Findings, finding => finding.Code == code);

    internal static bool Has(IReadOnlyList<InspectionFinding> findings, string code, string fileName) =>
        findings.Any(finding => finding.Code == code && finding.FileName == fileName);

    internal static string Describe(IEnumerable<InspectionFinding> findings) =>
        string.Join(Environment.NewLine, findings.Select(finding =>
            $"{finding.Severity} {finding.Code} {finding.FileName}@{finding.Offset}+{finding.Length}: {finding.Message}"));
}
