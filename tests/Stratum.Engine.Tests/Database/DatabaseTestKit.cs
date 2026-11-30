using System.Buffers;
using System.Text;
using Stratum.Engine.IO;
using Stratum.Engine.Primitives;
using Stratum.Engine.Version;
using Stratum.Engine.Wal;
using Stratum.Engine.Write;

namespace Stratum.Engine.Tests.Database;

/// <summary>Shared helpers for database-level tests on the in-memory file system.</summary>
internal static class DatabaseTestKit
{
    internal static CancellationToken Token => TestContext.Current.CancellationToken;

    internal static string NewPath() =>
        Path.Combine(Path.GetTempPath(), "stratum-unit-" + Guid.NewGuid().ToString("N"));

    internal static string LogPath(string directory, long number) =>
        Path.Combine(directory, DatabaseFileNames.Log(number));

    internal static ValueTask<StratumDb> OpenAsync(IFileSystem fileSystem, string path, StratumOptions? options = null) =>
        StratumDb.OpenAsync(path, options ?? new StratumOptions(), fileSystem, Token);

    internal static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    internal static string? Get(StratumDb db, string key)
    {
        var destination = new ArrayBufferWriter<byte>();
        return db.TryGet(Bytes(key), destination) ? Encoding.UTF8.GetString(destination.WrittenSpan) : null;
    }

    internal static ValueTask PutAsync(StratumDb db, string key, string value, SyncMode? mode = null) =>
        db.PutAsync(Bytes(key), Bytes(value), mode is null ? null : new WriteOptions { SyncMode = mode }, Token);

    internal static List<string> Keys(StratumDb db, ReadOptions? options = null)
    {
        using StratumIterator iterator = db.CreateIterator(options);
        var keys = new List<string>();
        for (iterator.SeekToFirst(); iterator.IsValid; iterator.Next())
        {
            keys.Add(Encoding.UTF8.GetString(iterator.Key));
        }

        return keys;
    }

    /// <summary>Builds a WAL record payload; a null value encodes a deletion.</summary>
    internal static byte[] Record(ulong firstSequence, params (string Key, string? Value)[] operations)
    {
        using var batch = new WriteBatch();
        foreach ((string key, string? value) in operations)
        {
            if (value is null)
            {
                batch.Delete(Bytes(key));
            }
            else
            {
                batch.Put(Bytes(key), Bytes(value));
            }
        }

        batch.GetShape(out int count, out int size);
        byte[] record = new byte[size];
        Assert.True(batch.TryCopyTo(record, out _, out _));
        WriteBatchFormat.WriteHeader(record, firstSequence, (uint)count);
        return record;
    }

    /// <summary>
    /// Writes a snapshot manifest and CURRENT whose LogNumber is <paramref name="logNumber"/>, so WAL segments written
    /// with <see cref="WriteLog(InMemoryFileSystem, string, long, byte[][])"/> form an existing database. File
    /// numbers up to <paramref name="highestNumber"/> stay free for those segments.
    /// </summary>
    internal static void SeedManifest(InMemoryFileSystem fileSystem, string directory, long logNumber,
        long highestNumber = 0)
    {
        fileSystem.CreateDirectory(directory);
        using var versions = VersionSet.CreateEmpty(fileSystem, directory, new StratumOptions());
        versions.MarkFileNumberUsed((ulong)Math.Max(logNumber, highestNumber));
        versions.ApplyRecovered(new VersionEdit { LogNumber = (ulong)logNumber });
        versions.WriteSnapshotManifest();
    }

    /// <summary>Gets the names of the recognized files of <paramref name="kind"/> in the directory.</summary>
    internal static List<string> FilesOfKind(IFileSystem fileSystem, string directory, DatabaseFileKind kind)
    {
        var names = new List<string>();
        foreach (string file in fileSystem.ListFiles(directory))
        {
            string name = Path.GetFileName(file);
            if (DatabaseFileNames.TryParse(name, out DatabaseFileKind parsed, out _) && parsed == kind)
            {
                names.Add(name);
            }
        }

        names.Sort(StringComparer.Ordinal);
        return names;
    }

