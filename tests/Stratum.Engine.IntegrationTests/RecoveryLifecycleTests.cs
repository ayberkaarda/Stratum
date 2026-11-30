using Stratum.Engine.IO;
using Stratum.Engine.Recovery;

namespace Stratum.Engine.IntegrationTests;

public sealed class RecoveryLifecycleTests
{
    [Fact(Timeout = 45000)]
    public async Task Torn_last_segment_reports_exact_truncation_and_recovery_is_idempotent()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var fileSystem = new InMemoryFileSystem();
        string path = IntegrationSupport.MemoryPath("recovery-tail");
        await using (StratumDb database = await StratumDb.OpenAsync(path, IntegrationSupport.Options(), fileSystem.CreateCrashSession(), ct: TestContext.Current.CancellationToken))
        {
            await database.PutAsync(new byte[] { 1 }, new byte[] { 2 }, ct: TestContext.Current.CancellationToken);
        }

        string log = IntegrationSupport.LastLog(fileSystem, path);
        long offset = IntegrationSupport.ReadAll(fileSystem, log).Length;
        IntegrationSupport.AppendDamagedTail(fileSystem, log);
        fileSystem.Crash();
        await using (StratumDb recovered = await StratumDb.OpenAsync(path, IntegrationSupport.Options(), fileSystem.CreateCrashSession(), ct: TestContext.Current.CancellationToken))
        {
            WalRecoveryFinding finding = Assert.Single(recovered.RecoveryFindings);
            Assert.Equal(Path.GetFileName(log), finding.FileName);
            Assert.Equal(offset, finding.Offset);
            Assert.Equal(3, finding.DiscardedBytes);
            Assert.True(finding.Truncated);
            Assert.False(string.IsNullOrWhiteSpace(finding.Reason));
            Assert.Equal(offset, IntegrationSupport.ReadAll(fileSystem, log).LongLength);
            Assert.Equal(new byte[] { 2 }, IntegrationSupport.Get(recovered, [1]));
            Assert.Equal(1UL, recovered.VisibleSequence);
        }

