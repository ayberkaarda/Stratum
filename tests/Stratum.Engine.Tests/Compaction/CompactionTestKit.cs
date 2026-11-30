using System.Text;
using Stratum.Engine.Cache;
using Stratum.Engine.Compaction;
using Stratum.Engine.Diagnostics;
using Stratum.Engine.IO;
using Stratum.Engine.MemTable;
using Stratum.Engine.Primitives;
using Stratum.Engine.Primitives.Comparers;
using Stratum.Engine.Read;
using Stratum.Engine.SSTable;
using Stratum.Engine.Version;

namespace Stratum.Engine.Tests.Compaction;

/// <summary>One internal entry: user key, sequence, type and value.</summary>
internal readonly record struct Entry(string Key, ulong Sequence, EntryType Type, string Value = "")
{
    public static Entry Put(string key, ulong sequence, string value) => new(key, sequence, EntryType.Put, value);

    public static Entry Delete(string key, ulong sequence) => new(key, sequence, EntryType.Delete);

    public override string ToString() => $"{Key}@{Sequence}:{(Type == EntryType.Put ? Value : "<del>")}";
}

/// <summary>A database directory on an in-memory file system with helpers for tables, MemTables and workers.</summary>
internal sealed class CompactionTestKit : IDisposable
{
    public static readonly DateTimeOffset Time = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public CompactionTestKit(StratumOptions? options = null)
    {
        Options = options ?? new StratumOptions
        {
            Compression = BlockCompression.None,
            DataBlockBytes = 256,
            TargetFileBytes = 64 * 1024,
            Level1Bytes = 1024 * 1024,
        };
        Directory = Path.Combine(Path.GetTempPath(), "stratum-compaction-" + Guid.NewGuid().ToString("N"));
        FileSystem.CreateDirectory(Directory);
        TableCache = new TableCache(FileSystem, Directory, 16, Comparer, null, null);
    }

    public InMemoryFileSystem FileSystem { get; } = new();

    public string Directory { get; }

    public StratumOptions Options { get; }

    public InternalKeyComparer Comparer { get; } = InternalKeyComparer.Bytewise;

    public TableCache TableCache { get; }

    public RecordingEventSink Events { get; } = new();

    public List<Exception> Failures { get; } = [];

    public ulong RetentionBoundary { get; set; } = InternalKey.MaxSequence;

    public static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    public static string Text(ReadOnlySpan<byte> bytes) => Encoding.UTF8.GetString(bytes);

    public static SkipListMemTable MemTable(params Entry[] entries)
    {
        var table = new SkipListMemTable(InternalKeyComparer.Bytewise, 7);
        foreach (Entry entry in entries)
        {
            table.Add(entry.Sequence, entry.Type, Bytes(entry.Key), Bytes(entry.Value));
        }

        return table;
    }

    public static MemTableSegment Segment(ulong walNumber, params Entry[] entries) => new(MemTable(entries), walNumber);

    public string PathOf(ulong number) => Path.Combine(Directory, DatabaseFileNames.Table((long)number));

    /// <summary>Builds a durable table from entries given in any order.</summary>
    public FileMetadata BuildTable(ulong number, IEnumerable<Entry> entries, StratumOptions? options = null)
    {
        var sorted = new List<Entry>(entries);
        sorted.Sort(CompareEntries);
        string name = DatabaseFileNames.Table((long)number);
        TableBuildResult result;
        using (IRandomAccessFile file = FileSystem.CreateFile(Path.Combine(Directory, name)))
        using (var builder = new TableBuilder(file, name, TableBuilderOptions.From(options ?? Options, Time)))
        {
            foreach (Entry entry in sorted)
            {
                builder.Add(InternalKeyOf(entry), Bytes(entry.Value));
            }

            result = builder.Finish();
        }

        FileSystem.SyncDirectory(Directory);
        return new FileMetadata(number, result.FileSize, result.SmallestKey, result.LargestKey, result.SmallestSequence,
            result.LargestSequence);
    }

    public static byte[] InternalKeyOf(Entry entry)
    {
        byte[] user = Bytes(entry.Key);
        byte[] key = new byte[user.Length + InternalKey.TrailerSize];
        InternalKey.Encode(key, user, entry.Sequence, entry.Type);
        return key;
    }

    public static int CompareEntries(Entry left, Entry right)
    {
        int order = string.CompareOrdinal(left.Key, right.Key);
        return order != 0 ? order : right.Sequence.CompareTo(left.Sequence);
    }

    /// <summary>Reads every entry of a table file in internal order.</summary>
    public List<Entry> ReadTable(ulong number, TableCache? tables = null)
    {
        var entries = new List<Entry>();
        using var cursor = new TableInternalIterator((tables ?? TableCache).Borrow(number), fillCache: false);
        for (cursor.SeekToFirst(); cursor.IsValid; cursor.Next())
        {
            entries.Add(new Entry(Text(cursor.UserKey), InternalKey.GetSequence(cursor.Trailer),
                InternalKey.GetEntryType(cursor.Trailer), Text(cursor.Value)));
        }

        return entries;
    }

    /// <summary>Reads every entry of a level in level order.</summary>
    public List<Entry> ReadLevel(LsmVersion version, int level)
    {
        var entries = new List<Entry>();
        foreach (FileMetadata file in version.GetFiles(level))
        {
            entries.AddRange(ReadTable(file.Number));
        }

        return entries;
    }

