using System.Text;
using Stratum.Engine.IO;
using Stratum.Engine.Version;
using Stratum.Engine.Wal;

namespace Stratum.Engine.IntegrationTests;

public sealed class FragmentCrashTests
{
    [Theory(Timeout = 45000)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Manifest_tail_continuations_are_discarded_but_a_complete_later_record_is_corruption(
        bool zeroExtent, bool completeAfter)
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        var storage = new InMemoryFileSystem();
        string path = IntegrationSupport.MemoryPath($"manifest-fragments-{zeroExtent}-{completeAfter}");
        await using (StratumDb database = await StratumDb.OpenAsync(path, IntegrationSupport.Options(),
            storage.CreateCrashSession(), ct: token))
        {
            await database.PutAsync(new byte[] { 1 }, new byte[] { 9 }, new WriteOptions { SyncMode = SyncMode.Always }, token);
        }

        string manifestName = Encoding.UTF8.GetString(IntegrationSupport.ReadAll(storage, Path.Combine(path, "CURRENT"))).Trim();
        string manifestPath = Path.Combine(path, manifestName);
        long boundary;
        long length;
        using (IRandomAccessFile file = storage.OpenFile(manifestPath, writable: true))
        {
            boundary = file.Length;
            var edit = new VersionEdit();
            for (ulong number = 1; number <= 30000; number++) { edit.AddDeletedFile(0, number); }
            byte[] encoded = edit.Encode();
            Assert.True(encoded.Length > LogFormat.BlockSize * 2);
            Assert.Equal(30000, VersionEdit.Decode(encoded, manifestName, boundary).DeletedFiles.Count);
            using var writer = new LogWriter(file, boundary);
            writer.AddRecord(encoded);
            if (completeAfter) { writer.AddRecord(new VersionEdit { LastSequence = 1 }.Encode()); }
            length = file.Length;
        }

        storage.Crash(Damage(manifestPath, length, zeroExtent));
        // The crash leaves later complete continuation fragments, not merely a truncated suffix.
        byte[] damaged = IntegrationSupport.ReadAll(storage, manifestPath);
        Assert.Equal((byte)LogFragmentType.Middle, damaged[LogFormat.BlockSize + 6]);
        if (completeAfter)
        {
            StratumCorruptionException failure = await Assert.ThrowsAsync<StratumCorruptionException>(async () =>
                await StratumDb.OpenAsync(path, IntegrationSupport.Options(), storage.CreateCrashSession(), ct: token));
            Assert.Equal(manifestName, failure.FileName);
            Assert.Equal(boundary, failure.Offset);
            return;
        }

        await using (StratumDb readOnly = await StratumDb.OpenAsync(path, IntegrationSupport.Options() with { ReadOnly = true },
            storage.CreateCrashSession(), ct: token))
        {
            AssertRecovered(readOnly);
        }

        await using StratumDb recovered = await StratumDb.OpenAsync(path, IntegrationSupport.Options(), storage.CreateCrashSession(), ct: token);
        AssertRecovered(recovered);
        using Snapshot snapshot = recovered.AcquireSnapshot();
        await recovered.PutAsync(new byte[] { 1 }, new byte[] { 10 }, ct: token);
        await recovered.FlushAsync(token);
        await recovered.CompactRangeAsync(null, null, token);
        Assert.Equal(new byte[] { 9 }, IntegrationSupport.Get(recovered, [1], new ReadOptions { Snapshot = snapshot }));
    }

    [Theory(Timeout = 45000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Active_wal_page_hole_discards_later_valid_records_and_keeps_the_durable_prefix(bool zeroExtent)
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        var storage = new InMemoryFileSystem();
        string path = IntegrationSupport.MemoryPath("wal-page-hole-" + zeroExtent);
        StratumDb database = await StratumDb.OpenAsync(path, IntegrationSupport.Options(), storage.CreateCrashSession(), ct: token);
        string log;
        long boundary;
        long length;
        try
        {
            await database.PutAsync(new byte[] { 1 }, new byte[] { 9 }, new WriteOptions { SyncMode = SyncMode.Always }, token);
            log = IntegrationSupport.LastLog(storage, path);
            boundary = IntegrationSupport.ReadAll(storage, log).LongLength;
            byte[] payload = new byte[100000];
            Array.Fill(payload, (byte)0x5a);
            await database.PutAsync(new byte[] { 2 }, payload, ct: token);
            await database.PutAsync(new byte[] { 3 }, new byte[] { 11 }, ct: token);
            length = IntegrationSupport.ReadAll(storage, log).LongLength;
            storage.Crash(Damage(log, length, zeroExtent));
        }
        finally { await WalCrashTests.DisposeAfterCrashAsync(database); }

        foreach (bool readOnly in new[] { true, false })
        {
            await using StratumDb recovered = await StratumDb.OpenAsync(path, IntegrationSupport.Options() with { ReadOnly = readOnly },
                storage.CreateCrashSession(), ct: token);
            AssertRecovered(recovered);
            Assert.Null(IntegrationSupport.Get(recovered, [2]));
            Assert.Null(IntegrationSupport.Get(recovered, [3]));
            Assert.Equal(length - boundary, Assert.Single(recovered.RecoveryFindings).DiscardedBytes);
        }
    }

    private static CrashOptions Damage(string file, long length, bool zeroExtent)
    {
        var pages = new HashSet<int>();
        // Retain the complete later Middle/Last fragments and any subsequent logical record.
        // Dropping page one corrupts First; retaining page zero also tests a valid First header with damaged payload.
        if (!zeroExtent) { pages.Add(0); }
        for (int page = 8; page * 4096L < length; page++) { pages.Add(page); }
        return new CrashOptions(Files: new Dictionary<string, FileCrashOptions>(StringComparer.Ordinal)
        {
            [file] = new(PersistedWrites: 0, ZeroFillExtent: zeroExtent, Pages: pages),
        });
    }

    private static void AssertRecovered(StratumDb database)
    {
        SortedDictionary<byte[], byte[]> model = IntegrationSupport.NewModel();
        model[new byte[] { 1 }] = [9];
        IntegrationSupport.AssertState(database, model);
        Assert.Equal(1UL, database.VisibleSequence);
    }
}
