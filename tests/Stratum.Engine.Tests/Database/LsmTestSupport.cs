using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using static Stratum.Engine.Tests.Database.DatabaseTestKit;

namespace Stratum.Engine.Tests.Database;

/// <summary>Options, models and observers for database tests that exercise rotation, flush and compaction.</summary>
internal static class LsmTestSupport
{
    /// <summary>Options with tiny MemTables, tables and level targets so every background path runs.</summary>
    internal static StratumOptions Small(IEngineEventListener? listener = null) => new()
    {
        MemTableBytes = 8 * 1024,
        TargetFileBytes = 4 * 1024,
        Level1Bytes = 16 * 1024,
        LevelSizeMultiplier = 2,
        L0CompactionTrigger = 2,
        L0SlowdownTrigger = 6,
        L0StopTrigger = 10,
        DataBlockBytes = 512,
        BlockCacheBytes = 64 * 1024,
        Compression = BlockCompression.None,
        SyncMode = SyncMode.None,
        WriteSlowdown = TimeSpan.Zero,
        EventListener = listener,
    };

    internal static string Key(int index) => "key-" + index.ToString("D5", CultureInfo.InvariantCulture);

    /// <summary>Applies a seeded workload of puts and deletes and mirrors it in <paramref name="model"/>.</summary>
    internal static async Task ApplyWorkloadAsync(StratumDb db, SortedDictionary<string, string> model, int seed,
        int operations, int keySpace)
    {
        var random = new Random(seed);
        for (int index = 0; index < operations; index++)
        {
            string key = Key(random.Next(keySpace));
            if (random.Next(5) == 0)
            {
                await db.DeleteAsync(Bytes(key), null, Token);
                model.Remove(key);
            }
            else
            {
                string value = key + "@" + seed.ToString(CultureInfo.InvariantCulture) + "/"
                    + index.ToString(CultureInfo.InvariantCulture) + new string('v', random.Next(0, 120));
                await PutAsync(db, key, value);
                model[key] = value;
            }
        }
    }

    /// <summary>Checks point reads and a forward and backward scan against the model.</summary>
    internal static void AssertMatches(StratumDb db, SortedDictionary<string, string> model, int keySpace,
        ReadOptions? options = null)
    {
        for (int index = 0; index < keySpace; index++)
        {
            string key = Key(index);
            var destination = new ArrayBufferWriter<byte>();
            bool found = db.TryGet(Bytes(key), destination, options);
            Assert.Equal(model.TryGetValue(key, out string? expected), found);
            if (found)
            {
                Assert.Equal(expected, Encoding.UTF8.GetString(destination.WrittenSpan));
            }
        }

        using StratumIterator iterator = db.CreateIterator(options);
        var forward = new List<KeyValuePair<string, string>>();
        for (iterator.SeekToFirst(); iterator.IsValid; iterator.Next())
        {
            forward.Add(new(Encoding.UTF8.GetString(iterator.Key), Encoding.UTF8.GetString(iterator.Value)));
        }

        Assert.Equal(model, forward);
        int remaining = model.Count;
        for (iterator.SeekToLast(); iterator.IsValid; iterator.Prev())
        {
            remaining--;
        }

        Assert.Equal(0, remaining);
    }

    /// <summary>Waits until no immutable MemTable is pending and no automatic compaction work is due.</summary>
    internal static Task WaitForQuiescenceAsync(StratumDb db) => WaitUntilAsync(() =>
    {
        EngineStats stats = db.GetStats();
        return stats.ImmutableCount == 0 && stats.L0FileCount < 2;
    }, "background work settles");
}

/// <summary>Records every delivered event.</summary>
internal sealed class RecordingListener : IEngineEventListener
{
    private readonly ConcurrentQueue<EngineEvent> _events = new();

    public EngineEvent[] Events => [.. _events];

    public void OnEvent(EngineEvent value) => _events.Enqueue(value);

    public EngineEvent[] OfKind(EngineEventKind kind) => Array.FindAll(Events, item => item.Kind == kind);
}

/// <summary>A bytewise comparer that persists a different identity.</summary>
internal sealed class RenamedComparer : IKeyComparer
{
    public string Name => "test.renamed-bytewise";

    public int Compare(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right) =>
        BytewiseKeyComparer.Instance.Compare(left, right);

    public void FindShortestSeparator(ReadOnlySpan<byte> start, ReadOnlySpan<byte> limit,
        IBufferWriter<byte> destination) => BytewiseKeyComparer.Instance.FindShortestSeparator(start, limit, destination);

    public void FindShortSuccessor(ReadOnlySpan<byte> key, IBufferWriter<byte> destination) =>
        BytewiseKeyComparer.Instance.FindShortSuccessor(key, destination);
}

/// <summary>A one-byte prefix extractor with its own identity.</summary>
internal sealed class OneBytePrefixExtractor : IPrefixExtractor
{
    public string Name => "test.one-byte";
    public bool InDomain(ReadOnlySpan<byte> key) => key.Length >= 1;
    public ReadOnlySpan<byte> ExtractPrefix(ReadOnlySpan<byte> key) => key[..1];

    public PrefixBounds GetBounds(ReadOnlySpan<byte> prefix) =>
        new TwoBytePrefixExtractor().GetBounds(prefix);
}
