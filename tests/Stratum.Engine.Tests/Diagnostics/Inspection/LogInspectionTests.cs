using System.Buffers;
using Stratum.Engine.Diagnostics.Inspection;
using Stratum.Engine.IO;
using Stratum.Engine.Primitives;
using Stratum.Engine.Tests.Database;
using Stratum.Engine.Tests.Version;
using Stratum.Engine.Version;
using Stratum.Engine.Wal;
using Stratum.Engine.Write;

namespace Stratum.Engine.Tests.Diagnostics.Inspection;

public sealed class LogInspectionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly string LogPath = Path.Combine("inspect", "arbitrary.bin");

    private static InMemoryFileSystem Write(params byte[][] records)
    {
        var fs = new InMemoryFileSystem();
        fs.CreateDirectory("inspect");
        using IRandomAccessFile file = fs.CreateFile(LogPath);
        using var writer = new LogWriter(file);
        foreach (byte[] record in records)
        {
            writer.AddRecord(record);
        }

        return fs;
    }

    private static async Task<List<InspectedLogRecord>> Read(LogInspection inspection)
    {
        var records = new List<InspectedLogRecord>();
        await foreach (InspectedLogRecord record in inspection.ReadRecordsAsync(Ct))
        {
            records.Add(record);
        }

        return records;
    }

    [Fact]
    public async Task Writer_bytes_decode_batches_and_multi_fragment_records()
    {
        byte[] first = DatabaseTestKit.Record(11, ("a", ""), ("b", null));
        byte[] second = DatabaseTestKit.Record(13, ("c", new string('v', 70000)));
        InMemoryFileSystem fs = Write(first, second);
        await using LogInspection inspection = await StratumInspection.OpenWalAsync(LogPath, null, fs, Ct);
        List<InspectedLogRecord> records = await Read(inspection);
        Assert.Equal(2, records.Count);
        Assert.Equal(11UL, records[0].FirstSequence);
        Assert.Equal(12UL, records[0].Entries[1].Sequence);
        Assert.Equal(EntryType.Delete, records[0].Entries[1].Type);
        Assert.Empty(records[0].Entries[0].Value.ToArray());
        Assert.Equal(70000, records[1].Entries[0].Value.Length);
        Assert.All(records, r => Assert.Equal(ChecksumStatus.Valid, r.Checksum));
        Assert.Equal(inspection.CapturedLength, records.Sum(r => r.PhysicalBytes));
        Assert.True((await inspection.VerifyAsync(Ct)).IsValid);
    }

    [Theory]
    [InlineData("checksum", "log-checksum-mismatch")]
    [InlineData("type", "log-framing-invalid")]
    [InlineData("length", "log-framing-invalid")]
    [InlineData("middle", "log-framing-invalid")]
    [InlineData("last", "log-framing-invalid")]
    public async Task Damage_reports_offsets_and_resumes(string damage, string code)
    {
        byte[] payload = DatabaseTestKit.Record(1, ("a", new string('v', 32740)));
        InMemoryFileSystem fs = Write(payload);
        using (IRandomAccessFile file = fs.OpenFile(LogPath, writable: true))
        {
            byte[] header = new byte[7];
            file.Read(header, 0);
            switch (damage)
            {
                case "checksum": header[0] ^= 1; break;
                case "type": header[6] = 9; break;
                case "length": header[4] = 255; header[5] = 255; break;
                case "middle": header[6] = 3; break;
                case "last": header[6] = 4; break;
            }

            if (damage is "middle" or "last")
            {
                FixedWidth.WriteUInt32(header, Checksum.Compute(header[6], payload));
            }

            file.Write(header, 0);
            file.SetLength(LogFormat.BlockSize);
            using var writer = new LogWriter(file, LogFormat.BlockSize);
            writer.AddRecord(DatabaseTestKit.Record(2, ("b", "ok")));
        }

        await using LogInspection inspection = await StratumInspection.OpenWalAsync(LogPath, null, fs, Ct);
        List<InspectedLogRecord> records = await Read(inspection);
        Assert.Equal(code, records[0].Findings[0].Code);
        Assert.Equal(0, records[0].Offset);
        if (damage is "middle" or "last")
        {
            Assert.Equal(ChecksumStatus.Valid, records[0].Checksum);
        }
        Assert.Empty(records[0].Entries);
        Assert.Equal(LogFormat.BlockSize, records[^1].Offset);
        Assert.Equal(2UL, records[^1].FirstSequence);
        Assert.False((await inspection.VerifyAsync(Ct)).IsValid);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(9)]
    [InlineData(32768)]
    public async Task Torn_tails_are_warnings(int length)
    {
        InMemoryFileSystem fs = Write(DatabaseTestKit.Record(1, ("a", new string('v', 70000))));
        using (IRandomAccessFile file = fs.OpenFile(LogPath, writable: true)) { file.SetLength(length); }
        await using LogInspection inspection = await StratumInspection.OpenWalAsync(LogPath, null, fs, Ct);
        ((SegmentInspection)inspection).IsWalTail = true;
        InspectedLogRecord record = Assert.Single(await Read(inspection));
        Assert.True(record.TornTail);
        Assert.Equal("log-torn-tail", Assert.Single(record.Findings).Code);
        VerifyReport report = await inspection.VerifyAsync(Ct);
        Assert.True(report.IsValid);
        Assert.Equal(length, report.DiscardedWalBytes);
    }

    [Fact]
    public async Task Capture_excludes_appends_and_reports_truncation_and_cancellation()
    {
        byte[] payload = DatabaseTestKit.Record(1, ("a", "v"));
        InMemoryFileSystem fs = Write(payload);
        await using LogInspection inspection = await StratumInspection.OpenWalAsync(LogPath, null, fs, Ct);
        using (IRandomAccessFile file = fs.OpenFile(LogPath, writable: true))
        {
            using var writer = new LogWriter(file, file.Length);
            writer.AddRecord(DatabaseTestKit.Record(2, ("b", "v")));
        }

        Assert.Single(await Read(inspection));
        using (IRandomAccessFile file = fs.OpenFile(LogPath, writable: true)) { file.SetLength(0); }
        Assert.Equal("file-length-changed", Assert.Single((await inspection.VerifyAsync(Ct)).Findings).Code);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        Assert.False((await inspection.VerifyAsync(canceled.Token)).Complete);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (InspectedLogRecord record in inspection.ReadRecordsAsync(canceled.Token)) { Assert.NotNull(record); }
        });
    }

    [Fact]
    public async Task Invalid_payloads_and_sequence_regressions_are_reported()
    {
        InMemoryFileSystem fs = Write([255], DatabaseTestKit.Record(8, ("a", "v")), DatabaseTestKit.Record(8, ("b", "v")));
        await using LogInspection inspection = await StratumInspection.OpenWalAsync(LogPath, null, fs, Ct);
        VerifyReport report = await inspection.VerifyAsync(Ct);
        Assert.Contains(report.Findings, f => f.Code == "wal-batch-invalid");
        Assert.Contains(report.Findings, f => f.Code == "wal-sequence-regression");
        await inspection.DisposeAsync();
        await inspection.DisposeAsync();
        Assert.Throws<ObjectDisposedException>(() => inspection.Kind);
        Assert.Throws<ObjectDisposedException>(() => inspection.CapturedLength);
        Assert.Throws<ObjectDisposedException>(() => inspection.ReadRecordsAsync(Ct));
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await inspection.VerifyAsync(Ct));
    }

    [Fact]
    public async Task Manifest_directory_and_incremental_fields_round_trip()
    {
        var fs = new InMemoryFileSystem();
        using VersionSet versions = VersionSetTests.Running(fs);
        var edit = new VersionEdit { LastSequence = 10 };
        edit.AddNewFile(2, VersionTestKeys.File(30, "a", "z"));
        edit.AddDeletedFile(1, 29);
        edit.SetCompactPointer(2, VersionTestKeys.Key("m"));
        ulong manifestNumber = versions.ManifestNumber;
        versions.Dispose();
        using (IRandomAccessFile file = fs.OpenFile(Path.Combine(VersionSetTests.DirectoryName, DatabaseFileNames.Manifest((long)manifestNumber)), writable: true))
        {
            using var writer = new LogWriter(file, file.Length);
            writer.AddRecord(edit.Encode());
        }
        await using LogInspection inspection = await StratumInspection.OpenManifestAsync(VersionSetTests.DirectoryName, null, fs, Ct);
        List<InspectedLogRecord> records = await Read(inspection);
        Assert.True(records[0].VersionEdit!.IsSnapshot);
        Assert.Equal("stratum.bytewise", records[0].VersionEdit!.ComparerName);
        Assert.Equal("", records[0].VersionEdit!.PrefixExtractorName);
        Assert.Equal(1UL, records[0].VersionEdit!.LogNumber);
        Assert.Equal(0UL, records[0].VersionEdit!.LastSequence);
        Assert.Equal(4UL, records[0].VersionEdit!.NextFileNumber);
        VersionEditDescription description = records[^1].VersionEdit!;
        Assert.Equal(10UL, description.LastSequence);
        Assert.Equal(30UL, Assert.Single(description.Added).Number);
        Assert.Equal("a"u8.ToArray(), description.Added[0].SmallestKey.ToArray());
        Assert.Equal(29UL, Assert.Single(description.Removed).Number);
        Assert.Equal(2, Assert.Single(description.CompactPointers).Level);
        Assert.True((await inspection.VerifyAsync(Ct)).IsValid);
        Assert.Equal(0, (await inspection.VerifyAsync(Ct)).DiscardedWalBytes);
    }

    [Fact]
    public async Task Malformed_manifest_edit_and_current_are_typed()
    {
        InMemoryFileSystem fs = Write([255]);
        await using LogInspection inspection = await StratumInspection.OpenManifestAsync(LogPath, null, fs, Ct);
        Assert.Equal("manifest-edit-invalid", Assert.Single((await inspection.VerifyAsync(Ct)).Findings).Code);
        using (IRandomAccessFile file = fs.CreateFile(Path.Combine("inspect", "CURRENT"))) { file.Write([0], 0); }
        StratumCorruptionException error = await Assert.ThrowsAsync<StratumCorruptionException>(async () =>
            await StratumInspection.OpenManifestAsync("inspect", null, fs, Ct));
        Assert.Equal("CURRENT", error.FileName);
    }

    [Fact]
    public async Task Live_handles_survive_database_disposal_and_reject_non_live_numbers()
    {
        var fs = new InMemoryFileSystem();
        string path = DatabaseTestKit.NewPath();
        StratumDb db = await DatabaseTestKit.OpenAsync(fs, path);
        await DatabaseTestKit.PutAsync(db, "a", "v");
        await db.FlushAsync(Ct);
        VersionDescription version = db.DescribeCurrentVersion();
        await using SstInspection table = await db.OpenSstAsync(version.Files[0].Number, ct: Ct);
        await using LogInspection wal = await db.OpenWalAsync(version.LiveWalNumbers[0], ct: Ct);
        await using LogInspection manifest = await db.OpenManifestAsync(ct: Ct);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await db.OpenSstAsync(99999, ct: Ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await db.OpenWalAsync(99999, ct: Ct));
        await db.CompactRangeAsync(null, null, Ct);
        await db.DisposeAsync();
        Assert.True((await table.VerifyAsync(Ct)).IsValid);
        Assert.True((await wal.VerifyAsync(Ct)).IsValid);
        Assert.True((await manifest.VerifyAsync(Ct)).IsValid);
        await Assert.ThrowsAsync<StratumException>(async () => await db.OpenManifestAsync(ct: Ct));
        await using StratumDb readOnly = await DatabaseTestKit.OpenAsync(fs, path, new StratumOptions { ReadOnly = true });
        await using LogInspection readManifest = await readOnly.OpenManifestAsync(ct: Ct);
        Assert.True((await readManifest.VerifyAsync(Ct)).IsValid);
    }

    [Fact]
    public async Task Failed_live_opens_release_pins_and_successful_disposal_is_idempotent()
    {
        var fs = new InMemoryFileSystem();
        await using StratumDb db = await DatabaseTestKit.OpenAsync(fs, DatabaseTestKit.NewPath());
        await DatabaseTestKit.PutAsync(db, "a", "v");
        await db.FlushAsync(Ct);
        VersionDescription version = db.DescribeCurrentVersion();
        ulong tableNumber = version.Files[0].Number;
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await db.OpenSstAsync(tableNumber, ct: canceled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await db.OpenWalAsync(version.LiveWalNumbers[0], ct: canceled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await db.OpenManifestAsync(ct: canceled.Token));
        var table = (TableInspection)await db.OpenSstAsync(tableNumber, ct: Ct);
        var tablePin = (FilePin)table.Pin!;
        var manifest = (SegmentInspection)await db.OpenManifestAsync(ct: Ct);
        var manifestPin = (FilePin)manifest.Pin!;
        Assert.False(tablePin.IsDisposed);
        Assert.False(manifestPin.IsDisposed);
        await table.DisposeAsync();
        await table.DisposeAsync();
        await manifest.DisposeAsync();
        await manifest.DisposeAsync();
        Assert.True(tablePin.IsDisposed);
        Assert.True(manifestPin.IsDisposed);
    }

    [Fact]
    public async Task Live_table_defaults_use_database_identities_and_pin_survives_collection()
    {
        var fs = new InMemoryFileSystem();
        string path = DatabaseTestKit.NewPath();
        var options = new StratumOptions { Comparer = new NamedComparer(), PrefixExtractor = new OneBytePrefixExtractor() };
        await using StratumDb db = await DatabaseTestKit.OpenAsync(fs, path, options);
        await DatabaseTestKit.PutAsync(db, "a", "old");
        await db.FlushAsync(Ct);
        ulong number = Assert.Single(db.DescribeCurrentVersion().Files).Number;
        await using SstInspection table = await db.OpenSstAsync(number, ct: Ct);
        Assert.Equal("inspection.order", table.Properties.ComparerName);
        Assert.Equal("test.one-byte", table.Properties.PrefixExtractorName);
        await Assert.ThrowsAsync<StratumException>(async () => await db.OpenSstAsync(number, new InspectionOptions(), Ct));
        await DatabaseTestKit.PutAsync(db, "a", "new");
        await db.FlushAsync(Ct);
        await db.CompactRangeAsync(null, null, Ct);
        Assert.True(fs.FileExists(Path.Combine(path, DatabaseFileNames.Table((long)number))));
        Assert.True((await table.VerifyAsync(Ct)).IsValid);
    }

    [Fact]
    public async Task Standalone_validation_and_physical_entry_points()
    {
        await Assert.ThrowsAsync<ArgumentException>(async () => await StratumInspection.OpenWalAsync("", ct: Ct));
        await Assert.ThrowsAsync<ArgumentException>(async () => await StratumInspection.OpenManifestAsync("", ct: Ct));
        string folder = DatabaseTestKit.NewPath();
        Directory.CreateDirectory(folder);
        try
        {
            string path = Path.Combine(folder, "000001.log");
            await File.WriteAllBytesAsync(path, [], Ct);
            await using LogInspection wal = await StratumInspection.OpenWalAsync(path, ct: Ct);
            Assert.Equal(LogKind.Wal, wal.Kind);
            Assert.Empty(await Read(wal));
            Assert.True((await wal.VerifyAsync(Ct)).IsValid);
            await using LogInspection manifest = await StratumInspection.OpenManifestAsync(path, ct: Ct);
            Assert.Equal(LogKind.Manifest, manifest.Kind);
            Assert.Empty(await Read(manifest));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public async Task Padding_is_excluded_from_record_sizes_and_truncation_is_detected_mid_enumeration()
    {
        byte[] payload = DatabaseTestKit.Record(1, ("a", new string('v', 32740)));
        InMemoryFileSystem fs = Write(payload, DatabaseTestKit.Record(2, ("b", "v")));
        await using LogInspection inspection = await StratumInspection.OpenWalAsync(LogPath, null, fs, Ct);
        List<InspectedLogRecord> records = await Read(inspection);
        Assert.Equal(32765, records[0].PhysicalBytes);
        Assert.Equal(32768, records[1].Offset);
        await using IAsyncEnumerator<InspectedLogRecord> iterator = inspection.ReadRecordsAsync(Ct).GetAsyncEnumerator(Ct);
        Assert.True(await iterator.MoveNextAsync());
        using (IRandomAccessFile file = fs.OpenFile(LogPath, writable: true)) { file.SetLength(32768); }
        Assert.True(await iterator.MoveNextAsync());
        Assert.Equal("file-length-changed", Assert.Single(iterator.Current.Findings).Code);
        Assert.False(await iterator.MoveNextAsync());
    }

    [Fact]
    public async Task Record_limit_rejects_a_large_log_without_decoding_it()
    {
        var fs = new InMemoryFileSystem();
        fs.CreateDirectory("inspect");
        using (IRandomAccessFile file = fs.CreateFile(LogPath))
        {
            using var writer = new LogWriter(file, maxRecordLength: WriteBatchFormat.MaxRepresentationLength + 1);
            writer.AddRecord(new byte[WriteBatchFormat.MaxRepresentationLength + 1]);
        }

        await using LogInspection inspection = await StratumInspection.OpenWalAsync(LogPath, null, fs, Ct);
        InspectedLogRecord record = Assert.Single(await Read(inspection));
        Assert.Equal("log-record-too-large", Assert.Single(record.Findings).Code);
        Assert.Empty(record.Entries);
        Assert.Equal(inspection.CapturedLength, record.PhysicalBytes);
    }

    private sealed class NamedComparer : IKeyComparer
    {
        public string Name => "inspection.order";
        public int Compare(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right) => left.SequenceCompareTo(right);
        public void FindShortestSeparator(ReadOnlySpan<byte> start, ReadOnlySpan<byte> limit, IBufferWriter<byte> destination) =>
            destination.Write(start);
        public void FindShortSuccessor(ReadOnlySpan<byte> key, IBufferWriter<byte> destination) => destination.Write(key);
    }
}
