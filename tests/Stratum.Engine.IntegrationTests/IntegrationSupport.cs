using System.Buffers;
using Stratum.Engine.IO;
using Stratum.Engine.Primitives.Comparers;
using Stratum.Engine.SSTable;

namespace Stratum.Engine.IntegrationTests;

internal static class IntegrationSupport
{
    internal static async Task AssertCollectedAsync(StratumDb database, IFileSystem fileSystem, string path)
    {
        Assert.Null(database.GetStats().OldestRetainedSequence);
        await database.CompactRangeAsync(null, null, TestContext.Current.CancellationToken);
        await database.StopBackgroundWorkAndCollectAsync();
        Assert.Null(database.GetStats().OldestRetainedSequence);
        AssertLiveTables(database, fileSystem, path);
        string[] expected = database.DescribeCurrentVersion().Files
            .Select(file => file.Number.ToString("D6", System.Globalization.CultureInfo.InvariantCulture) + ".sst")
            .Order(StringComparer.Ordinal).ToArray();
        string[] actual = fileSystem.ListFiles(path).Where(file => file.EndsWith(".sst", StringComparison.Ordinal))
            .Select(file => Path.GetFileName(file)).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(expected, actual);
    }

    internal static async Task AssertVersionHistoryAsync(int seed)
    {
        var fileSystem = new InMemoryFileSystem();
        await using StratumDb database = await StratumDb.OpenAsync(MemoryPath("history-" + seed),
            SmallOptions() with { MemTableBytes = 1024 * 1024, L0CompactionTrigger = 6, Level1Bytes = 1024 * 1024 },
            fileSystem.CreateCrashSession(), ct: TestContext.Current.CancellationToken);
        byte[] key = [0x40];
        byte[] deleted = [0x41];
        await database.PutAsync(key, new byte[] { 1 }, ct: TestContext.Current.CancellationToken);
        await database.PutAsync(deleted, new byte[] { 1 }, ct: TestContext.Current.CancellationToken);
        await database.CompactRangeAsync(null, null, TestContext.Current.CancellationToken);
        Assert.Contains(database.DescribeCurrentVersion().Files, file => file.Level > 1);
        await database.PutAsync(key, new byte[] { 2 }, ct: TestContext.Current.CancellationToken);
        await database.FlushAsync(TestContext.Current.CancellationToken);
        using Snapshot snapshot = database.AcquireSnapshot();
        await database.PutAsync(key, new byte[] { 3 }, ct: TestContext.Current.CancellationToken);
        await database.DeleteAsync(deleted, ct: TestContext.Current.CancellationToken);
        await database.FlushAsync(TestContext.Current.CancellationToken);
        Assert.True(database.DescribeCurrentVersion().Files.Count(file => file.Level == 0) >= 2);
        Assert.Equal(new byte[] { 3 }, Get(database, key));
        Assert.Null(Get(database, deleted));
        await database.CompactRangeAsync(null, null, TestContext.Current.CancellationToken);
        Assert.Equal(new byte[] { 3 }, Get(database, key));
        Assert.Null(Get(database, deleted));
        SortedDictionary<byte[], byte[]> retained = NewModel();
        retained[key] = [2];
        retained[deleted] = [1];
        using StratumIterator iterator = database.CreateIterator(new ReadOptions { Snapshot = snapshot });
        iterator.SeekToFirst();
        foreach (KeyValuePair<byte[], byte[]> pair in retained)
        {
            Assert.True(iterator.IsValid);
            Assert.Equal(pair.Key, iterator.Key.ToArray());
            Assert.Equal(pair.Value, iterator.Value.ToArray());
            Assert.Equal(pair.Value, Get(database, pair.Key, new ReadOptions { Snapshot = snapshot }));
            iterator.Next();
        }
        Assert.False(iterator.IsValid);
    }

