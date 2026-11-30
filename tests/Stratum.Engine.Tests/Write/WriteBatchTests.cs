using Stratum.Engine.Primitives;
using Stratum.Engine.Tests.Primitives;
using Stratum.Engine.Write;

namespace Stratum.Engine.Tests.Write;

public sealed class WriteBatchTests
{
    /// <summary>The FORMAT.md 9.2 payload: Put("apple", "red"), Delete("pear") at first sequence 1.</summary>
    private const string GoldenPayload =
        "01 00 00 00 00 00 00 00 02 00 00 00 01 05 61 70 70 6c 65 03 72 65 64 00 04 70 65 61 72";

    [Fact]
    public void New_batch_is_an_empty_header()
    {
        using var batch = new WriteBatch();

        Assert.Equal(0, batch.Count);
        Assert.Equal(WriteBatchFormat.HeaderLength, batch.EncodedSize);
        Assert.Equal("000000000000000000000000", Hex.Format(Copy(batch)));
    }

    [Fact]
    public void Representation_matches_the_golden_wal_payload_once_the_header_is_assigned()
    {
        using var batch = new WriteBatch();

        WriteBatch returned = batch.Put("apple"u8, "red"u8).Delete("pear"u8);

        Assert.Same(batch, returned);
        Assert.Equal(2, batch.Count);
        Assert.Equal(29, batch.EncodedSize);
        byte[] representation = Copy(batch);
        Assert.Equal(
            Hex.Format(Hex.Parse("00 00 00 00 00 00 00 00 02 00 00 00 01 05 61 70 70 6c 65 03 72 65 64 00 04 70 65 61 72")),
            Hex.Format(representation));
        WriteBatchFormat.WriteHeader(representation, 1, 2);
        Assert.Equal(Hex.Parse(GoldenPayload), representation);
    }

    [Fact]
    public void Reader_decodes_entries_in_insertion_order_including_repeated_keys_and_empty_values()
    {
        using var batch = new WriteBatch(0);
        batch.Put("k"u8, "1"u8).Delete("k"u8).Put("k"u8, ReadOnlySpan<byte>.Empty);
        byte[] representation = Copy(batch);

        var reader = new WriteBatchReader(representation);

        Assert.Equal(0UL, reader.FirstSequence);
        Assert.Equal(3U, reader.Count);
        Assert.True(reader.TryReadNext(out EntryType type, out ReadOnlySpan<byte> key, out ReadOnlySpan<byte> value));
        Assert.Equal((EntryType.Put, "k", "1"), (type, Text(key), Text(value)));
        Assert.True(reader.TryReadNext(out type, out key, out value));
        Assert.Equal((EntryType.Delete, "k", ""), (type, Text(key), Text(value)));
        Assert.Equal(2U, reader.Index);
        Assert.True(reader.TryReadNext(out type, out key, out value));
        Assert.Equal((EntryType.Put, "k", ""), (type, Text(key), Text(value)));
        Assert.False(reader.TryReadNext(out _, out _, out _));
        Assert.Equal(WriteBatchStatus.Valid, reader.Status);
    }

    [Fact]
    public void Growth_beyond_the_initial_capacity_preserves_entries()
    {
        using var batch = new WriteBatch(12);
        byte[] value = new byte[1000];
        for (int i = 0; i < 100; i++)
        {
            value[0] = (byte)i;
            batch.Put([(byte)(i + 1)], value);
        }

        byte[] representation = Copy(batch);
        WriteBatchFormat.WriteHeader(representation, 7, 100);
        Assert.Equal(WriteBatchStatus.Valid, WriteBatchFormat.Validate(representation, out ulong first, out uint count));
        Assert.Equal((7UL, 100U), (first, count));
        var reader = new WriteBatchReader(representation);
        for (int i = 0; i < 100; i++)
        {
            Assert.True(reader.TryReadNext(out _, out ReadOnlySpan<byte> key, out ReadOnlySpan<byte> decoded));
            Assert.Equal((byte)(i + 1), key[0]);
            Assert.Equal(1000, decoded.Length);
            Assert.Equal((byte)i, decoded[0]);
        }
    }

