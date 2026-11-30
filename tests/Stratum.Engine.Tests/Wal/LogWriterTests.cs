using System.Buffers.Binary;
using Stratum.Engine.IO;
using Stratum.Engine.Primitives;
using Stratum.Engine.Wal;

namespace Stratum.Engine.Tests.Wal;

public sealed class LogWriterTests
{
    [Fact]
    public void Record_limit_is_shared_configurable_and_rejected_before_io()
    {
        using var fixture = new WalFixture();
        Assert.Throws<ArgumentOutOfRangeException>(() => new LogWriter(fixture.File, maxRecordLength: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new LogReader(fixture.File, "000001.log", maxRecordLength: 0));
        using var writer = new LogWriter(fixture.File, maxRecordLength: 40000);
        fixture.FileSystem.ClearBoundaries();
        Assert.Throws<ArgumentException>(() => writer.AddRecord(new byte[40001]));
        Assert.Empty(fixture.FileSystem.Boundaries);
        Assert.Equal(0, writer.Length);
        Assert.False(writer.IsFaulted);
        byte[] payload = new byte[40000];
        writer.AddRecord(payload);
        using var reader = new LogReader(fixture.File, "000001.log", maxRecordLength: 40000);
        WalFixture.ExpectRecord(reader, payload, 0);
        WalFixture.ExpectEnd(reader);
        using var defaultWriter = new LogWriter(fixture.File, writer.Length);
        Assert.Throws<ArgumentException>(() => defaultWriter.AddRecord(new byte[LogFormat.WalRecordLimit + 1]));
        Assert.Equal(writer.Length, defaultWriter.Length);
    }

    [Fact]
    public void Golden_fragment_matches_format_9_2()
    {
        byte[] payload = Convert.FromHexString("01000000000000000200000001056170706C6503726564000470656172");
        byte[] expected = Convert.FromHexString("EF7F082D1D000101000000000000000200000001056170706C6503726564000470656172");
        Assert.Equal(expected, WalFixture.Encode(payload));
        using var file = new PrefixFile(expected);
        using var reader = new LogReader(file, "000001.log");
        Assert.Null(reader.DefectReason);
        WalFixture.ExpectRecord(reader, payload, 0);
        WalFixture.ExpectEnd(reader);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(32761)]
    [InlineData(32762)]
    [InlineData(100000)]
    [InlineData(2000000)]
    public void Fragmentation_has_exact_headers_payloads_and_no_trailer(int length)
    {
        byte[] payload = new byte[length];
        new Random(17).NextBytes(payload);
        byte[] bytes = WalFixture.Encode(payload);
        int position = 0;
        int consumed = 0;
        while (consumed < length)
        {
            int count = Math.Min(LogFormat.MaxFragmentPayload, length - consumed);
            byte type = consumed == 0 ? (byte)(count == length ? 1 : 2) : (byte)(consumed + count == length ? 4 : 3);
            Assert.Equal((ushort)count, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(position + 4)));
            Assert.Equal(type, bytes[position + 6]);
            Assert.Equal(Checksum.Compute(type, payload.AsSpan(consumed, count)), BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(position)));
            Assert.True(payload.AsSpan(consumed, count).SequenceEqual(bytes.AsSpan(position + 7, count)));
            consumed += count;
            position += 7 + count;
        }