    /// <summary>Writes a durable segment and returns the start offset of each record plus the final length.</summary>
    internal static long[] WriteLog(InMemoryFileSystem fileSystem, string directory, long number, params byte[][] records) =>
        WriteLog(fileSystem, directory, DatabaseFileNames.Log(number), records);

    /// <summary>Writes a durable segment under an explicit file name.</summary>
    internal static long[] WriteLog(InMemoryFileSystem fileSystem, string directory, string name, params byte[][] records)
    {
        fileSystem.CreateDirectory(directory);
        long[] offsets = new long[records.Length + 1];
        using IRandomAccessFile file = fileSystem.CreateFile(Path.Combine(directory, name));
        using (var writer = new LogWriter(file))
        {
            for (int index = 0; index < records.Length; index++)
            {
                offsets[index] = writer.Length;
                writer.AddRecord(records[index]);
            }

            offsets[records.Length] = writer.Length;
            writer.Sync();
        }

        fileSystem.SyncDirectory(directory);
        return offsets;
    }

    internal static byte[] ReadFile(IFileSystem fileSystem, string path)
    {
        using IRandomAccessFile file = fileSystem.OpenFile(path);
        byte[] bytes = new byte[file.Length];
        Assert.Equal(bytes.Length, file.Read(bytes, 0));
        return bytes;
    }

    internal static void Overwrite(IFileSystem fileSystem, string path, long offset, ReadOnlySpan<byte> bytes)
    {
        using IRandomAccessFile file = fileSystem.OpenFile(path, writable: true);
        file.Write(bytes, offset);
        file.FlushToDisk();
    }

    internal static void Truncate(IFileSystem fileSystem, string path, long length)
    {
        using IRandomAccessFile file = fileSystem.OpenFile(path, writable: true);
        file.SetLength(length);
        file.FlushToDisk();
    }

    internal static List<byte[]> ReadRecords(IFileSystem fileSystem, string path)
    {
        using IRandomAccessFile file = fileSystem.OpenFile(path);
        using var reader = new LogReader(file, Path.GetFileName(path));
        var records = new List<byte[]>();
        while (true)
        {
            LogReadResult result = reader.ReadRecord(out ReadOnlySpan<byte> record);
            if (result == LogReadResult.EndOfFile)
            {
                return records;
            }

            Assert.Equal(LogReadResult.Record, result);
            records.Add(record.ToArray());
        }
    }

    internal static List<(EntryType Type, string Key, string Value)> Entries(byte[] record)
    {
        var entries = new List<(EntryType, string, string)>();
        var reader = new WriteBatchReader(record);
        while (reader.TryReadNext(out EntryType type, out ReadOnlySpan<byte> key, out ReadOnlySpan<byte> value))
        {
            entries.Add((type, Encoding.UTF8.GetString(key), Encoding.UTF8.GetString(value)));
        }

        Assert.Equal(WriteBatchStatus.Valid, reader.Status);
        return entries;
    }

    internal static bool HasBoundary(InMemoryFileSystem fileSystem, FileSystemOperation operation, string path) =>
        Array.Exists(fileSystem.Boundaries, boundary => boundary.Operation == operation
            && boundary.Timing == FaultTiming.After && boundary.Path == path);

    internal static async Task WaitUntilAsync(Func<bool> condition, string description)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(20);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting until " + description + ".");
            await Task.Delay(5, Token);
        }
    }
}

/// <summary>
/// Owns a database whose file system crashed under it. The crash invalidated its handles, so closing it may fail only
/// with the final sync reporting the stale handle; the background tasks still stop and every resource is released.
/// </summary>
internal sealed class CrashedDatabase(StratumDb db) : IAsyncDisposable
{
    public async ValueTask DisposeAsync()
    {
        Exception? failure = await Record.ExceptionAsync(() => db.DisposeAsync().AsTask());
        Assert.True(failure is null || failure is StratumException
        {
            Code: StratumErrorCode.Io,
            InnerException: ObjectDisposedException,
        }, "Unexpected failure while closing a crashed database: " + failure);
    }
}