        await using StratumDb reopened = await StratumDb.OpenAsync(path, IntegrationSupport.Options(), fileSystem.CreateCrashSession(), ct: TestContext.Current.CancellationToken);
        Assert.Empty(reopened.RecoveryFindings);
        Assert.Equal(new byte[] { 2 }, IntegrationSupport.Get(reopened, [1]));
    }

    [Theory(Timeout = 45000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Last_segment_stops_at_first_defect_even_with_valid_records_after_it(bool paranoid)
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var fileSystem = new InMemoryFileSystem();
        string path = IntegrationSupport.MemoryPath("recovery-cutoff-" + paranoid);
        (string log, long offset, long length) = await PrepareInteriorDamageAsync(fileSystem, path);
        await using StratumDb recovered = await StratumDb.OpenAsync(path,
            IntegrationSupport.Options() with { ParanoidChecks = paranoid }, fileSystem.CreateCrashSession(), ct: TestContext.Current.CancellationToken);
        WalRecoveryFinding finding = Assert.Single(recovered.RecoveryFindings);
        Assert.Equal(Path.GetFileName(log), finding.FileName);
        Assert.Equal(offset, finding.Offset);
        Assert.Equal(length - offset, finding.DiscardedBytes);
        Assert.True(finding.Truncated);
        Assert.Equal(1UL, recovered.VisibleSequence);
        Assert.Equal(new byte[] { 11 }, IntegrationSupport.Get(recovered, [1]));
        Assert.Null(IntegrationSupport.Get(recovered, [2]));
        Assert.Null(IntegrationSupport.Get(recovered, [3]));
    }

    [Fact(Timeout = 45000)]
    public async Task Earlier_segment_damage_fails_paranoid_open_and_opt_in_salvage_reports_it()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var fileSystem = new InMemoryFileSystem();
        string path = IntegrationSupport.MemoryPath("earlier-damage");
        string firstLog;
        long nextRecord;
        await using (StratumDb database = await StratumDb.OpenAsync(path, IntegrationSupport.Options(), fileSystem.CreateCrashSession(), ct: TestContext.Current.CancellationToken))
        {
            await database.PutAsync(new byte[] { 1 }, new byte[40000], ct: TestContext.Current.CancellationToken);
            firstLog = IntegrationSupport.LastLog(fileSystem, path);
            nextRecord = IntegrationSupport.ReadAll(fileSystem, firstLog).LongLength;
            await database.PutAsync(new byte[] { 2 }, new byte[] { 22 }, ct: TestContext.Current.CancellationToken);
        }

        await using (StratumDb database = await StratumDb.OpenAsync(path, IntegrationSupport.Options(), fileSystem.CreateCrashSession(), ct: TestContext.Current.CancellationToken))
        {
            await database.PutAsync(new byte[] { 3 }, new byte[] { 33 }, ct: TestContext.Current.CancellationToken);
        }

        // Recovery reuses the last WAL; supply a later segment to exercise earlier-segment policy.
        using (IRandomAccessFile later = fileSystem.CreateFile(Path.Combine(path, "999999.log")))
        {
            later.FlushToDisk();
        }

        fileSystem.SyncDirectory(path);
        DamageChecksum(fileSystem, firstLog, 0);
        StratumCorruptionException error = await Assert.ThrowsAsync<StratumCorruptionException>(async () =>
            await StratumDb.OpenAsync(path, IntegrationSupport.Options(), fileSystem.CreateCrashSession(), ct: TestContext.Current.CancellationToken));
        Assert.Equal(Path.GetFileName(firstLog), error.FileName);
        Assert.Equal(0L, error.Offset);
        await using StratumDb salvaged = await StratumDb.OpenAsync(path,
            IntegrationSupport.Options() with { ParanoidChecks = false }, fileSystem.CreateCrashSession(), ct: TestContext.Current.CancellationToken);
        WalRecoveryFinding finding = Assert.Single(salvaged.RecoveryFindings);
        Assert.Equal(Path.GetFileName(firstLog), finding.FileName);
        Assert.Equal(0, finding.Offset);
        Assert.Equal(nextRecord, finding.DiscardedBytes);
        Assert.False(finding.Truncated);
        Assert.Null(IntegrationSupport.Get(salvaged, [1]));
        Assert.Equal(new byte[] { 22 }, IntegrationSupport.Get(salvaged, [2]));
        Assert.Equal(new byte[] { 33 }, IntegrationSupport.Get(salvaged, [3]));
        Assert.Equal(3UL, salvaged.VisibleSequence);
    }

    [Fact(Timeout = 45000)]
    public async Task Read_only_crash_recovery_changes_neither_bytes_nor_namespace()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var fileSystem = new InMemoryFileSystem();
        string path = IntegrationSupport.MemoryPath("read-only-recovery");
        (_, long offset, long length) = await PrepareInteriorDamageAsync(fileSystem, path);
        Dictionary<string, byte[]> before = SnapshotFiles(fileSystem, path);
        fileSystem.ClearBoundaries();
        await using (StratumDb database = await StratumDb.OpenAsync(path,
            IntegrationSupport.Options() with { ReadOnly = true }, fileSystem.CreateCrashSession(), ct: TestContext.Current.CancellationToken))
        {
            Assert.Equal(1UL, database.VisibleSequence);
            Assert.Equal(new byte[] { 11 }, IntegrationSupport.Get(database, [1]));
            Assert.Null(IntegrationSupport.Get(database, [2]));
            Assert.Null(IntegrationSupport.Get(database, [3]));
            WalRecoveryFinding finding = Assert.Single(database.RecoveryFindings);
            Assert.Equal(offset, finding.Offset);
            Assert.Equal(length - offset, finding.DiscardedBytes);
            Assert.False(finding.Truncated);
            await AssertCodeAsync(StratumErrorCode.ReadOnly, () => database.PutAsync(new byte[] { 4 }, new byte[] { 44 }, ct: TestContext.Current.CancellationToken));
            await AssertCodeAsync(StratumErrorCode.ReadOnly, () => database.DeleteAsync(new byte[] { 1 }, ct: TestContext.Current.CancellationToken));
            using var batch = new WriteBatch();
            batch.Put(new byte[] { 4 }, new byte[] { 44 });
            await AssertCodeAsync(StratumErrorCode.ReadOnly, () => database.WriteAsync(batch, ct: TestContext.Current.CancellationToken));
            await AssertCodeAsync(StratumErrorCode.ReadOnly, () => database.FlushAsync(ct: TestContext.Current.CancellationToken));
        }

        foreach (FileSystemBoundary boundary in fileSystem.Boundaries)
        {
            Assert.True(boundary.Operation is FileSystemOperation.Exists or FileSystemOperation.List or
                FileSystemOperation.Open or FileSystemOperation.Read or FileSystemOperation.Lock,
                $"Read-only recovery performed {boundary.Operation}.");
        }

        Dictionary<string, byte[]> after = SnapshotFiles(fileSystem, path);
        Assert.Equal(before.Count, after.Count);
        foreach (KeyValuePair<string, byte[]> pair in before)
        {
            Assert.True(after.TryGetValue(pair.Key, out byte[]? bytes));
            Assert.Equal(pair.Value, bytes);
        }
    }

    [Fact(Timeout = 45000)]
    public async Task Lock_disposal_iterator_invalidation_and_reopen_follow_lifetime_contract()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var fileSystem = new InMemoryFileSystem();
        string path = IntegrationSupport.MemoryPath("lifetime");
        StratumDb database = await StratumDb.OpenAsync(path, IntegrationSupport.Options(), fileSystem.CreateCrashSession(), ct: TestContext.Current.CancellationToken);
        try
        {
            await Assert.ThrowsAsync<DatabaseLockedException>(async () =>
                await StratumDb.OpenAsync(path, IntegrationSupport.Options(), fileSystem.CreateCrashSession(), ct: TestContext.Current.CancellationToken));
            await database.FlushAsync(ct: TestContext.Current.CancellationToken);
            Assert.Equal(0UL, database.VisibleSequence);
            await database.PutAsync(new byte[] { 1 }, ReadOnlyMemory<byte>.Empty, ct: TestContext.Current.CancellationToken);
            using StratumIterator iterator = database.CreateIterator();
            iterator.SeekToFirst();
            Assert.True(iterator.IsValid);
            Assert.Empty(iterator.Value.ToArray());
            Assert.Equal(1UL, iterator.SnapshotSequence);
            await database.DisposeAsync();
            await database.DisposeAsync();
            Assert.Throws<ObjectDisposedException>(() => iterator.IsValid);
            Assert.Throws<ObjectDisposedException>(() => iterator.SnapshotSequence);
            Assert.Throws<ObjectDisposedException>(iterator.SeekToFirst);
            Assert.Throws<ObjectDisposedException>(() => iterator.Key.ToArray());
            Assert.Throws<ObjectDisposedException>(() => iterator.Value.ToArray());
            Assert.Throws<ObjectDisposedException>(() => iterator.Sequence);
            iterator.Dispose();
            iterator.Dispose();
            await AssertCodeAsync(StratumErrorCode.Disposed, () => database.PutAsync(new byte[] { 1 }, new byte[] { 1 }, ct: TestContext.Current.CancellationToken));
            await AssertCodeAsync(StratumErrorCode.Disposed, () => database.DeleteAsync(new byte[] { 1 }, ct: TestContext.Current.CancellationToken));
            using var batch = new WriteBatch();
            await AssertCodeAsync(StratumErrorCode.Disposed, () => database.WriteAsync(batch, ct: TestContext.Current.CancellationToken));
            await AssertCodeAsync(StratumErrorCode.Disposed, () => database.FlushAsync(ct: TestContext.Current.CancellationToken));
            StratumException lookupError = Assert.Throws<StratumException>(() => IntegrationSupport.Get(database, [1]));
            Assert.Equal(StratumErrorCode.Disposed, lookupError.Code);
            StratumException iteratorError = Assert.Throws<StratumException>(() => database.CreateIterator());
            Assert.Equal(StratumErrorCode.Disposed, iteratorError.Code);
            await using StratumDb reopened = await StratumDb.OpenAsync(path, IntegrationSupport.Options(), fileSystem.CreateCrashSession(), ct: TestContext.Current.CancellationToken);
            Assert.Equal(Array.Empty<byte>(), IntegrationSupport.Get(reopened, [1]));
        }
        finally
        {
            await database.DisposeAsync();
        }
    }

    [Fact(Timeout = 45000)]
    public async Task Physical_file_system_preserves_writes_across_reopen()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        string path = Path.Combine(Path.GetTempPath(), "stratum-smoke-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using (StratumDb database = await StratumDb.OpenAsync(path, IntegrationSupport.Options(SyncMode.Always), ct: TestContext.Current.CancellationToken))
            {
                await database.PutAsync(new byte[] { 1 }, new byte[] { 10 }, ct: TestContext.Current.CancellationToken);
                using var batch = new WriteBatch();
                batch.Put(new byte[] { 2 }, []);
                batch.Delete(new byte[] { 1 });
                await database.WriteAsync(batch, ct: TestContext.Current.CancellationToken);
                await database.FlushAsync(ct: TestContext.Current.CancellationToken);
            }

            await using StratumDb reopened = await StratumDb.OpenAsync(path, IntegrationSupport.Options(), ct: TestContext.Current.CancellationToken);
            Assert.Null(IntegrationSupport.Get(reopened, [1]));
            Assert.Equal(Array.Empty<byte>(), IntegrationSupport.Get(reopened, [2]));
            Assert.Equal(3UL, reopened.VisibleSequence);
        }
        finally
        {
            if (Directory.Exists(path)) { Directory.Delete(path, recursive: true); }
        }
    }

    private static async Task<(string Log, long Offset, long Length)> PrepareInteriorDamageAsync(
        InMemoryFileSystem fileSystem, string path)
    {
        string log;
        long offset;
        await using (StratumDb database = await StratumDb.OpenAsync(path, IntegrationSupport.Options(), fileSystem.CreateCrashSession(), ct: TestContext.Current.CancellationToken))
        {
            await database.PutAsync(new byte[] { 1 }, new byte[] { 11 }, ct: TestContext.Current.CancellationToken);
            log = IntegrationSupport.LastLog(fileSystem, path);
            offset = IntegrationSupport.ReadAll(fileSystem, log).LongLength;
            await database.PutAsync(new byte[] { 2 }, new byte[70000], ct: TestContext.Current.CancellationToken);
            await database.PutAsync(new byte[] { 3 }, new byte[] { 33 }, ct: TestContext.Current.CancellationToken);
        }

        long length = IntegrationSupport.ReadAll(fileSystem, log).LongLength;
        DamageChecksum(fileSystem, log, offset);
        fileSystem.Crash();
        return (log, offset, length);
    }

    private static void DamageChecksum(InMemoryFileSystem fileSystem, string path, long offset)
    {
        using IRandomAccessFile file = fileSystem.OpenFile(path, writable: true);
        byte[] checksum = new byte[1];
        Assert.Equal(1, file.Read(checksum, offset));
        checksum[0] ^= 0x80;
        file.Write(checksum, offset);
        file.FlushToDisk();
    }

    private static Dictionary<string, byte[]> SnapshotFiles(InMemoryFileSystem fileSystem, string path)
    {
        var snapshot = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (string file in fileSystem.ListFiles(path))
        {
            snapshot.Add(Path.GetFileName(file), IntegrationSupport.ReadAll(fileSystem, Path.Combine(path, file)));
        }

        return snapshot;
    }

    private static async Task AssertCodeAsync(StratumErrorCode code, Func<ValueTask> operation)
    {
        StratumException error = await Assert.ThrowsAsync<StratumException>(async () => await operation());
        Assert.Equal(code, error.Code);
    }
}
