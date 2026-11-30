using Stratum.Engine.IO;
using static Stratum.Engine.Tests.Database.DatabaseTestKit;
using static Stratum.Engine.Tests.Database.LsmTestSupport;
using static Stratum.Engine.Tests.Recovery.VerificationTestKit;

namespace Stratum.Engine.Tests.Database;

public sealed class VerificationTests
{
    private static readonly FileSystemOperation[] Mutations =
    [
        FileSystemOperation.CreateDirectory, FileSystemOperation.Create, FileSystemOperation.Write,
        FileSystemOperation.Truncate, FileSystemOperation.Flush, FileSystemOperation.Rename,
        FileSystemOperation.Delete, FileSystemOperation.SyncDirectory,
    ];

    [Fact]
    public async Task Live_verify_of_a_healthy_database_covers_every_live_file()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        var model = new SortedDictionary<string, string>();
        await using StratumDb db = await StratumDb.OpenAsync(path, Small(), fileSystem, manifestRollBytes: 256, Token);
        for (int round = 0; round < 5; round++)
        {
            await ApplyWorkloadAsync(db, model, round, 150, 100);
            await db.FlushAsync(Token);
        }

        await db.CompactRangeAsync(null, null, Token);
        await ApplyWorkloadAsync(db, model, 50, 60, 100);
        await WaitForQuiescenceAsync(db);

