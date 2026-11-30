using System.Buffers;
using System.Text;
using Stratum.Engine.MemTable;
using Stratum.Engine.Read;

namespace Stratum.Engine.Tests.Read;

public sealed class ReadModelTests
{
    [Fact]
    public void SeededSnapshotReadsAndEveryMovementMatchReferenceCopies()
    {
        const int Seed = 470041;
        TestContext.Current.TestOutputHelper!.WriteLine($"Seed: {Seed}");
        var random = new Random(Seed);
        using var fixture = new ReadFixture();
        var sources = new List<ReadFixture.Entry>[6];
        var reference = new SortedDictionary<string, ReadFixture.Entry>(StringComparer.Ordinal);
        var snapshots = new List<(ulong Sequence, SortedDictionary<string, ReadFixture.Entry> Reference)>();
        for (int source = 0; source < sources.Length; source++)
        {
            sources[source] = [];
            for (int operation = 0; operation < 60; operation++)
            {
                ulong sequence = (ulong)(source * 60 + operation + 1);
                string key = $"k{random.Next(40):D2}";
                string? value = random.Next(4) == 0 ? null : $"v{sequence}";
                var entry = new ReadFixture.Entry(key, sequence, value);
                sources[source].Add(entry);
                if (value is null)
                {
                    reference.Remove(key);
                }
                else
                {
                    reference[key] = entry;
                }

                if (sequence % 30 == 0)
                {
                    snapshots.Add((sequence, new SortedDictionary<string, ReadFixture.Entry>(reference, StringComparer.Ordinal)));
                }
            }
        }

        for (int source = 0; source < 2; source++)
        {
            for (int partition = 0; partition < 4; partition++)
            {
                int lower = partition * 10;
                ReadFixture.Entry[] entries = sources[source].Where(e => ((e.Key[1] - '0') * 10 + e.Key[2] - '0') >= lower
                    && ((e.Key[1] - '0') * 10 + e.Key[2] - '0') < lower + 10).ToArray();
                fixture.Table(3 - source, (ulong)(10 + source * 4 + partition), entries);
            }
        }
        fixture.Table(0, 3, sources[2].ToArray());
        fixture.Table(0, 4, sources[3].ToArray());
        for (int source = 4; source < 6; source++)
        {
            SkipListMemTable table = source == 4 ? fixture.Immutable.Table : fixture.Active.Table;
            foreach (ReadFixture.Entry entry in sources[source])
            {
                table.Add(entry.Sequence, entry.Text is null ? EntryType.Delete : EntryType.Put,
                    Encoding.UTF8.GetBytes(entry.Key), entry.Value);
            }
        }

        ReadView view = fixture.View(360);
        try
        {
            var reader = new PointReader(fixture.Tables, null);
            var destination = new ArrayBufferWriter<byte>();
            foreach ((ulong sequence, SortedDictionary<string, ReadFixture.Entry> expected) in snapshots)
            {
                object owner = new();
                using DbSnapshot snapshot = fixture.Snapshot(owner, sequence);
                using DbIterator iterator = fixture.Iterator(view, DbSnapshot.Resolve(snapshot, owner));
                snapshot.Dispose();
                ReadFixture.Entry[] entries = [.. expected.Values];
                for (int key = 0; key < 40; key++)
                {
                    string user = $"k{key:D2}";
                    destination.Clear();
                    bool found = reader.TryGet(view, sequence, Encoding.UTF8.GetBytes(user), destination, true);
                    Assert.Equal(expected.ContainsKey(user), found);
                    if (found)
                    {
                        Assert.Equal(expected[user].Value, destination.WrittenSpan.ToArray());
                    }
                }

                int position = -1;
                for (int move = 0; move < 500; move++)
                {
                    string target = $"k{random.Next(43):D2}";
                    switch (random.Next(6))
                    {
                        case 0:
                            iterator.SeekToFirst();
                            position = entries.Length == 0 ? -1 : 0;
                            break;
                        case 1:
                            iterator.SeekToLast();
                            position = entries.Length - 1;
                            break;
                        case 2:
                            iterator.Seek(Encoding.UTF8.GetBytes(target));
                            position = Array.FindIndex(entries, e => string.CompareOrdinal(e.Key, target) >= 0);
                            break;
                        case 3:
                            iterator.SeekForPrev(Encoding.UTF8.GetBytes(target));
                            position = Array.FindLastIndex(entries, e => string.CompareOrdinal(e.Key, target) <= 0);
                            break;
                        case 4:
                            iterator.Next();
                            if (position >= 0 && ++position >= entries.Length)
                            {
                                position = -1;
                            }

                            break;
                        case 5:
                            iterator.Prev();
                            if (position >= 0)
                            {
                                position--;
                            }

                            break;
                    }

                    Assert.True(iterator.IsValid == (position >= 0), $"Seed {Seed}, snapshot {sequence}, move {move}");
                    if (position >= 0)
                    {
                        Assert.Equal(entries[position].Key, Encoding.UTF8.GetString(iterator.Key));
                        Assert.Equal(entries[position].Value, iterator.Value.ToArray());
                        Assert.Equal(entries[position].Sequence, iterator.Sequence);
                    }
                }
            }
        }
        finally
        {
            view.Release();
        }
    }
}
