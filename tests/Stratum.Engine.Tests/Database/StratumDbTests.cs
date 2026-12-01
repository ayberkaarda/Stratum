using System.Buffers;
using System.Text;
using Stratum.Engine.IO;
using static Stratum.Engine.Tests.Database.DatabaseTestKit;

namespace Stratum.Engine.Tests.Database;

public sealed class StratumDbTests
{
    [Fact]
    public async Task Put_delete_and_batches_are_visible_to_lookups_and_iteration()
    {
        var fileSystem = new InMemoryFileSystem();
        await using StratumDb db = await OpenAsync(fileSystem, NewPath());
        Assert.Equal(0UL, db.VisibleSequence);
        Assert.Empty(db.RecoveryFindings);

        await PutAsync(db, "b", "2");
        await PutAsync(db, "a", "1");
        await PutAsync(db, "empty", "");
        await PutAsync(db, "gone", "x");
        await db.DeleteAsync(Bytes("gone"), null, Token);
        using (var batch = new WriteBatch())
        {
            batch.Put(Bytes("c"), Bytes("3")).Put(Bytes("c"), Bytes("33")).Delete(Bytes("b"));
            await db.WriteAsync(batch, new WriteOptions { SyncMode = SyncMode.Always }, Token);
        }

        Assert.Equal(8UL, db.VisibleSequence);
        Assert.Equal("1", Get(db, "a"));
        Assert.Null(Get(db, "b"));
        Assert.Equal("33", Get(db, "c"));
        Assert.Equal("", Get(db, "empty"));
        Assert.Null(Get(db, "gone"));
        Assert.Null(Get(db, "missing"));
        Assert.Equal(["a", "c", "empty"], Keys(db));

        using StratumIterator iterator = db.CreateIterator();
        iterator.SeekToLast();
        Assert.Equal("empty", Encoding.UTF8.GetString(iterator.Key));
        Assert.Equal(3UL, iterator.Sequence);
        Assert.Equal(8UL, iterator.SnapshotSequence);
        iterator.Prev();
        Assert.Equal("33", Encoding.UTF8.GetString(iterator.Value));
        Assert.Equal(7UL, iterator.Sequence);
    }

    [Fact]
    public async Task Empty_batch_consumes_no_sequence_and_writes_nothing()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        await using StratumDb db = await OpenAsync(fileSystem, path);
        fileSystem.ClearBoundaries();

        using var batch = new WriteBatch();
        await db.WriteAsync(batch, new WriteOptions { SyncMode = SyncMode.Always }, Token);