    internal static async Task AssertObsoleteWalAsync(int seed)
    {
        var fileSystem = new InMemoryFileSystem();
        string path = MemoryPath("obsolete-" + seed);
        string obsolete;
        byte[] bytes;
        ulong logNumber;
        await using (StratumDb database = await StratumDb.OpenAsync(path, SmallOptions(), fileSystem.CreateCrashSession(), 512,
            manualCollection: true, ct: TestContext.Current.CancellationToken))
        {
            using WriteBatch first = WalCrashTests.Batch(0);
            await database.WriteAsync(first, new WriteOptions { SyncMode = SyncMode.Always }, TestContext.Current.CancellationToken);
            obsolete = LastLog(fileSystem, path);
            bytes = ReadAll(fileSystem, obsolete);
            await database.FlushAsync(TestContext.Current.CancellationToken);
            using WriteBatch second = WalCrashTests.Batch(1);
            await database.WriteAsync(second, new WriteOptions { SyncMode = SyncMode.Always }, TestContext.Current.CancellationToken);
            await database.FlushAsync(TestContext.Current.CancellationToken);
            logNumber = database.DescribeCurrentVersion().LogNumber;
            Assert.True(ulong.Parse(Path.GetFileNameWithoutExtension(obsolete), System.Globalization.CultureInfo.InvariantCulture) < logNumber);
        }
        // Reproduce a partially completed collection pass: the oldest segment remains,
        // while the later retired segment containing its deletion has been removed.
        foreach (string file in fileSystem.ListFiles(path))
        {
            if (file != obsolete && file.EndsWith(".log", StringComparison.Ordinal)
                && ulong.Parse(Path.GetFileNameWithoutExtension(file), System.Globalization.CultureInfo.InvariantCulture) < logNumber)
            {
                fileSystem.DeleteFile(file);
            }
        }
        // Reproduce the durable namespace immediately before obsolete WAL collection.
        if (!fileSystem.FileExists(obsolete))
        {
            using IRandomAccessFile file = fileSystem.CreateFile(obsolete);
            file.Write(bytes, 0);
            file.FlushToDisk();
            fileSystem.SyncDirectory(path);
        }
        fileSystem.SyncDirectory(path);
        fileSystem.Crash();
        await using StratumDb recovered = await StratumDb.OpenAsync(path, SmallOptions() with { ReadOnly = true },
            fileSystem.CreateCrashSession(), ct: TestContext.Current.CancellationToken);
        WalCrashTests.AssertPrefix(recovered, 2, 2);
    }

    internal static StratumOptions SmallOptions(SyncMode mode = SyncMode.None) => Options(mode) with
    {
        MemTableBytes = 8 * 1024,
        TargetFileBytes = 4 * 1024,
        Level1Bytes = 8 * 1024,
        LevelSizeMultiplier = 2,
        L0CompactionTrigger = 2,
        DataBlockBytes = 512,
        Compression = BlockCompression.None,
        WriteSlowdown = TimeSpan.Zero,
    };

    internal static void AssertLiveTables(StratumDb database, IFileSystem fileSystem, string path)
    {
        // Call with a read-only session so collection cannot race the description.
        var comparer = new InternalKeyComparer(BytewiseKeyComparer.Instance);
        foreach (FileDescription description in database.DescribeCurrentVersion().Files)
        {
            string name = description.Number.ToString("D6", System.Globalization.CultureInfo.InvariantCulture) + ".sst";
            string filePath = Path.Combine(path, name);
            Assert.True(fileSystem.FileExists(filePath), $"Referenced table {name} is missing.");
            using IRandomAccessFile file = fileSystem.OpenFile(filePath);
            Assert.Equal(description.SizeBytes, file.Length);
            using var table = TableReader.Open(file, name, description.Number, comparer, new FixedPrefixExtractor(), null);
            using TableIterator iterator = table.CreateIterator(false);
            byte[]? previous = null;
            for (iterator.SeekToFirst(); iterator.IsValid; iterator.Next())
            {
                byte[] key = iterator.Key.ToArray();
                if (previous is not null) { Assert.True(comparer.Compare(previous, key) < 0, $"Unordered table {name}."); }
                previous = key;
                Assert.InRange(iterator.Trailer >> 8, description.SmallestSequence, description.LargestSequence);
            }

            Assert.NotNull(previous);
        }
    }

    internal static StratumOptions Options(SyncMode mode = SyncMode.None) => new()
    {
        SyncMode = mode,
        SyncInterval = TimeSpan.FromHours(1),
        PrefixExtractor = new FixedPrefixExtractor(),
    };

