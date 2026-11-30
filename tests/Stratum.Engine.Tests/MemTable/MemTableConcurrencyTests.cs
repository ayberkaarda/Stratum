using System.Buffers.Binary;
using System.Text;
using Stratum.Engine.MemTable;
using Stratum.Engine.Primitives.Comparers;
using Stratum.Engine.Tests.Primitives;

namespace Stratum.Engine.Tests.MemTable;

public sealed class MemTableConcurrencyTests
{
    private const int ReaderCount = 4;

    [Fact]
    public async Task Staged_readers_see_exactly_the_published_ceiling()
    {
        const int Seed = 4101;
        var script = new Script(Seed, operations: 3000, keyCount: 60);
        var table = new SkipListMemTable(InternalKeyComparer.Bytewise, Seed);
        long ceiling = 0;
        int written = 0;

        var stages = new List<(int Partial, int End)>();
        for (int end = 250; end <= script.Count; end += 250)
        {
            stages.Add((end - 125, end));
        }

        await StagedPublication.RunAsync(
            ReaderCount,
            stages,
            publishThrough: target =>
            {
                // Link a group, then publish its ceiling, exactly like the write path.
                table.Reserve(target - written, (target - written) * 32L);
                while (written < target)
                {
                    written++;
                    script.Apply(table, written);
                }

                Volatile.Write(ref ceiling, target);
            },
            observe: () =>
            {
                int seen = (int)Volatile.Read(ref ceiling);
                script.Verify(table, seen, $"seed {Seed}, ceiling {seen}");
                return seen;
            });

        script.Verify(table, script.Count, $"seed {Seed}, final");
    }