    public BackgroundJobContext Context(IVersionCoordinator versions, EngineMetrics? metrics = null,
        IFileSystem? fileSystem = null, TimeProvider? timeProvider = null, StratumOptions? options = null,
        Func<ulong>? oldestRetainedSequence = null) =>
        new(fileSystem ?? FileSystem, Directory, options ?? Options, Comparer, versions, TableCache, Events, metrics,
            oldestRetainedSequence ?? (() => RetentionBoundary), error =>
            {
                lock (Failures)
                {
                    Failures.Add(error);
                }
            }, timeProvider ?? TimeProvider.System);

    public void Dispose() => TableCache.Dispose();
}

/// <summary>One published event.</summary>
internal sealed record RecordedEvent(EngineEventKind Kind, JobEventData? Job, ErrorEventData? Error);

/// <summary>An event sink that records every event and lets tests wait for one.</summary>
internal sealed class RecordingEventSink : IEngineEventSink
{
    private readonly List<RecordedEvent> _events = [];
    private readonly ChangeSignal _signal = new();

    public Action<RecordedEvent>? OnPublish { get; set; }

    public RecordedEvent[] Events
    {
        get
        {
            lock (_events)
            {
                return [.. _events];
            }
        }
    }

    public void Publish(EngineEventKind kind, JobEventData? job = null, StallEventData? stall = null,
        WalRollEventData? walRoll = null, ErrorEventData? error = null)
    {
        Assert.Null(stall);
        Assert.Null(walRoll);
        var recorded = new RecordedEvent(kind, job, error);
        lock (_events)
        {
            _events.Add(recorded);
        }

        OnPublish?.Invoke(recorded);
        _signal.Pulse();
    }

    public RecordedEvent[] Of(EngineEventKind kind) => Array.FindAll(Events, e => e.Kind == kind);

    public async Task<RecordedEvent> WaitAsync(Func<RecordedEvent, bool> predicate, int count = 1)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (true)
        {
            Task next = _signal.Next;
            RecordedEvent[] matches = Array.FindAll(Events, e => predicate(e));
            if (matches.Length >= count)
            {
                return matches[count - 1];
            }

            await next.WaitAsync(timeout.Token);
        }
    }

    public Task<RecordedEvent> WaitAsync(EngineEventKind kind, int count = 1) => WaitAsync(e => e.Kind == kind, count);
}

/// <summary>A file system decorator that runs a callback before selected operations.</summary>
internal sealed class HookFileSystem(IFileSystem inner) : IFileSystem
{
    public Action<FileSystemOperation, string>? Before { get; set; }

    public void CreateDirectory(string path) => inner.CreateDirectory(path);

    public bool FileExists(string path) => inner.FileExists(path);

    public IRandomAccessFile CreateFile(string path)
    {
        Before?.Invoke(FileSystemOperation.Create, path);
        return new HookFile(this, path, inner.CreateFile(path));
    }

    public IRandomAccessFile OpenFile(string path, bool writable = false, bool inspection = false) =>
        inner.OpenFile(path, writable, inspection);

    public void RenameFile(string source, string destination, bool replace = false) =>
        inner.RenameFile(source, destination, replace);

    public void DeleteFile(string path) => inner.DeleteFile(path);

    public string[] ListFiles(string directory) => inner.ListFiles(directory);

    public void SyncDirectory(string directory)
    {
        Before?.Invoke(FileSystemOperation.SyncDirectory, directory);
        inner.SyncDirectory(directory);
    }

    public IDisposable AcquireLock(string directory, bool readOnly = false) => inner.AcquireLock(directory, readOnly);

    private sealed class HookFile(HookFileSystem owner, string path, IRandomAccessFile file) : IRandomAccessFile
    {
        public long Length => file.Length;

        public int Read(Span<byte> destination, long offset) => file.Read(destination, offset);

        public void Write(ReadOnlySpan<byte> source, long offset)
        {
            owner.Before?.Invoke(FileSystemOperation.Write, path);
            file.Write(source, offset);
        }

        public void SetLength(long length) => file.SetLength(length);

        public void FlushToDisk()
        {
            owner.Before?.Invoke(FileSystemOperation.Flush, path);
            file.FlushToDisk();
        }

        public void Dispose() => file.Dispose();
    }
}

/// <summary>A clock whose timestamp advances by one second on every read.</summary>
internal sealed class SteppingTimeProvider : TimeProvider
{
    private long _ticks;

    public override long TimestampFrequency => 1;

    public override long GetTimestamp() => Interlocked.Increment(ref _ticks);

    public override DateTimeOffset GetUtcNow() => CompactionTestKit.Time;
}

/// <summary>A metrics source whose gauges are all zero.</summary>
internal sealed class ZeroMetricsSource : IEngineMetricsSource
{
    public long CacheRequests => 0;

    public long CacheHits => 0;

    public long CacheResidentBytes => 0;

    public long CachePinnedBytes => 0;

    public long TableCacheEntries => 0;

    public long TableCacheMetadataBytes => 0;

    public long L0FileCount => 0;

    public long CompactionPendingBytes => 0;

    public long LiveTableBytes => 0;

    public long MemTableBytes => 0;

    public long ImmutableMemTableCount => 0;

    public long WriteQueueRequests => 0;

    public long WriteQueueBytes => 0;

    public long SnapshotCount => 0;

    public long PinnedVersionCount => 0;

    public bool TryGetLogicalBytesEstimate(out long bytes)
    {
        bytes = 0;
        return false;
    }

    public static double Sample(EngineMetrics metrics, string name)
    {
        foreach (MetricSample sample in metrics.Sample())
        {
            if (sample.Name == name)
            {
                return sample.Value;
            }
        }

        throw new KeyNotFoundException(name);
    }
}