        VersionDescription version = db.DescribeCurrentVersion();
        VerifyReport report = await db.VerifyAsync(Token);
        Assert.True(report.IsValid && report.Complete, Describe(report.Findings));
        Assert.Empty(report.Findings);
        Assert.True(version.ManifestNumber > 3, "The manifest rolled.");
        Assert.Contains(version.Files, file => file.Level > 0);
        VersionDescription after = db.DescribeCurrentVersion();
        Assert.Equal(version.Files.Count, after.Files.Count);
        Assert.Equal(version.Files.Count + version.LiveWalNumbers.Count + 1, report.FilesChecked);
        long tableBytes = version.Files.Sum(file => file.SizeBytes);
        Assert.True(report.BytesChecked > tableBytes);
        Assert.Equal(0, report.DiscardedWalBytes);
        AssertMatches(db, model, 100);
    }

    [Fact]
    public async Task Live_verify_runs_while_writers_continue_without_false_findings()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        await using StratumDb db = await OpenAsync(fileSystem, path, Small());
        using var stop = new CancellationTokenSource();
        var writer = Task.Run(async () =>
        {
            var random = new Random(7);
            for (int index = 0; index < 3000 && !stop.IsCancellationRequested; index++)
            {
                await PutAsync(db, Key(random.Next(400)), new string('w', random.Next(1, 200)),
                    index % 7 == 0 ? SyncMode.Always : SyncMode.None);
                if (index % 500 == 499)
                {
                    await db.FlushAsync(Token);
                }
            }
        }, Token);

        for (int pass = 0; pass < 8; pass++)
        {
            VerifyReport report = await db.VerifyAsync(Token);
            Assert.True(report.IsValid && report.Complete, Describe(report.Findings));
        }

        await stop.CancelAsync();
        await writer;
        VerifyReport final = await db.VerifyAsync(Token);
        Assert.True(final.IsValid && final.Complete, Describe(final.Findings));
    }

    [Fact]
    public async Task Read_only_session_verify_performs_no_write_or_sync_and_reports_the_recovery_discard()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        await CreateAsync(fileSystem, path);
        string log = Path.Combine(path, FilesOfKind(fileSystem, path, DatabaseFileKind.Log)[^1]);
        Truncate(fileSystem, log, ReadFile(fileSystem, log).Length - 2);
        SortedDictionary<string, byte[]> before = Snapshot(fileSystem, path);

        await using StratumDb db = await OpenAsync(fileSystem, path, Quiet() with { ReadOnly = true });
        long discarded = Assert.Single(db.RecoveryFindings).DiscardedBytes;
        fileSystem.ClearBoundaries();
        VerifyReport report = await db.VerifyAsync(Token);
        Assert.DoesNotContain(fileSystem.Boundaries, boundary => Array.IndexOf(Mutations, boundary.Operation) >= 0);
        Assert.True(report.IsValid && report.Complete, Describe(report.Findings));
        Assert.Equal(discarded, report.DiscardedWalBytes);
        InspectionFinding recovery = Single(report, "recovery-discarded");
        Assert.Equal((Path.GetFileName(log), discarded), (recovery.FileName, recovery.Length));
        Assert.Equal(FindingSeverity.Warning, Single(report, "log-torn-tail").Severity);
        AssertUnchanged(before, fileSystem, path);
    }

    [Fact]
    public async Task Writable_session_verify_syncs_only_the_active_segment_and_reports_damage()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        await CreateAsync(fileSystem, path);
        string table = TablePath(fileSystem, path);
        (IReadOnlyList<BlockDescription> blocks, _) = await DescribeAsync(fileSystem, table);
        BlockDescription data = Block(blocks, BlockKind.Data);
        FlipByte(fileSystem, table, (long)data.Handle.Offset + 2);

        await using StratumDb db = await OpenAsync(fileSystem, path, Quiet());
        await PutAsync(db, "fresh", "1");
        fileSystem.ClearBoundaries();
        VerifyReport report = await db.VerifyAsync(Token);
        FileSystemBoundary[] mutations = Array.FindAll(fileSystem.Boundaries,
            boundary => Array.IndexOf(Mutations, boundary.Operation) >= 0 && boundary.Timing == FaultTiming.Before);
        FileSystemBoundary sync = Assert.Single(mutations);
        Assert.Equal(FileSystemOperation.Flush, sync.Operation);
        Assert.EndsWith(".log", sync.Path, StringComparison.Ordinal);
        Assert.False(report.IsValid);
        Assert.True(report.Complete);
        InspectionFinding finding = Single(report, "block-checksum-mismatch");
        Assert.Equal((Path.GetFileName(table), (long)data.Handle.Offset), (finding.FileName, finding.Offset));
    }

    [Fact]
    public async Task Pinned_files_survive_compaction_and_collection_until_verify_releases_them()
    {
        using var gated = new GatedFileSystem(new InMemoryFileSystem(),
            file => Path.GetFileName(file).StartsWith("MANIFEST-", StringComparison.Ordinal), gateReads: true);
        string path = NewPath();
        await using StratumDb db = await OpenAsync(gated, path, Quiet());
        for (int round = 0; round < 3; round++)
        {
            for (int index = 0; index < 30; index++)
            {
                await PutAsync(db, Key(index), "v" + round);
            }

            await db.FlushAsync(Token);
        }

        List<string> tables = FilesOfKind(gated, path, DatabaseFileKind.Table);
        Assert.Equal(3, tables.Count);
        gated.Close();
        // The traversal blocks at the gate, so it must not run on the test thread.
        Task<VerifyReport> verify = Task.Run(() => db.VerifyAsync(Token).AsTask(), Token);
        await gated.WaitForBlockedWriteAsync();
        await db.CompactRangeAsync(null, null, Token);
        await db.StopBackgroundWorkAndCollectAsync();
        foreach (string table in tables)
        {
            Assert.True(gated.FileExists(Path.Combine(path, table)), table + " was collected while pinned.");
        }

        Assert.DoesNotContain(db.DescribeCurrentVersion().Files, file => tables.Contains(DatabaseFileNames.Table((long)file.Number)));
        gated.Open();
        VerifyReport report = await verify;
        Assert.True(report.IsValid && report.Complete, Describe(report.Findings));
        Assert.Equal(3 + 1 + 1, report.FilesChecked);
        await WaitUntilAsync(() => !tables.Exists(table => gated.FileExists(Path.Combine(path, table))),
            "the released tables are collected");
    }

    [Fact]
    public async Task Live_verify_covers_immutable_segments_whose_flush_is_pending()
    {
        using var gated = new GatedFileSystem(new InMemoryFileSystem(), file => file.EndsWith(".sst", StringComparison.Ordinal));
        string path = NewPath();
        StratumDb db = await OpenAsync(gated, path, Quiet() with { MemTableBytes = 4096 });
        try
        {
            await PutAsync(db, "small", "1");
            gated.Close();
            await PutAsync(db, "k", new string('v', 5000));
            await gated.WaitForBlockedWriteAsync();
            await PutAsync(db, "after", "2");
            VersionDescription version = db.DescribeCurrentVersion();
            Assert.Equal(2, version.LiveWalNumbers.Count);
            VerifyReport report = await db.VerifyAsync(Token);
            Assert.True(report.IsValid && report.Complete, Describe(report.Findings));
            Assert.Equal(version.Files.Count + 2 + 1, report.FilesChecked);
        }
        finally
        {
            gated.Open();
            await db.DisposeAsync();
        }
    }

    [Fact]
    public async Task Disposed_failed_and_canceled_sessions()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        StratumDb db = await OpenAsync(fileSystem, path, Quiet());
        await PutAsync(db, "a", "1");
        using (var canceled = new CancellationTokenSource())
        {
            await canceled.CancelAsync();
            VerifyReport report = await db.VerifyAsync(canceled.Token);
            Assert.False(report.Complete);
            Assert.Equal(FindingSeverity.Warning, Single(report, "traversal-incomplete").Severity);
        }

        fileSystem.InjectFault(FileSystemOperation.Flush, pathPredicate: file => file.EndsWith(".log", StringComparison.Ordinal));
        StratumException failure = await Assert.ThrowsAsync<StratumException>(() => db.VerifyAsync(Token).AsTask());
        Assert.Equal(StratumErrorCode.Io, failure.Code);
        await db.DisposeAsync();
        StratumException disposed = await Assert.ThrowsAsync<StratumException>(() => db.VerifyAsync(Token).AsTask());
        Assert.Equal(StratumErrorCode.Disposed, disposed.Code);
    }

    [Fact]
    public async Task Read_only_session_cancellation_and_missing_files_are_reported()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        await CreateAsync(fileSystem, path);
        await using StratumDb db = await OpenAsync(fileSystem, path, Quiet() with { ReadOnly = true });
        string table = TablePath(fileSystem, path);
        fileSystem.DeleteFile(table);
        VerifyReport report = await db.VerifyAsync(Token);
        Assert.False(report.IsValid);
        Assert.Equal(Path.GetFileName(table), Single(report, "missing-file").FileName);

        using var canceled = new CancellationTokenSource();
        await canceled.CancelAsync();
        report = await db.VerifyAsync(canceled.Token);
        Assert.False(report.Complete);
    }
}
