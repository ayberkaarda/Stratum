using System.Text;
using Stratum.Engine.Cache;
using Stratum.Engine.Diagnostics;
using Stratum.Engine.IO;
using Stratum.Engine.MemTable;
using Stratum.Engine.Primitives;
using Stratum.Engine.Primitives.Comparers;
using Stratum.Engine.Read;
using Stratum.Engine.SSTable;
using Stratum.Engine.Version;

namespace Stratum.Engine.Tests.Read;

internal sealed class ReadFixture : IDisposable
{
    public InMemoryFileSystem FileSystem { get; } = new();
    public BlockCache Blocks { get; } = new(4 * 1024 * 1024, 1);
    public TableCache Tables { get; }
    public Lock MetadataLock { get; } = new();
    public SnapshotRegistry Registry { get; }
    public MemTableSegment Active { get; } = new(new SkipListMemTable(InternalKeyComparer.Bytewise, 1), 1000);
    public MemTableSegment Immutable { get; } = new(new SkipListMemTable(InternalKeyComparer.Bytewise, 2), 999);
    public List<FileMetadata>[] Levels { get; } = new List<FileMetadata>[LsmVersion.LevelCount];
    public IPrefixExtractor? Extractor { get; }

    public ReadFixture(IPrefixExtractor? extractor = null)
    {
        Extractor = extractor;
        FileSystem.CreateDirectory("db");
        Tables = new TableCache(FileSystem, "db", 100, InternalKeyComparer.Bytewise, extractor, Blocks);
        Registry = new SnapshotRegistry(MetadataLock);
        for (int level = 0; level < Levels.Length; level++)
        {
            Levels[level] = [];
        }
    }

    public FileMetadata Table(int level, ulong number, params Entry[] entries) => TableWithPrefixFilter(level, number, true, entries);

    public FileMetadata TableWithPrefixFilter(int level, ulong number, bool prefixFilter, params Entry[] entries)
    {
        Array.Sort(entries, static (left, right) => InternalKeyComparer.Bytewise.Compare(left.InternalKey, right.InternalKey));
        string name = DatabaseFileNames.Table((long)number);
        using IRandomAccessFile file = FileSystem.CreateFile(Path.Combine("db", name));
        var options = new TableBuilderOptions(InternalKeyComparer.Bytewise, 100, 10, Extractor,
            prefixFilter ? 32 : 0, BlockCompression.None, 1, DateTimeOffset.UnixEpoch);
        using var builder = new TableBuilder(file, name, options);
        foreach (Entry entry in entries)
        {
            builder.Add(entry.InternalKey, entry.Value);
        }

        TableBuildResult result = builder.Finish();
        var metadata = new FileMetadata(number, result.FileSize, result.SmallestKey, result.LargestKey,
            result.SmallestSequence, result.LargestSequence);
        Levels[level].Add(metadata);
        return metadata;
    }

    public ReadView View(ulong ceiling = 10000)
    {
        var levels = new IReadOnlyList<FileMetadata>[Levels.Length];
        for (int index = 0; index < levels.Length; index++)
        {
            levels[index] = Levels[index];
        }

        var version = new LsmVersion(1, InternalKeyComparer.Bytewise, levels, new byte[]?[LsmVersion.LevelCount]);
        var view = new ReadView(Active, [Immutable], version, ceiling);
        version.Release();
        return view;
    }

    public SnapshotRegistration Register(ulong sequence, bool isExplicit = false)
    {
        lock (MetadataLock)
        {
            return Registry.Register(sequence, isExplicit);
        }
    }

    public DbIterator Iterator(ReadView view, ulong sequence = 10000, ReadOptions? options = null,
        EngineMetrics? metrics = null, Action<long>? scan = null, Action<DbIterator>? released = null)
    {
        Assert.True(view.TryAcquire());
        return new DbIterator(view, sequence, Registry, Register(sequence), Tables,
            IteratorSettings.Create(options, new StratumOptions { PrefixExtractor = Extractor }), metrics, scan, released);
    }

    public DbSnapshot Snapshot(object owner, ulong sequence) => new(owner, Registry, Register(sequence, true), DateTimeOffset.UnixEpoch);

    public void Dispose()
    {
        Tables.Dispose();
        Blocks.Dispose();
    }

    internal sealed record Entry(string Key, ulong Sequence, string? Text)
    {
        public byte[] Value { get; } = Text is null ? [] : Encoding.UTF8.GetBytes(Text);
        public byte[] InternalKey { get; } = Encode(Key, Sequence, Text is null ? EntryType.Delete : EntryType.Put);

        private static byte[] Encode(string key, ulong sequence, EntryType type)
        {
            byte[] user = Encoding.UTF8.GetBytes(key);
            byte[] encoded = new byte[InternalKeyLength(user.Length)];
            Stratum.Engine.Primitives.InternalKey.Encode(encoded, user, sequence, type);
            return encoded;
        }

        private static int InternalKeyLength(int length) => Stratum.Engine.Primitives.InternalKey.GetEncodedLength(length);
    }

    internal sealed class FirstBytePrefix : IPrefixExtractor
    {
        public string Name => "first-byte";
        public bool InDomain(ReadOnlySpan<byte> key) => key.Length >= 2;
        public ReadOnlySpan<byte> ExtractPrefix(ReadOnlySpan<byte> key) => key[..1];
        public PrefixBounds GetBounds(ReadOnlySpan<byte> prefix) => new(prefix.ToArray(),
            prefix[0] == 255 ? (ReadOnlyMemory<byte>?)null : new byte[] { (byte)(prefix[0] + 1) });
    }
}