        Assert.Equal(bytes.Length, position);
        using var file = new PrefixFile(bytes);
        using var reader = new LogReader(file, "000001.log");
        WalFixture.ExpectRecord(reader, payload, 0);
        WalFixture.ExpectEnd(reader);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public void Block_tails_follow_the_seven_byte_rule(int tail)
    {
        byte[] first = new byte[LogFormat.MaxFragmentPayload - tail];
        byte[] next = [71, 72, 73];
        byte[] bytes = WalFixture.Encode(first, next);
        int offset = 7 + first.Length;
        if (tail is > 0 and < 7)
        {
            Assert.Equal(new byte[tail], bytes.AsSpan(offset, tail).ToArray());
            offset += tail;
        }

        if (tail == 7)
        {
            Assert.Equal(Checksum.Compute((byte)2, []), BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset)));
            Assert.Equal(new byte[] { 0, 0, 2 }, bytes.AsSpan(offset + 4, 3).ToArray());
            Assert.Equal((byte)4, bytes[LogFormat.BlockSize + 6]);
        }
        else if (tail == 8)
        {
            Assert.Equal(new byte[] { 1, 0, 2, 71 }, bytes.AsSpan(offset + 4, 4).ToArray());
            Assert.Equal(new byte[] { 2, 0, 4, 72, 73 }, bytes.AsSpan(LogFormat.BlockSize + 4, 5).ToArray());
        }
        else
        {
            Assert.Equal(new byte[] { 3, 0, 1, 71, 72, 73 }, bytes.AsSpan(offset + 4, 6).ToArray());
        }

        using var file = new PrefixFile(bytes);
        using var reader = new LogReader(file, "000001.log");
        WalFixture.ExpectRecord(reader, first, 0);
        WalFixture.ExpectRecord(reader, next, offset);
        WalFixture.ExpectEnd(reader);
    }

    [Theory]
    [InlineData(11)]
    [InlineData(32768)]
    [InlineData(32765)]
    [InlineData(32761)]
    [InlineData(32762)]
    public void Resume_uses_the_existing_block_position(int offset)
    {
        using var fixture = new WalFixture();
        fixture.File.SetLength(offset);
        using var writer = new LogWriter(fixture.File, offset);
        writer.AddRecord([19]);
        byte[] bytes = fixture.Bytes();
        int padding = offset % 32768 > 32761 ? 32768 - offset % 32768 : 0;
        if (offset == 32761)
        {
            byte[] expected = new byte[15];
            BinaryPrimitives.WriteUInt32LittleEndian(expected, Checksum.Compute((byte)2, []));
            expected[6] = 2;
            BinaryPrimitives.WriteUInt32LittleEndian(expected.AsSpan(7), Checksum.Compute((byte)4, [19]));
            expected[11] = 1;
            expected[13] = 4;
            expected[14] = 19;
            Assert.Equal(offset + expected.Length, writer.Length);
            Assert.Equal(expected, bytes.AsSpan(offset).ToArray());
        }
        else
        {
            Assert.Equal(new byte[padding], bytes.AsSpan(offset, padding).ToArray());
            Assert.Equal(offset + padding + 8, writer.Length);
            Assert.Equal(WalFixture.Encode([19]), bytes.AsSpan(offset + padding).ToArray());
        }
    }

    [Fact]
    public void Arguments_disposal_and_ownership_are_explicit()
    {
        using var fixture = new WalFixture();
        Assert.Throws<ArgumentNullException>(() => new LogWriter(null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => new LogWriter(fixture.File, -1));
        var writer = new LogWriter(fixture.File);
        Assert.Throws<ArgumentException>(() => writer.AddRecord([]));
        writer.Dispose();
        writer.Dispose();
        Assert.Throws<ObjectDisposedException>(() => writer.AddRecord([1]));
        Assert.Throws<ObjectDisposedException>(writer.Sync);
        Assert.Equal(0, fixture.File.Length);
        using var second = new LogWriter(fixture.File);
        second.AddRecord([1]);
        second.Dispose();
        second.Dispose();
        Assert.DoesNotContain(fixture.FileSystem.Boundaries, b => b.Operation == FileSystemOperation.Flush);
        Assert.Equal(8, fixture.File.Length);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Storage_failures_are_fail_stop(bool flush, bool after)
    {
        using var fixture = new WalFixture();
        using var writer = new LogWriter(fixture.File);
        writer.AddRecord([1]);
        fixture.FileSystem.ClearBoundaries();
        FileSystemOperation operation = flush ? FileSystemOperation.Flush : FileSystemOperation.Write;
        fixture.FileSystem.InjectFault(operation, timing: after ? FaultTiming.After : FaultTiming.Before,
            discardUnsyncedOnFlushFailure: flush);
        if (flush)
        {
            Assert.Throws<IOException>(writer.Sync);
        }
        else
        {
            Assert.Throws<IOException>(() => writer.AddRecord(new byte[100000]));
        }

        Assert.True(writer.IsFaulted);
        Assert.Equal(8, writer.Length);
        int boundaries = fixture.FileSystem.Boundaries.Length;
        Assert.Throws<InvalidOperationException>(() => writer.AddRecord([2]));
        Assert.Throws<InvalidOperationException>(writer.Sync);
        Assert.Equal(boundaries, fixture.FileSystem.Boundaries.Length);
    }

    [Fact]
    public void Every_record_has_one_write_boundary_including_padding_and_fragments()
    {
        using var fixture = new WalFixture();
        using var writer = new LogWriter(fixture.File);
        fixture.FileSystem.ClearBoundaries();
        writer.AddRecord(new byte[32760]);
        writer.AddRecord(new byte[200000]);
        FileSystemBoundary[] boundaries = fixture.FileSystem.Boundaries;
        Assert.Equal(4, boundaries.Length);
        for (int index = 0; index < boundaries.Length; index++)
        {
            Assert.Equal(FileSystemOperation.Write, boundaries[index].Operation);
            Assert.Equal(index % 2 == 0 ? FaultTiming.Before : FaultTiming.After, boundaries[index].Timing);
        }
    }

    [Theory]
    [InlineData(20)]
    [InlineData(80)]
    [InlineData(140)]
    public async Task Concurrent_sync_preserves_every_record_through_the_captured_length(int rendezvous)
    {
        for (int round = 0; round < 8; round++)
        {
            using var fixture = new WalFixture();
            using var writer = new LogWriter(fixture.File);
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            long captured = 0;
            var append = Task.Run(async () =>
            {
                for (int i = 0; i < 200; i++)
                {
                    writer.AddRecord([(byte)i]);
                    if (i == rendezvous)
                    {
                        ready.SetResult();
                        await resume.Task.WaitAsync(TestContext.Current.CancellationToken);
                    }
                    Thread.Yield();
                }
            }, TestContext.Current.CancellationToken);
            await ready.Task.WaitAsync(TestContext.Current.CancellationToken);
            var sync = Task.Run(() =>
            {
                captured = writer.Length;
                resume.SetResult();
                writer.Sync();
            }, TestContext.Current.CancellationToken);
            await Task.WhenAll(append, sync);
            Assert.True(captured >= (rendezvous + 1) * 8);
            fixture.FileSystem.Crash();
            using IRandomAccessFile recovered = fixture.FileSystem.OpenFile(fixture.PathName);
            Assert.True(recovered.Length >= captured);
            using var reader = new LogReader(recovered, "000001.log");
            for (int i = 0; i < captured / 8; i++)
            {
                WalFixture.ExpectRecord(reader, [(byte)i], i * 8);
            }
        }
    }
    [Fact]
    public async Task Length_is_published_after_write_and_overlapping_sync_preserves_the_prefix()
    {
        using var fixture = new WalFixture();
        using var file = new PausedWriteFile(fixture.File);
        using var writer = new LogWriter(file);
        for (int index = 0; index < 50; index++)
        {
            writer.AddRecord([(byte)index]);
        }

        long captured = writer.Length;
        file.PauseWrites = true;
        var append = Task.Run(() => writer.AddRecord(new byte[100000]), TestContext.Current.CancellationToken);
        try
        {
            await file.WriteEntered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.Equal(captured, writer.Length);
            var syncEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var sync = Task.Run(() =>
            {
                syncEntered.SetResult();
                writer.Sync();
            }, TestContext.Current.CancellationToken);
            await syncEntered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            file.ReleaseWrite.Set();
            await Task.WhenAll(append, sync).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        }
        finally
        {
            file.ReleaseWrite.Set();
            await append;
        }

        fixture.FileSystem.Crash();
        using IRandomAccessFile recovered = fixture.FileSystem.OpenFile(fixture.PathName);
        Assert.True(recovered.Length >= captured);
        using var reader = new LogReader(recovered, "000001.log");
        for (int index = 0; index < 50; index++)
        {
            WalFixture.ExpectRecord(reader, [(byte)index], index * 8);
        }

        LogReadResult tail = reader.ReadRecord(out ReadOnlySpan<byte> record);
        if (tail == LogReadResult.Record)
        {
            Assert.Equal(new byte[100000], record.ToArray());
            Assert.Equal(captured, reader.RecordOffset);
            WalFixture.ExpectEnd(reader);
        }
        else if (tail == LogReadResult.Defect) { Assert.Equal(captured, reader.DefectOffset); }
        else { Assert.Equal(LogReadResult.EndOfFile, tail); }
    }

    [Theory]
    [InlineData(164729)]
    [InlineData(952231)]
    public void Seeded_random_round_trips(int seed)
    {
        var random = new Random(seed);
        byte[][] records = new byte[100][];
        for (int i = 0; i < records.Length; i++)
        {
            records[i] = new byte[random.Next(1, 200001)];
            random.NextBytes(records[i]);
        }

        using var file = new PrefixFile(WalFixture.Encode(records)) { MaxRead = 7999 };
        using var reader = new LogReader(file, "000001.log");
        foreach (byte[] expected in records)
        {
            LogReadResult result = reader.ReadRecord(out ReadOnlySpan<byte> actual);
            Assert.True(result == LogReadResult.Record && expected.AsSpan().SequenceEqual(actual), $"Seed={seed}; offset={reader.RecordOffset}; result={result}");
        }

        Assert.True(reader.ReadRecord(out _) == LogReadResult.EndOfFile, $"Seed={seed}; expected EOF");
    }

    private sealed class PausedWriteFile(IRandomAccessFile inner) : IRandomAccessFile
    {
        internal bool PauseWrites { get; set; }
        internal TaskCompletionSource WriteEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ManualResetEventSlim ReleaseWrite { get; } = new();
        public long Length => inner.Length;
        public int Read(Span<byte> destination, long offset) => inner.Read(destination, offset);
        public void SetLength(long length) => inner.SetLength(length);
        public void FlushToDisk() => inner.FlushToDisk();

        public void Write(ReadOnlySpan<byte> source, long offset)
        {
            inner.Write(source, offset);
            if (PauseWrites)
            {
                WriteEntered.SetResult();
                if (!ReleaseWrite.Wait(TimeSpan.FromSeconds(10)))
                {
                    throw new TimeoutException("Timed out waiting to complete the positional write.");
                }
            }
        }

        public void Dispose() => ReleaseWrite.Dispose();
    }
}
