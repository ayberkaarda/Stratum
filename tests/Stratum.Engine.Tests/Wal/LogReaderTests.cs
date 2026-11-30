using System.Buffers.Binary;
using Stratum.Engine.Primitives;
using Stratum.Engine.Wal;

namespace Stratum.Engine.Tests.Wal;

public sealed class LogReaderTests
{
    [Fact]
    public void Empty_file_and_only_block_tail_padding_are_clean()
    {
        using var empty = new PrefixFile([]);
        using var emptyReader = new LogReader(empty, "000001.log");
        WalFixture.ExpectEnd(emptyReader);
        byte[] payload = new byte[32757];
        byte[] bytes = new byte[32768];
        WalFixture.Encode(payload).CopyTo(bytes, 0);
        bytes.AsSpan(32764).Fill(255);
        using var padded = new PrefixFile(bytes);
        using var reader = new LogReader(padded, "000001.log");
        WalFixture.ExpectRecord(reader, payload, 0);
        WalFixture.ExpectEnd(reader);
    }

    [Fact]
    public void Every_byte_truncation_of_a_multifragment_record_is_detected()
    {
        byte[] prefix = WalFixture.Encode([91]);
        byte[] complete = WalFixture.Encode([91], new byte[32762]);
        using var file = new PrefixFile(complete);
        for (int length = prefix.Length + 1; length < complete.Length; length++)
        {
            file.SetLength(length);
            using var reader = new LogReader(file, "000001.log");
            WalFixture.ExpectRecord(reader, [91], 0);
            LogReadResult result = reader.ReadRecord(out ReadOnlySpan<byte> actual);
            Assert.True(result == LogReadResult.Defect && reader.DefectOffset == prefix.Length && actual.IsEmpty,
                $"Truncation={length}; result={result}; defect={reader.DefectOffset}");
            Assert.NotNull(reader.DefectReason);
            WalFixture.ExpectEnd(reader);
        }
    }