    [Fact]
    public async Task Free_running_readers_never_observe_torn_or_unordered_state()
    {
        const int Seed = 4102;
        var script = new Script(Seed, operations: 20_000, keyCount: 400);
        var table = new SkipListMemTable(InternalKeyComparer.Bytewise, Seed);
        long ceiling = 0;
        int done = 0;
        int[] observations = new int[ReaderCount];

        var readers = new Task[ReaderCount];
        for (int reader = 0; reader < readers.Length; reader++)
        {
            int id = reader;
            readers[reader] = Task.Factory.StartNew(
                () =>
                {
                    var random = new Random(Seed + id);
                    while (Volatile.Read(ref done) == 0)
                    {
                        int seen = (int)Volatile.Read(ref ceiling);
                        if (random.Next(8) == 0)
                        {
                            script.Verify(table, seen, $"seed {Seed}, reader {id}, ceiling {seen}");
                        }
                        else
                        {
                            script.VerifyGets(table, seen, random, 32, $"seed {Seed}, reader {id}, ceiling {seen}");
                        }

                        observations[id]++;
                    }
                },
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
        }

        var writerRandom = new Random(Seed);
        int position = 0;
        try
        {
            while (position < script.Count)
            {
                int group = Math.Min(writerRandom.Next(1, 9), script.Count - position);
                for (int i = 0; i < group; i++)
                {
                    position++;
                    script.Apply(table, position);
                }

                Volatile.Write(ref ceiling, position);
            }
        }
        finally
        {
            Volatile.Write(ref done, 1);
        }

        await Task.WhenAll(readers).WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
        script.Verify(table, script.Count, $"seed {Seed}, final");
        foreach (int count in observations)
        {
            Assert.True(count > 0);
        }
    }

    /// <summary>A deterministic write sequence: operation i has sequence i.</summary>
    private sealed class Script
    {
        private readonly byte[][] _keys;
        private readonly int[] _keyOf;
        private readonly bool[] _isDelete;
        private readonly List<int>[] _sequencesOfKey;
        private readonly int[] _visibleCount;

        public Script(int seed, int operations, int keyCount)
        {
            var random = new Random(seed);
            Count = operations;
            _keys = new byte[keyCount][];
            _sequencesOfKey = new List<int>[keyCount];
            for (int k = 0; k < keyCount; k++)
            {
                _keys[k] = Encoding.ASCII.GetBytes($"key{k:D4}");
                _sequencesOfKey[k] = [];
            }

            _keyOf = new int[operations + 1];
            _isDelete = new bool[operations + 1];
            _visibleCount = new int[operations + 1];
            bool[] live = new bool[keyCount];
            int liveCount = 0;
            for (int i = 1; i <= operations; i++)
            {
                int key = random.Next(keyCount);
                _keyOf[i] = key;
                _isDelete[i] = random.Next(5) == 0;
                _sequencesOfKey[key].Add(i);
                if (live[key] == _isDelete[i])
                {
                    live[key] = !_isDelete[i];
                    liveCount += _isDelete[i] ? -1 : 1;
                }

                _visibleCount[i] = liveCount;
            }
        }

        public int Count { get; }

        public void Apply(SkipListMemTable table, int sequence)
        {
            if (_isDelete[sequence])
            {
                table.Add((ulong)sequence, EntryType.Delete, _keys[_keyOf[sequence]], default);
                return;
            }

            Span<byte> value = stackalloc byte[sizeof(int)];
            BinaryPrimitives.WriteInt32LittleEndian(value, sequence);
            table.Add((ulong)sequence, EntryType.Put, _keys[_keyOf[sequence]], sequence % 7 == 0 ? default : value);
        }

        /// <summary>Checks lookups, a raw scan and a visible scan at the ceiling.</summary>
        public void Verify(SkipListMemTable table, int ceiling, string context)
        {
            for (int k = 0; k < _keys.Length; k++)
            {
                VerifyGet(table, k, ceiling, context);
            }

            // Raw scan: sorted, and every entry at or below the ceiling is linked.
            MemTableIterator cursor = table.CreateIterator();
            cursor.SeekToFirst();
            int atOrBelow = 0;
            byte[]? previousKey = null;
            ulong previousTrailer = 0;
            while (cursor.IsValid)
            {
                ulong trailer = cursor.Trailer;
                if (previousKey is not null
                    && InternalKeyComparer.Bytewise.Compare(previousKey, previousTrailer, cursor.UserKey, trailer) >= 0)
                {
                    throw new InvalidOperationException($"{context}: raw scan out of order.");
                }

                if ((trailer >> 8) <= (ulong)ceiling)
                {
                    atOrBelow++;
                }

                previousKey = cursor.UserKey.ToArray();
                previousTrailer = trailer;
                cursor.Next();
            }

            if (atOrBelow < ceiling)
            {
                throw new InvalidOperationException($"{context}: raw scan found {atOrBelow} entries at or below the ceiling.");
            }

            // Visible scan in both directions: exactly the expected keys with their newest visible versions.
            using var iterator = new MemTableDbIterator(table, (ulong)ceiling, null, null, null, null, null);
            int count = 0;
            for (iterator.SeekToFirst(); iterator.IsValid; iterator.Next())
            {
                VerifyVisible(iterator, ceiling, context);
                count++;
            }

            int reverse = 0;
            for (iterator.SeekToLast(); iterator.IsValid; iterator.Prev())
            {
                VerifyVisible(iterator, ceiling, context);
                reverse++;
            }

            if (count != _visibleCount[ceiling] || reverse != count)
            {
                throw new InvalidOperationException(
                    $"{context}: visible scans returned {count} and {reverse} keys instead of {_visibleCount[ceiling]}.");
            }
        }

        public void VerifyGets(SkipListMemTable table, int ceiling, Random random, int lookups, string context)
        {
            for (int i = 0; i < lookups; i++)
            {
                VerifyGet(table, random.Next(_keys.Length), ceiling, context);
            }
        }

        private void VerifyGet(SkipListMemTable table, int key, int ceiling, string context)
        {
            int newest = Newest(key, ceiling);
            MemTableLookupResult result = table.Get(_keys[key], (ulong)ceiling, out ReadOnlySpan<byte> value);
            MemTableLookupResult expected = newest == 0
                ? MemTableLookupResult.NotFound
                : _isDelete[newest] ? MemTableLookupResult.Deleted : MemTableLookupResult.Found;
            if (result != expected || (result == MemTableLookupResult.Found && !ValueMatches(value, newest)))
            {
                throw new InvalidOperationException(
                    $"{context}: Get(key{key:D4}) returned {result} instead of {expected} from sequence {newest}.");
            }
        }

        private void VerifyVisible(MemTableDbIterator iterator, int ceiling, string context)
        {
            ReadOnlySpan<byte> key = iterator.Key;
            int index = int.Parse(Encoding.ASCII.GetString(key[3..]), System.Globalization.CultureInfo.InvariantCulture);
            int newest = Newest(index, ceiling);
            if (newest == 0 || _isDelete[newest] || iterator.Sequence != (ulong)newest || !ValueMatches(iterator.Value, newest))
            {
                throw new InvalidOperationException(
                    $"{context}: iterator returned key{index:D4} at sequence {iterator.Sequence}, expected {newest}.");
            }
        }

        private int Newest(int key, int ceiling)
        {
            List<int> sequences = _sequencesOfKey[key];
            int index = sequences.BinarySearch(ceiling);
            if (index < 0)
            {
                index = ~index - 1;
            }

            return index < 0 ? 0 : sequences[index];
        }

        private static bool ValueMatches(ReadOnlySpan<byte> value, int sequence) =>
            sequence % 7 == 0
                ? value.IsEmpty
                : value.Length == sizeof(int) && BinaryPrimitives.ReadInt32LittleEndian(value) == sequence;
    }
}
