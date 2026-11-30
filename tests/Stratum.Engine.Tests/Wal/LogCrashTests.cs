using Stratum.Engine.IO;
using Stratum.Engine.Wal;

namespace Stratum.Engine.Tests.Wal;

public sealed class LogCrashTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(32767)]
    [InlineData(32768)]
    [InlineData(32769)]
    [InlineData(32774)]
    [InlineData(32775)]
    [InlineData(32776)]
    [InlineData(65535)]
    [InlineData(100027)]
    public void Torn_appends_keep_the_synced_prefix_and_never_return_partial_records(int torn)
    {
        foreach (bool zeroFill in new[] { false, true })
        {
            using var fixture = new WalFixture();
            using var writer = new LogWriter(fixture.File);
            byte[] prefix = [11, 12, 13];
            byte[] pending = new byte[100000];
            new Random(47).NextBytes(pending);
            writer.AddRecord(prefix);
            writer.Sync();
            long cutoff = writer.Length;
            writer.AddRecord(pending);
            var plan = new FileCrashOptions(PersistedWrites: 0, TornWriteBytes: torn, ZeroFillExtent: zeroFill);
            fixture.FileSystem.Crash(new CrashOptions(Files: new Dictionary<string, FileCrashOptions> { [fixture.PathName] = plan }));
            using IRandomAccessFile file = fixture.FileSystem.OpenFile(fixture.PathName);
            using var reader = new LogReader(file, "000001.log");
            WalFixture.ExpectRecord(reader, prefix, 0);
            LogReadResult result = reader.ReadRecord(out ReadOnlySpan<byte> record);
            if (!zeroFill && torn == 0)
            {
                Assert.Equal(LogReadResult.EndOfFile, result);
            }
            else if (result == LogReadResult.Record)
            {
                Assert.True(pending.AsSpan().SequenceEqual(record), $"Torn={torn}; zeroFill={zeroFill}");
                WalFixture.ExpectEnd(reader);
            }
            else
            {
                Assert.Equal(LogReadResult.Defect, result);
                Assert.Equal(cutoff, reader.DefectOffset);
                Assert.True(record.IsEmpty);
            }
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Crash_at_write_or_flush_boundary_keeps_successfully_synced_records(bool flush, bool after)
    {
        using var fixture = new WalFixture();
        using var writer = new LogWriter(fixture.File);
        writer.AddRecord([31]);
        writer.Sync();
        if (flush)
        {
            writer.AddRecord([32]);
        }

        fixture.FileSystem.InjectFault(flush ? FileSystemOperation.Flush : FileSystemOperation.Write,
            timing: after ? FaultTiming.After : FaultTiming.Before, crash: true, damage: new CrashOptions(TornWriteBytes: 3));
        if (flush)
        {
            Assert.Throws<SimulatedCrashException>(writer.Sync);
        }
        else
        {
            Assert.Throws<SimulatedCrashException>(() => writer.AddRecord([32]));
        }

        Assert.True(writer.IsFaulted);
        Assert.Equal(flush ? 16 : 8, writer.Length);
        using IRandomAccessFile file = fixture.FileSystem.OpenFile(fixture.PathName);
        using var reader = new LogReader(file, "000001.log");
        WalFixture.ExpectRecord(reader, [31], 0);
        LogReadResult result = reader.ReadRecord(out ReadOnlySpan<byte> record);
        if (flush && after)
        {
            Assert.Equal(LogReadResult.Record, result);
            Assert.True(record.SequenceEqual(new byte[] { 32 }));
        }
        else if (result == LogReadResult.Defect)
        {
            Assert.Equal(8, reader.DefectOffset);
            Assert.True(record.IsEmpty);
        }
        else
        {
            Assert.Equal(LogReadResult.EndOfFile, result);
        }
    }

    [Fact]
    public void Reordered_pages_expose_a_cutoff_before_later_valid_records_for_d1()
    {
        using var fixture = new WalFixture();
        using var writer = new LogWriter(fixture.File);
        byte[] durable = new byte[32761];
        writer.AddRecord(durable);
        writer.Sync();
        writer.AddRecord(new byte[65522]);
        writer.AddRecord([77]);
        var pages = new HashSet<int> { 24 };
        var files = new Dictionary<string, FileCrashOptions> { [fixture.PathName] = new(Pages: pages) };
        fixture.FileSystem.Crash(new CrashOptions(Files: files));
        using IRandomAccessFile file = fixture.FileSystem.OpenFile(fixture.PathName);
        using var reader = new LogReader(file, "000001.log");
        WalFixture.ExpectRecord(reader, durable, 0);
        Assert.Equal(LogReadResult.Defect, reader.ReadRecord(out _));
        Assert.Equal(32768, reader.DefectOffset);
        Assert.Equal(65544, file.Length - reader.DefectOffset);
        // D1 stops here; an earlier segment's salvage caller may explicitly continue.
        Assert.Equal(LogReadResult.Defect, reader.ReadRecord(out _));
        WalFixture.ExpectRecord(reader, [77], 98304);
        WalFixture.ExpectEnd(reader);
    }

    [Fact]
    public void Every_subset_of_unsynced_blocks_keeps_the_synced_prefix()
    {
        for (int mask = 0; mask < 16; mask++)
        {
            using var fixture = new WalFixture();
            using var writer = new LogWriter(fixture.File);
            byte[] durable = new byte[32761];
            writer.AddRecord(durable);
            writer.Sync();
            byte[] pending = new byte[100000];
            new Random(829).NextBytes(pending);
            writer.AddRecord(pending);
            var pages = new HashSet<int>();
            for (int bit = 0; bit < 4; bit++)
            {
                if ((mask & (1 << bit)) != 0)
                {
                    pages.Add(bit + 1);
                }
            }

            var files = new Dictionary<string, FileCrashOptions> { [fixture.PathName] = new(Pages: pages) };
            fixture.FileSystem.Crash(new CrashOptions(PageSize: 32768, Files: files));
            using IRandomAccessFile file = fixture.FileSystem.OpenFile(fixture.PathName);
            using var reader = new LogReader(file, "000001.log");
            WalFixture.ExpectRecord(reader, durable, 0);
            LogReadResult result = reader.ReadRecord(out ReadOnlySpan<byte> record);
            if (mask == 15)
            {
                Assert.Equal(LogReadResult.Record, result);
                Assert.True(pending.AsSpan().SequenceEqual(record));
            }
            else if (mask == 0)
            {
                Assert.Equal(LogReadResult.EndOfFile, result);
            }
            else
            {
                Assert.True(result == LogReadResult.Defect && reader.DefectOffset == 32768 && record.IsEmpty, $"Block mask={mask}");
            }
        }
    }

    [Theory]
    [InlineData(17)]
    [InlineData(42877)]
    [InlineData(985231)]
    public void Seeded_reordered_page_damage_never_returns_a_partial_record(int seed)
    {
        using var fixture = new WalFixture();
        using var writer = new LogWriter(fixture.File);
        byte[] durable = [81];
        writer.AddRecord(durable);
        writer.Sync();
        byte[] pending = new byte[100000];
        new Random(seed).NextBytes(pending);
        writer.AddRecord(pending);
        fixture.FileSystem.Crash(new CrashOptions(ReorderUnsyncedPages: true, Seed: seed));
        using IRandomAccessFile file = fixture.FileSystem.OpenFile(fixture.PathName);
        using var reader = new LogReader(file, "000001.log");
        WalFixture.ExpectRecord(reader, durable, 0);
        LogReadResult result = reader.ReadRecord(out ReadOnlySpan<byte> record);
        Assert.True(result != LogReadResult.Record || pending.AsSpan().SequenceEqual(record), $"Seed={seed}; result={result}");
        Assert.True(result != LogReadResult.Defect || reader.DefectOffset == 8, $"Seed={seed}; offset={reader.DefectOffset}");
    }
}
