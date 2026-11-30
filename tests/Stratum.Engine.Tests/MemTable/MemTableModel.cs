using Stratum.Engine.MemTable;
using Stratum.Engine.Primitives;
using Stratum.Engine.Primitives.Comparers;

namespace Stratum.Engine.Tests.MemTable;

/// <summary>Orders byte arrays bytewise, matching <see cref="BytewiseKeyComparer"/>.</summary>
internal sealed class ByteArrayComparer : IComparer<byte[]>
{
    public static ByteArrayComparer Instance { get; } = new();

    public int Compare(byte[]? x, byte[]? y) => BytewiseKeyComparer.Instance.Compare(x, y);
}

/// <summary>One entry of the reference model.</summary>
internal sealed record ModelEntry(ulong Sequence, EntryType Type, byte[] Key, byte[] Value)
{
    public ulong Trailer => InternalKey.PackTrailer(Sequence, Type);
}

/// <summary>A visible user key of the reference model.</summary>
internal sealed record VisibleEntry(byte[] Key, byte[] Value, ulong Sequence);

/// <summary>
/// A slow, obviously correct model of a MemTable: every inserted entry in a list, answers computed by scanning.
/// </summary>
internal sealed class MemTableModel
{
    private readonly List<ModelEntry> _entries = [];

    public IReadOnlyList<ModelEntry> Entries => _entries;

    public void Add(ModelEntry entry) => _entries.Add(entry);

    /// <summary>Adds the entry to both the model and the table.</summary>
    public void Apply(SkipListMemTable table, ModelEntry entry)
    {
        table.Add(entry.Sequence, entry.Type, entry.Key, entry.Value);
        _entries.Add(entry);
    }

    /// <summary>Gets every entry in internal key order.</summary>
    public List<ModelEntry> SortedEntries()
    {
        var sorted = new List<ModelEntry>(_entries);
        sorted.Sort(CompareInternal);
        return sorted;
    }

    public static int CompareInternal(ModelEntry left, ModelEntry right) =>
        InternalKeyComparer.Bytewise.Compare(left.Key, left.Trailer, right.Key, right.Trailer);

    /// <summary>Gets the newest version of a key at or below a sequence, or null.</summary>
    public ModelEntry? Newest(byte[] key, ulong snapshot)
    {
        ModelEntry? best = null;
        foreach (ModelEntry entry in _entries)
        {
            if (entry.Sequence <= snapshot
                && entry.Key.AsSpan().SequenceEqual(key)
                && (best is null || entry.Trailer > best.Trailer))
            {
                best = entry;
            }
        }

        return best;
    }

    /// <summary>Gets the user keys visible at a sequence, filtered by bounds and prefix, in ascending order.</summary>
    public List<VisibleEntry> Visible(
        ulong snapshot,
        byte[]? lower,
        byte[]? upper,
        IPrefixExtractor? extractor,
        byte[]? prefix)
    {
        var newest = new SortedDictionary<byte[], ModelEntry>(ByteArrayComparer.Instance);
        foreach (ModelEntry entry in _entries)
        {
            if (entry.Sequence > snapshot)
            {
                continue;
            }

            if (!newest.TryGetValue(entry.Key, out ModelEntry? current) || entry.Trailer > current.Trailer)
            {
                newest[entry.Key] = entry;
            }
        }

        var result = new List<VisibleEntry>();
        foreach ((byte[] key, ModelEntry entry) in newest)
        {
            if (entry.Type == EntryType.Delete)
            {
                continue;
            }

            if (lower is not null && ByteArrayComparer.Instance.Compare(key, lower) < 0)
            {
                continue;
            }

            if (upper is not null && ByteArrayComparer.Instance.Compare(key, upper) >= 0)
            {
                continue;
            }

            if (extractor is not null
                && !(extractor.InDomain(key) && extractor.ExtractPrefix(key).SequenceEqual(prefix)))
            {
                continue;
            }

            result.Add(new VisibleEntry(key, entry.Value, entry.Sequence));
        }

        return result;
    }
}

/// <summary>A fixed-length test extractor: the first byte of keys of at least two bytes.</summary>
internal sealed class FirstBytePrefixExtractor : IPrefixExtractor
{
    public static FirstBytePrefixExtractor Instance { get; } = new();

    public string Name => "test.first-byte";

    public bool InDomain(ReadOnlySpan<byte> key) => key.Length >= 2;

    public ReadOnlySpan<byte> ExtractPrefix(ReadOnlySpan<byte> key) => key[..1];

    public PrefixBounds GetBounds(ReadOnlySpan<byte> prefix) =>
        prefix[0] == byte.MaxValue
            ? new PrefixBounds(prefix.ToArray(), null)
            : new PrefixBounds(prefix.ToArray(), new byte[] { (byte)(prefix[0] + 1) });
}

/// <summary>Random data for MemTable tests.</summary>
internal static class MemTableData
{
    /// <summary>A key of 1 to 3 bytes over a small alphabet, so that keys repeat and share prefixes.</summary>
    public static byte[] SmallKey(Random random)
    {
        byte[] key = new byte[random.Next(1, 4)];
        for (int i = 0; i < key.Length; i++)
        {
            key[i] = (byte)('a' + random.Next(5));
        }

        return key;
    }

    /// <summary>A value of 0 to 16 bytes.</summary>
    public static byte[] SmallValue(Random random)
    {
        byte[] value = new byte[random.Next(17)];
        random.NextBytes(value);
        return value;
    }

    /// <summary>Builds a table and its model from random puts, deletes, empty values and repeated keys.</summary>
    public static (SkipListMemTable Table, MemTableModel Model) Build(Random random, int count)
    {
        var table = new SkipListMemTable(InternalKeyComparer.Bytewise, (uint)random.Next());
        var model = new MemTableModel();
        for (int i = 1; i <= count; i++)
        {
            byte[] key = SmallKey(random);
            int roll = random.Next(10);
            EntryType type = roll < 3 ? EntryType.Delete : EntryType.Put;
            byte[] value = type == EntryType.Delete ? [] : roll == 3 ? [] : SmallValue(random);
            model.Apply(table, new ModelEntry((ulong)i, type, key, value));
        }

        return (table, model);
    }

    public static string Text(ReadOnlySpan<byte> bytes) => Convert.ToHexString(bytes);
}
