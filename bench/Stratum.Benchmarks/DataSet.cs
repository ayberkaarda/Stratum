using System.Buffers.Binary;

namespace Stratum.Benchmarks;

/// <summary>A deterministic dataset of fixed-width keys, seeded random values and a shuffled access order.</summary>
public sealed class DataSet
{
    private static readonly byte[] KeyPrefix = "stratum:"u8.ToArray();

    private readonly byte[] _keys;
    private readonly byte[] _values;

    /// <summary>Initializes the dataset.</summary>
    /// <param name="count">The number of entries.</param>
    public DataSet(int count)
    {
        Count = count;
        _keys = new byte[checked(count * BenchmarkSettings.KeyBytes)];
        for (int i = 0; i < count; i++)
        {
            Span<byte> key = _keys.AsSpan(i * BenchmarkSettings.KeyBytes, BenchmarkSettings.KeyBytes);
            KeyPrefix.CopyTo(key);
            BinaryPrimitives.WriteUInt64BigEndian(key[8..], (ulong)i);
        }

        var random = new Random(BenchmarkSettings.Seed);
        _values = new byte[checked(count * BenchmarkSettings.ValueBytes)];
        random.NextBytes(_values);

        Shuffled = new int[count];
        for (int i = 0; i < count; i++)
        {
            Shuffled[i] = i;
        }

        for (int i = count - 1; i > 0; i--)
        {
            int j = random.Next(i + 1);
            (Shuffled[i], Shuffled[j]) = (Shuffled[j], Shuffled[i]);
        }
    }

    /// <summary>Gets the number of entries.</summary>
    public int Count { get; }

    /// <summary>Gets a seeded permutation of the entry indexes.</summary>
    public int[] Shuffled { get; }

    /// <summary>Gets the key of entry <paramref name="index"/>.</summary>
    /// <param name="index">The entry index.</param>
    /// <returns>The 16-byte key; keys sort by index.</returns>
    public ReadOnlyMemory<byte> Key(int index) =>
        _keys.AsMemory(index * BenchmarkSettings.KeyBytes, BenchmarkSettings.KeyBytes);

    /// <summary>Gets the value of entry <paramref name="index"/>.</summary>
    /// <param name="index">The entry index.</param>
    /// <returns>The 100-byte value.</returns>
    public ReadOnlyMemory<byte> Value(int index) =>
        _values.AsMemory(index * BenchmarkSettings.ValueBytes, BenchmarkSettings.ValueBytes);
}