    [Fact]
    public void Every_header_bit_flip_is_detected_at_the_first_fragment()
    {
        byte[] bytes = WalFixture.Encode([91], new byte[32762]);
        int[] headers = [8, 32768];
        foreach (int header in headers)
        {
            for (int field = 0; field < 7; field++)
            {
                for (int bit = 0; bit < 8; bit++)
                {
                    bytes[header + field] ^= (byte)(1 << bit);
                    using var file = new PrefixFile(bytes);
                    using var reader = new LogReader(file, "000001.log");
                    WalFixture.ExpectRecord(reader, [91], 0);
                    Assert.Equal(LogReadResult.Defect, reader.ReadRecord(out _));
                    Assert.Equal(8, reader.DefectOffset);
                    bytes[header + field] ^= (byte)(1 << bit);
                }
            }
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    [InlineData(255)]
    public void Invalid_types_are_defects_even_with_matching_checksums(byte type)
    {
        byte[] bytes = Fragment(type, [17]);
        ExpectDefect(bytes, 0);
    }

    [Fact]
    public void Payload_over_block_boundary_is_a_defect()
    {
        byte[] bytes = Fragment(1, [17]);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(4), ushort.MaxValue);
        ExpectDefect(bytes, 0);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(6)]
    [InlineData(7)]
    public void Header_and_payload_truncations_are_distinct_defects(int length)
    {
        byte[] bytes = Fragment(1, [17]);
        using var file = new PrefixFile(bytes);
        file.SetLength(length);
        using var reader = new LogReader(file, "000001.log");
        Assert.Equal(LogReadResult.Defect, reader.ReadRecord(out _));
        Assert.Contains(length < 7 ? "header" : "payload", reader.DefectReason);
        Assert.Equal(0, reader.DefectOffset);
        WalFixture.ExpectEnd(reader);
    }

    [Fact]
    public void Empty_full_and_empty_assembled_records_are_defects()
    {
        ExpectDefect(Fragment(1, []), 0);
        ExpectDefect(Join(Fragment(2, []), Fragment(4, [])), 0);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public void Initial_orphan_is_reported_then_continuations_are_skipped(byte type)
    {
        byte[] bytes = Join(Fragment(type, [12]), Fragment(3, [13]), Fragment(4, [14]), Fragment(1, [15]));
        using var file = new PrefixFile(bytes);
        using var reader = new LogReader(file, "000001.log");
        Assert.Equal(LogReadResult.Defect, reader.ReadRecord(out _));
        Assert.Equal(0, reader.DefectOffset);
        WalFixture.ExpectRecord(reader, [15], 24);
        WalFixture.ExpectEnd(reader);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Valid_full_or_first_after_a_pending_record_is_preserved(bool fragmented)
    {
        byte[] prefix = Fragment(2, [11]);
        byte[] next = fragmented ? Join(Fragment(2, [12]), Fragment(3, []), Fragment(4, [13])) : Fragment(1, [12, 13]);
        using var file = new PrefixFile(Join(prefix, next));
        using var reader = new LogReader(file, "000001.log");
        Assert.Equal(LogReadResult.Defect, reader.ReadRecord(out _));
        Assert.Equal(0, reader.DefectOffset);
        WalFixture.ExpectRecord(reader, [12, 13], prefix.Length);
        WalFixture.ExpectEnd(reader);
    }

    [Fact]
    public void Eof_after_first_or_middle_reports_the_start_once()
    {
        ExpectDefect(Fragment(2, [11]), 0);
        ExpectDefect(Join(Fragment(2, [11]), Fragment(3, [12])), 0);
        byte[] first = Fragment(2, new byte[32761]);
        ExpectDefect(first, 0);
    }

    [Fact]
    public void Header_damage_skips_the_block_and_never_joins_across_damage()
    {
        byte[] bytes = new byte[32768 * 3 + 8];
        Fragment(2, new byte[32761]).CopyTo(bytes, 0);
        Fragment(3, new byte[32761]).CopyTo(bytes, 32768);
        bytes[32768] ^= 1;
        Fragment(4, [21]).CopyTo(bytes, 65536);
        Fragment(1, [22]).CopyTo(bytes, 65544);
        Fragment(1, [23]).CopyTo(bytes, 98304);
        using var file = new PrefixFile(bytes);
        using var reader = new LogReader(file, "000001.log");
        Assert.Equal(LogReadResult.Defect, reader.ReadRecord(out _));
        Assert.Equal(0, reader.DefectOffset);
        WalFixture.ExpectRecord(reader, [22], 65544);
    }

    [Fact]
    public void Defect_without_pending_record_uses_its_own_offset_and_next_block_resumes()
    {
        byte[] bytes = new byte[32776];
        Fragment(1, [1]).CopyTo(bytes, 0);
        Fragment(1, [2]).CopyTo(bytes, 8);
        bytes[8] ^= 1;
        Fragment(1, [3]).CopyTo(bytes, 16);
        Fragment(1, [4]).CopyTo(bytes, 32768);
        using var file = new PrefixFile(bytes);
        using var reader = new LogReader(file, "000001.log");
        WalFixture.ExpectRecord(reader, [1], 0);
        Assert.Equal(LogReadResult.Defect, reader.ReadRecord(out _));
        Assert.Equal(8, reader.DefectOffset);
        WalFixture.ExpectRecord(reader, [4], 32768);
        WalFixture.ExpectEnd(reader);
    }

    [Fact]
    public void Record_size_limit_is_enforced_without_returning_a_partial_record()
    {
        using var file = new PrefixFile(WalFixture.Encode(new byte[40000]));
        using var reader = new LogReader(file, "000001.log", maxRecordLength: 39999);
        Assert.Equal(LogReadResult.Defect, reader.ReadRecord(out _));
        Assert.Equal(0, reader.DefectOffset);
        Assert.Contains("size limit", reader.DefectReason);
        WalFixture.ExpectEnd(reader);
    }

    [Fact]
    public void Reader_owns_only_buffers_and_propagates_io_errors()
    {
        using var file = new PrefixFile([]);
        Assert.Throws<ArgumentNullException>(() => new LogReader(null!, "000001.log"));
        Assert.Throws<ArgumentNullException>(() => new LogReader(file, null!));
        var reader = new LogReader(file, "000001.log");
        reader.Dispose();
        reader.Dispose();
        Assert.Throws<ObjectDisposedException>(() => reader.ReadRecord(out _));
        Assert.Equal(0, file.Length);
        using var broken = new PrefixFile([]) { ThrowOnRead = true };
        using var brokenReader = new LogReader(broken, "000001.log");
        Assert.Throws<IOException>(() => brokenReader.ReadRecord(out _));
    }

    [Fact]
    public void Seeded_malformed_bytes_always_terminate_without_parser_exceptions()
    {
        const int Seed = 871223;
        var random = new Random(Seed);
        for (int sample = 0; sample < 200; sample++)
        {
            byte[] bytes = new byte[random.Next(1, 100000)];
            random.NextBytes(bytes);
            using var file = new PrefixFile(bytes) { MaxRead = 1999 };
            using var reader = new LogReader(file, "000001.log");
            int calls = 0;
            while (reader.ReadRecord(out _) != LogReadResult.EndOfFile)
            {
                Assert.True(++calls <= bytes.Length / 7 + 2, $"Seed={Seed}; sample={sample}; calls={calls}");
            }
        }
    }

    internal static byte[] Fragment(byte type, ReadOnlySpan<byte> payload)
    {
        byte[] bytes = new byte[7 + payload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, Checksum.Compute(type, payload));
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(4), (ushort)payload.Length);
        bytes[6] = type;
        payload.CopyTo(bytes.AsSpan(7));
        return bytes;
    }

    private static byte[] Join(params byte[][] parts)
    {
        int length = 0;
        foreach (byte[] part in parts)
        {
            length += part.Length;
        }

        byte[] result = new byte[length];
        int position = 0;
        foreach (byte[] part in parts)
        {
            part.CopyTo(result, position);
            position += part.Length;
        }

        return result;
    }

    private static void ExpectDefect(byte[] bytes, long offset)
    {
        using var file = new PrefixFile(bytes);
        using var reader = new LogReader(file, "000001.log");
        Assert.Equal(LogReadResult.Defect, reader.ReadRecord(out ReadOnlySpan<byte> record));
        Assert.True(record.IsEmpty);
        Assert.Equal(offset, reader.DefectOffset);
        Assert.NotNull(reader.DefectReason);
        WalFixture.ExpectEnd(reader);
    }
}