        Assert.Equal(0UL, db.VisibleSequence);
        Assert.Empty(fileSystem.Boundaries);
        await PutAsync(db, "a", "1");
        Assert.Equal(1UL, db.VisibleSequence);
    }

    [Fact]
    public async Task Lookup_copies_only_the_value_and_leaves_the_destination_untouched_on_absence()
    {
        await using StratumDb db = await OpenAsync(new InMemoryFileSystem(), NewPath());
        await PutAsync(db, "k", "value");
        await PutAsync(db, "e", "");
        await db.DeleteAsync(Bytes("d"), null, Token);

        var destination = new ArrayBufferWriter<byte>();
        destination.Write("prefix-"u8);
        Assert.True(db.TryGet("k"u8, destination, new ReadOptions { FillCache = false }));
        Assert.Equal("prefix-value", Encoding.UTF8.GetString(destination.WrittenSpan));
        Assert.False(db.TryGet("d"u8, destination));
        Assert.False(db.TryGet("x"u8, destination));
        Assert.True(db.TryGet("e"u8, destination));
        Assert.Equal("prefix-value", Encoding.UTF8.GetString(destination.WrittenSpan));
    }

    [Fact]
    public async Task Lookup_allocates_nothing_besides_destination_growth()
    {
        await using StratumDb db = await OpenAsync(new InMemoryFileSystem(), NewPath());
        await PutAsync(db, "k", "value");
        var destination = new ArrayBufferWriter<byte>(64);
        byte[] key = Bytes("k");
        byte[] missing = Bytes("m");
        int wrong = 0;
        long allocated = AllocationMeter.MeasureSteadyState(_ =>
        {
            if (!db.TryGet(key, destination) || destination.WrittenCount != 5 || db.TryGet(missing, destination))
            {
                wrong++;
            }

            destination.ResetWrittenCount();
        }, 10_000);

        Assert.Equal(0, allocated);
        Assert.Equal(0, wrong);
    }

    [Fact]
    public async Task Pooled_write_requests_report_failures_and_are_reused_afterwards()
    {
        await using StratumDb db = await OpenAsync(new InMemoryFileSystem(), NewPath());
        for (int round = 0; round < 50; round++)
        {
            CancellationToken token = TestContext.Current.CancellationToken;
            await db.PutAsync(Bytes("k"), Bytes("v" + round.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                ct: token);
            await Assert.ThrowsAsync<ArgumentException>(
                async () => await db.PutAsync(ReadOnlyMemory<byte>.Empty, Bytes("v"), ct: token));
            await db.DeleteAsync(Bytes("gone"), ct: token);
        }

        var destination = new ArrayBufferWriter<byte>();
        Assert.True(db.TryGet("k"u8, destination));
        Assert.Equal("v49", Encoding.UTF8.GetString(destination.WrittenSpan));
    }

    [Fact]
    public async Task Arguments_are_validated_before_anything_else()
    {
        await using StratumDb db = await OpenAsync(new InMemoryFileSystem(), NewPath(),
            new StratumOptions { MaxBatchBytes = 1024, GroupCommitBytes = 512, MaxBatchOperations = 2 });
        var destination = new ArrayBufferWriter<byte>();
        byte[] longKey = new byte[4097];

        Assert.Throws<ArgumentException>("key", () => db.TryGet([], destination));
        Assert.Throws<ArgumentException>("key", () => db.TryGet(longKey, destination));
        Assert.Throws<ArgumentNullException>("destination", () => db.TryGet("k"u8, null!));
        Assert.Throws<ArgumentException>("options", () => db.TryGet("k"u8, destination, new ReadOptions { LowerBound = Bytes("a") }));
        Assert.Throws<ArgumentException>("options", () => db.TryGet("k"u8, destination, new ReadOptions { UpperBound = Bytes("a") }));
        Assert.Throws<ArgumentException>("options", () => db.TryGet("k"u8, destination, new ReadOptions { Prefix = Bytes("a") }));

        await Assert.ThrowsAsync<ArgumentException>("key", () => db.PutAsync(Array.Empty<byte>(), Bytes("v"), null, Token).AsTask());
        await Assert.ThrowsAsync<ArgumentException>("key", () => db.PutAsync(longKey, Bytes("v"), null, Token).AsTask());
        await Assert.ThrowsAsync<ArgumentException>("value",
            () => db.PutAsync(Bytes("k"), new byte[(4 * 1024 * 1024) + 1], null, Token).AsTask());
        await Assert.ThrowsAsync<ArgumentException>("value", () => db.PutAsync(Bytes("k"), new byte[2000], null, Token).AsTask());
        await Assert.ThrowsAsync<ArgumentException>("key", () => db.DeleteAsync(Array.Empty<byte>(), null, Token).AsTask());
        await Assert.ThrowsAsync<ArgumentException>("key", () => db.DeleteAsync(new byte[1100], null, Token).AsTask());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("options",
            () => db.PutAsync(Bytes("k"), Bytes("v"), new WriteOptions { SyncMode = (SyncMode)7 }, Token).AsTask());
        await Assert.ThrowsAsync<ArgumentNullException>("batch", () => db.WriteAsync(null!, null, Token).AsTask());

        using var tooMany = new WriteBatch();
        tooMany.Put(Bytes("a"), Bytes("1")).Put(Bytes("b"), Bytes("2")).Put(Bytes("c"), Bytes("3"));
        await Assert.ThrowsAsync<ArgumentException>("batch", () => db.WriteAsync(tooMany, null, Token).AsTask());
        using var tooLarge = new WriteBatch();
        tooLarge.Put(Bytes("a"), new byte[1500]);
        await Assert.ThrowsAsync<ArgumentException>("batch", () => db.WriteAsync(tooLarge, null, Token).AsTask());
        Assert.Equal(0UL, db.VisibleSequence);
    }

    [Fact]
    public async Task Iterator_honors_bounds_and_captures_its_sequence()
    {
        await using StratumDb db = await OpenAsync(new InMemoryFileSystem(), NewPath());
        foreach (string key in new[] { "a", "b", "c", "d", "e" })
        {
            await PutAsync(db, key, key);
        }

        Assert.Equal(["b", "c", "d"], Keys(db, new ReadOptions { LowerBound = Bytes("b"), UpperBound = Bytes("e") }));
        Assert.Equal(["d", "e"], Keys(db, new ReadOptions { LowerBound = Bytes("cc") }));
        Assert.Empty(Keys(db, new ReadOptions { LowerBound = Bytes("d"), UpperBound = Bytes("b") }));

        using StratumIterator iterator = db.CreateIterator();
        await PutAsync(db, "f", "f");
        await db.DeleteAsync(Bytes("a"), null, Token);
        iterator.SeekToFirst();
        Assert.Equal("a", Encoding.UTF8.GetString(iterator.Key));
        iterator.SeekToLast();
        Assert.Equal("e", Encoding.UTF8.GetString(iterator.Key));
        Assert.Equal(5UL, iterator.SnapshotSequence);
    }

    [Fact]
    public async Task Prefix_mode_requires_an_extractor_and_intersects_its_bounds()
    {
        await using (StratumDb plain = await OpenAsync(new InMemoryFileSystem(), NewPath()))
        {
            Assert.Throws<ArgumentException>("options", () => plain.CreateIterator(new ReadOptions { Prefix = Bytes("ab") }));
        }

        await using StratumDb db = await OpenAsync(new InMemoryFileSystem(), NewPath(),
            new StratumOptions { PrefixExtractor = new TwoBytePrefixExtractor() });
        foreach (string key in new[] { "aa1", "ab", "ab1", "ab2", "ab3", "ac1", "b" })
        {
            await PutAsync(db, key, key);
        }

        await db.PutAsync(new byte[] { 0xFF, 0xFF, 1 }, Bytes("max"), null, Token);

        Assert.Equal(["ab", "ab1", "ab2", "ab3"], Keys(db, new ReadOptions { Prefix = Bytes("ab") }));
        Assert.Equal(["ab2"], Keys(db, new ReadOptions { Prefix = Bytes("ab"), LowerBound = Bytes("ab2"), UpperBound = Bytes("ab3") }));
        Assert.Equal(["ab1", "ab2", "ab3"], Keys(db, new ReadOptions { Prefix = Bytes("ab"), LowerBound = Bytes("ab1"), UpperBound = Bytes("b") }));
        Assert.Equal(["ab", "ab1"], Keys(db, new ReadOptions { Prefix = Bytes("ab"), LowerBound = Bytes("a"), UpperBound = Bytes("ab2") }));
        Assert.Empty(Keys(db, new ReadOptions { Prefix = Bytes("zz") }));

        using StratumIterator top = db.CreateIterator(new ReadOptions { Prefix = new byte[] { 0xFF, 0xFF } });
        top.SeekToFirst();
        Assert.True(top.IsValid);
        Assert.Equal("max", Encoding.UTF8.GetString(top.Value));
    }

    [Fact]
    public async Task Dispose_invalidates_iterators_rejects_calls_and_is_idempotent()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        StratumDb db = await OpenAsync(fileSystem, path);
        await PutAsync(db, "a", "1");
        StratumIterator open = db.CreateIterator();
        open.SeekToFirst();
        StratumIterator released = db.CreateIterator();
        released.Dispose();

        ValueTask first = db.DisposeAsync();
        ValueTask second = db.DisposeAsync();
        await first;
        await second;
        await db.DisposeAsync();

        Assert.Throws<ObjectDisposedException>(() => open.IsValid);
        Assert.Throws<ObjectDisposedException>(() => open.Next());
        Assert.Throws<ObjectDisposedException>(() => open.SeekToFirst());
        open.Dispose();

        await AssertDisposedAsync(() => PutAsync(db, "b", "2").AsTask());
        await AssertDisposedAsync(() => db.DeleteAsync(Bytes("a"), null, Token).AsTask());
        using var batch = new WriteBatch();
        await AssertDisposedAsync(() => db.WriteAsync(batch, null, Token).AsTask());
        await AssertDisposedAsync(() => db.FlushAsync(Token).AsTask());
        Assert.Equal(StratumErrorCode.Disposed, Assert.Throws<StratumException>(() => Get(db, "a")).Code);
        Assert.Equal(StratumErrorCode.Disposed, Assert.Throws<StratumException>(() => db.CreateIterator()).Code);

        await using StratumDb reopened = await OpenAsync(fileSystem, path);
        Assert.Equal("1", Get(reopened, "a"));
    }

    [Fact]
    public async Task Read_only_database_disposes_without_writing()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        await using (StratumDb created = await OpenAsync(fileSystem, path))
        {
            await PutAsync(created, "a", "1");
        }

        StratumDb db = await OpenAsync(fileSystem, path, new StratumOptions { ReadOnly = true });
        using StratumIterator iterator = db.CreateIterator();
        fileSystem.ClearBoundaries();
        await db.DisposeAsync();
        Assert.Empty(fileSystem.Boundaries);
        Assert.Throws<ObjectDisposedException>(() => iterator.IsValid);
        Assert.Equal(StratumErrorCode.Disposed, (await Assert.ThrowsAsync<StratumException>(
            () => PutAsync(db, "b", "2").AsTask())).Code);
    }

    [Fact]
    public async Task Open_creates_a_fresh_segment_and_honors_creation_options()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => OpenAsync(fileSystem, path, new StratumOptions { CreateIfMissing = false }).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => OpenAsync(fileSystem, path, new StratumOptions { ReadOnly = true }).AsTask());

        fileSystem.CreateDirectory(path);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => OpenAsync(fileSystem, path, new StratumOptions { ReadOnly = true }).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => OpenAsync(fileSystem, path, new StratumOptions { CreateIfMissing = false }).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => OpenAsync(fileSystem, path, new StratumOptions { ReadOnly = true }).AsTask());

        fileSystem.ClearBoundaries();
        await using (StratumDb db = await OpenAsync(fileSystem, path, new StratumOptions { ErrorIfExists = true }))
        {
            Assert.True(fileSystem.FileExists(LogPath(path, 1)));
            FileSystemBoundary[] boundaries = fileSystem.Boundaries;
            int created = Array.FindIndex(boundaries, boundary => boundary.Operation == FileSystemOperation.Create
                && boundary.Timing == FaultTiming.After);
            int synced = Array.FindIndex(boundaries, boundary => boundary.Operation == FileSystemOperation.SyncDirectory
                && boundary.Timing == FaultTiming.After);
            Assert.InRange(created, 0, synced);
        }

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => OpenAsync(fileSystem, path, new StratumOptions { ErrorIfExists = true }).AsTask());
        await using StratumDb reopened = await OpenAsync(fileSystem, path, new StratumOptions { CreateIfMissing = false });
        Assert.Equal([1UL], reopened.DescribeCurrentVersion().LiveWalNumbers);
        Assert.Equal(["MANIFEST-000004"], FilesOfKind(fileSystem, path, DatabaseFileKind.Manifest));
    }

    [Fact]
    public async Task Second_open_of_a_live_directory_is_rejected_until_disposal()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        StratumDb db = await OpenAsync(fileSystem, path);

        await Assert.ThrowsAsync<DatabaseLockedException>(() => OpenAsync(fileSystem, path).AsTask());
        await Assert.ThrowsAsync<DatabaseLockedException>(
            () => OpenAsync(fileSystem, path, new StratumOptions { ReadOnly = true }).AsTask());
        Assert.False(fileSystem.FileExists(LogPath(path, 2)));

        await db.DisposeAsync();
        await using StratumDb reopened = await OpenAsync(fileSystem, path);
    }

    [Fact]
    public async Task Open_validates_arguments_and_honors_cancellation()
    {
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        await Assert.ThrowsAsync<ArgumentNullException>(
            () => StratumDb.OpenAsync(path, null!, fileSystem, Token).AsTask());
        await Assert.ThrowsAsync<ArgumentException>(
            () => StratumDb.OpenAsync("", new StratumOptions(), fileSystem, Token).AsTask());
        await Assert.ThrowsAsync<ArgumentNullException>(
            () => StratumDb.OpenAsync(path, new StratumOptions(), null!, Token).AsTask());
        await Assert.ThrowsAnyAsync<ArgumentException>(
            () => StratumDb.OpenAsync(path, new StratumOptions { WriteQueueCapacity = 0 }, fileSystem, Token).AsTask());

        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => StratumDb.OpenAsync(path, new StratumOptions(), fileSystem, cancellation.Token).AsTask());
        Assert.Empty(fileSystem.Boundaries);
    }

    [Fact]
    public async Task Physical_file_system_round_trip()
    {
        string path = NewPath();
        try
        {
            await using (StratumDb db = await StratumDb.OpenAsync(path, new StratumOptions(), Token))
            {
                await PutAsync(db, "k", "v", SyncMode.Always);
                await PutAsync(db, "big", new string('b', 50000));
            }

            await using StratumDb reopened = await StratumDb.OpenAsync(path, new StratumOptions { CreateIfMissing = false }, Token);
            Assert.Equal("v", Get(reopened, "k"));
            Assert.Equal(50000, Get(reopened, "big")!.Length);
            Assert.Equal(2UL, reopened.VisibleSequence);
        }
        finally
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
    }

    private static async Task AssertDisposedAsync(Func<Task> action)
    {
        StratumException exception = await Assert.ThrowsAsync<StratumException>(action);
        Assert.Equal(StratumErrorCode.Disposed, exception.Code);
    }
}