    [Fact]
    public void Clear_resets_the_batch_for_reuse()
    {
        using var batch = new WriteBatch();
        batch.Put("a"u8, "b"u8);

        batch.Clear();

        Assert.Equal(0, batch.Count);
        Assert.Equal(WriteBatchFormat.HeaderLength, batch.EncodedSize);
        batch.Delete("z"u8);
        byte[] representation = Copy(batch);
        Assert.Equal("000000000000000001000000" + "00017a", Hex.Format(representation));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4097)]
    public void Key_length_outside_the_limits_is_rejected(int length)
    {
        using var batch = new WriteBatch();
        byte[] key = new byte[length];

        Assert.Throws<ArgumentException>("key", () => batch.Put(key, "v"u8));
        Assert.Throws<ArgumentException>("key", () => batch.Delete(key));
        Assert.Equal(0, batch.Count);
    }

    [Fact]
    public void Boundary_key_and_value_lengths_are_accepted()
    {
        using var batch = new WriteBatch();

        batch.Put(new byte[4096], new byte[WriteBatchFormat.MaxValueLength]).Delete(new byte[1]);

        byte[] representation = Copy(batch);
        WriteBatchFormat.WriteHeader(representation, 1, 2);
        Assert.Equal(WriteBatchStatus.Valid, WriteBatchFormat.Validate(representation, out _, out _));
    }

    [Fact]
    public void Value_longer_than_four_mebibytes_is_rejected()
    {
        using var batch = new WriteBatch();

        Assert.Throws<ArgumentException>("value", () => batch.Put("k"u8, new byte[WriteBatchFormat.MaxValueLength + 1]));
        Assert.Equal(0, batch.Count);
    }

    [Fact]
    public void Representation_limit_of_64_mebibytes_is_enforced_without_changing_the_batch()
    {
        using var batch = new WriteBatch();
        byte[] value = new byte[WriteBatchFormat.MaxValueLength];
        int entryLength = WriteBatchFormat.GetEntryLength(EntryType.Put, 1, value.Length);
        int fitting = (WriteBatchFormat.MaxRepresentationLength - WriteBatchFormat.HeaderLength) / entryLength;
        for (int i = 0; i < fitting; i++)
        {
            batch.Put("k"u8, value);
        }

        long remaining = WriteBatchFormat.MaxRepresentationLength - batch.EncodedSize;
        Assert.InRange(remaining, 0, entryLength - 1);

        Assert.Throws<ArgumentException>("value", () => batch.Put("k"u8, value));
        Assert.Equal(fitting, batch.Count);
        int lastValueLength = (int)remaining - 1 - 2 - 4;
        batch.Put("k"u8, new byte[lastValueLength]);
        Assert.Equal(WriteBatchFormat.MaxRepresentationLength, batch.EncodedSize);
        Assert.Throws<ArgumentException>("key", () => batch.Delete("k"u8));
    }

    [Fact]
    public void Constructor_rejects_invalid_capacities()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new WriteBatch(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new WriteBatch(WriteBatchFormat.MaxRepresentationLength + 1));
    }

    [Fact]
    public void Disposed_batch_rejects_every_operation_and_dispose_is_idempotent()
    {
        var batch = new WriteBatch();
        batch.Put("a"u8, "b"u8);

        batch.Dispose();
        batch.Dispose();

        Assert.Throws<ObjectDisposedException>(() => batch.Count);
        Assert.Throws<ObjectDisposedException>(() => batch.EncodedSize);
        Assert.Throws<ObjectDisposedException>(() => batch.Put("a"u8, "b"u8));
        Assert.Throws<ObjectDisposedException>(() => batch.Delete("a"u8));
        Assert.Throws<ObjectDisposedException>(batch.Clear);
        Assert.Throws<ObjectDisposedException>(() => batch.GetShape(out _, out _));
        Assert.Throws<ObjectDisposedException>(() => batch.TryCopyTo(new byte[64], out _, out _));
    }

    [Fact]
    public void Copy_reports_a_short_destination_without_writing()
    {
        using var batch = new WriteBatch();
        batch.Put("a"u8, "b"u8);
        byte[] destination = new byte[16];

        Assert.False(batch.TryCopyTo(destination, out int written, out int count));

        Assert.Equal((0, 0), (written, count));
        Assert.All(destination, b => Assert.Equal(0, b));
        batch.GetShape(out count, out int size);
        Assert.Equal((1, 17), (count, size));
    }

    [Fact]
    public async Task Concurrent_mutation_never_produces_a_torn_copy()
    {
        using var batch = new WriteBatch(16);
        using var stop = new CancellationTokenSource();
        using var started = new ManualResetEventSlim();
        var writer = Task.Run(() =>
        {
            byte[] value = new byte[97];
            while (!stop.IsCancellationRequested)
            {
                batch.Put("key"u8, value);
                started.Set();
                if (batch.EncodedSize > 1 << 20)
                {
                    batch.Clear();
                }
            }
        }, TestContext.Current.CancellationToken);

        try
        {
            Assert.True(started.Wait(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken),
                "The mutating writer did not start.");
            byte[] destination = new byte[(1 << 20) + 1024];
            int validated = 0;
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            for (int i = 0; (i < 2000 || validated == 0) && elapsed.Elapsed < TimeSpan.FromSeconds(20); i++)
            {
                TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
                if (batch.TryCopyTo(destination, out int written, out int count) && count > 0)
                {
                    Span<byte> representation = destination.AsSpan(0, written);
                    WriteBatchFormat.WriteHeader(representation, 1, (uint)count);
                    Assert.Equal(WriteBatchStatus.Valid, WriteBatchFormat.Validate(representation, out _, out _));
                    validated++;
                }
            }

            Assert.True(validated > 0);
        }
        finally
        {
            await stop.CancelAsync();
            await writer;
        }
    }

    private static byte[] Copy(WriteBatch batch)
    {
        batch.GetShape(out int count, out int size);
        byte[] destination = new byte[size];
        Assert.True(batch.TryCopyTo(destination, out int written, out int copied));
        Assert.Equal((size, count), (written, copied));
        return destination;
    }

    private static string Text(ReadOnlySpan<byte> bytes) => System.Text.Encoding.ASCII.GetString(bytes);
}