/// <summary>A pass-through file system whose writes (and optionally reads) can be held at a gate.</summary>
/// <param name="inner">The wrapped file system.</param>
/// <param name="gatedPath">Selects the gated files; null gates every file.</param>
/// <param name="gateReads">True to gate reads of the selected files instead of their writes.</param>
internal sealed class GatedFileSystem(InMemoryFileSystem inner, Func<string, bool>? gatedPath = null, bool gateReads = false)
    : IFileSystem, IDisposable
{
    private readonly ManualResetEventSlim _gate = new(true);
    private readonly SemaphoreSlim _blocked = new(0);

    internal InMemoryFileSystem Inner { get; } = inner;

    /// <summary>Makes every following gated operation wait until <see cref="Open"/>.</summary>
    internal void Close() => _gate.Reset();

    internal void Open() => _gate.Set();

    /// <summary>Waits until a gated operation is held at the closed gate.</summary>
    internal Task WaitForBlockedWriteAsync() => _blocked.WaitAsync(TestContext.Current.CancellationToken);

    public void Dispose()
    {
        _gate.Dispose();
        _blocked.Dispose();
    }

    public void CreateDirectory(string path) => Inner.CreateDirectory(path);
    public bool FileExists(string path) => Inner.FileExists(path);
    public IRandomAccessFile CreateFile(string path) => new GatedFile(this, path, Inner.CreateFile(path));
    public IRandomAccessFile OpenFile(string path, bool writable = false, bool inspection = false) =>
        new GatedFile(this, path, Inner.OpenFile(path, writable, inspection));
    public void RenameFile(string source, string destination, bool replace = false) =>
        Inner.RenameFile(source, destination, replace);
    public void DeleteFile(string path) => Inner.DeleteFile(path);
    public string[] ListFiles(string directory) => Inner.ListFiles(directory);
    public void SyncDirectory(string directory) => Inner.SyncDirectory(directory);
    public IDisposable AcquireLock(string directory, bool readOnly = false) => Inner.AcquireLock(directory, readOnly);

    private void Pass(string path, bool read)
    {
        if (read != gateReads || !(gatedPath?.Invoke(path) ?? true))
        {
            return;
        }

        if (!_gate.IsSet)
        {
            _blocked.Release();
            _gate.Wait();
        }
    }

    private sealed class GatedFile(GatedFileSystem owner, string path, IRandomAccessFile file) : IRandomAccessFile
    {
        public long Length => file.Length;

        public int Read(Span<byte> destination, long offset)
        {
            owner.Pass(path, read: true);
            return file.Read(destination, offset);
        }

        public void Write(ReadOnlySpan<byte> source, long offset)
        {
            owner.Pass(path, read: false);
            file.Write(source, offset);
        }

        public void SetLength(long length) => file.SetLength(length);
        public void FlushToDisk() => file.FlushToDisk();
        public void Dispose() => file.Dispose();
    }
}

/// <summary>A prefix extractor over the first two bytes of a key.</summary>
internal sealed class TwoBytePrefixExtractor : IPrefixExtractor
{
    public string Name => "test.two-byte";
    public bool InDomain(ReadOnlySpan<byte> key) => key.Length >= 2;
    public ReadOnlySpan<byte> ExtractPrefix(ReadOnlySpan<byte> key) => key[..2];

    public PrefixBounds GetBounds(ReadOnlySpan<byte> prefix)
    {
        byte[] upper = prefix.ToArray();
        for (int index = upper.Length - 1; index >= 0; index--)
        {
            if (upper[index] != byte.MaxValue)
            {
                upper[index]++;
                return new PrefixBounds(prefix.ToArray(), upper.AsMemory(0, index + 1));
            }
        }

        return new PrefixBounds(prefix.ToArray(), null);
    }
}