    internal static string MemoryPath(string label) => Path.Combine(Path.GetTempPath(), "stratum-" + label);

    internal static SortedDictionary<byte[], byte[]> NewModel() => new(ByteArrayComparer.Instance);

    internal static byte[]? Get(StratumDb database, byte[] key, ReadOptions? options = null)
    {
        var destination = new ArrayBufferWriter<byte>();
        return database.TryGet(key, destination, options) ? destination.WrittenSpan.ToArray() : null;
    }

    internal static void AssertState(StratumDb database, SortedDictionary<byte[], byte[]> model)
    {
        using Snapshot snapshot = database.AcquireSnapshot();
        var options = new ReadOptions { Snapshot = snapshot };
        using StratumIterator iterator = database.CreateIterator(options);
        iterator.SeekToFirst();
        foreach (KeyValuePair<byte[], byte[]> pair in model)
        {
            Assert.True(iterator.IsValid, "Iterator ended before the reference model.");
            Assert.Equal(pair.Key, iterator.Key.ToArray());
            Assert.Equal(pair.Value, iterator.Value.ToArray());
            Assert.Equal(pair.Value, Get(database, pair.Key, options));
            iterator.Next();
        }

        Assert.False(iterator.IsValid);
        iterator.SeekToLast();
        foreach (KeyValuePair<byte[], byte[]> pair in model.Reverse())
        {
            Assert.True(iterator.IsValid, "Reverse iterator ended before the reference model.");
            Assert.Equal(pair.Key, iterator.Key.ToArray());
            Assert.Equal(pair.Value, iterator.Value.ToArray());
            iterator.Prev();
        }

        Assert.False(iterator.IsValid);
    }

    internal static byte[] ReadAll(IFileSystem fileSystem, string path)
    {
        using IRandomAccessFile file = fileSystem.OpenFile(path);
        byte[] bytes = new byte[checked((int)file.Length)];
        int offset = 0;
        while (offset < bytes.Length)
        {
            int read = file.Read(bytes.AsSpan(offset), offset);
            Assert.True(read > 0);
            offset += read;
        }

        return bytes;
    }

    internal static string LastLog(IFileSystem fileSystem, string directory)
    {
        string[] files = fileSystem.ListFiles(directory);
        Array.Sort(files, StringComparer.Ordinal);
        for (int i = files.Length - 1; i >= 0; i--)
        {
            if (files[i].EndsWith(".log", StringComparison.Ordinal))
            {
                return Path.Combine(directory, files[i]);
            }
        }

        throw new InvalidOperationException("No WAL segment exists.");
    }

    internal static void AppendDamagedTail(IFileSystem fileSystem, string path)
    {
        using IRandomAccessFile file = fileSystem.OpenFile(path, writable: true);
        file.Write(new byte[] { 0x91, 0x62, 0x33 }, file.Length);
        file.FlushToDisk();
    }
}

internal sealed class ByteArrayComparer : IComparer<byte[]>
{
    internal static ByteArrayComparer Instance { get; } = new();

    public int Compare(byte[]? x, byte[]? y)
    {
        if (ReferenceEquals(x, y)) { return 0; }
        if (x is null) { return -1; }
        if (y is null) { return 1; }
        return x.AsSpan().SequenceCompareTo(y);
    }
}

internal sealed class FixedPrefixExtractor : IPrefixExtractor
{
    public string Name => "integration.FixedPrefix.1";
    public bool InDomain(ReadOnlySpan<byte> key) => !key.IsEmpty;
    public ReadOnlySpan<byte> ExtractPrefix(ReadOnlySpan<byte> key) => key[..1];

    public PrefixBounds GetBounds(ReadOnlySpan<byte> prefix)
    {
        if (prefix.Length != 1) { throw new ArgumentException("A one-byte prefix is required.", nameof(prefix)); }
        return new PrefixBounds(prefix.ToArray(), prefix[0] == byte.MaxValue ? (ReadOnlyMemory<byte>?)null : new byte[] { (byte)(prefix[0] + 1) });
    }
}
