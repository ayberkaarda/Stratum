using System.Buffers;
using Stratum.Engine.IO;

namespace Stratum.Engine.IntegrationTests;

internal static class IntegrationSupport
{
    internal static StratumOptions Options(SyncMode mode = SyncMode.None) => new()
    {
        SyncMode = mode,
        SyncInterval = TimeSpan.FromHours(1),
        PrefixExtractor = new FixedPrefixExtractor(),
    };

    internal static string MemoryPath(string label) => Path.Combine(Path.GetTempPath(), "stratum-" + label);

    internal static SortedDictionary<byte[], byte[]> NewModel() => new(ByteArrayComparer.Instance);

    internal static byte[]? Get(StratumDb database, byte[] key)
    {
        var destination = new ArrayBufferWriter<byte>();
        return database.TryGet(key, destination) ? destination.WrittenSpan.ToArray() : null;
    }

    internal static void AssertState(StratumDb database, SortedDictionary<byte[], byte[]> model)
    {
        using StratumIterator iterator = database.CreateIterator();
        iterator.SeekToFirst();
        foreach (KeyValuePair<byte[], byte[]> pair in model)
        {
            Assert.True(iterator.IsValid, "Iterator ended before the reference model.");
            Assert.Equal(pair.Key, iterator.Key.ToArray());
            Assert.Equal(pair.Value, iterator.Value.ToArray());
            Assert.Equal(pair.Value, Get(database, pair.Key));
            iterator.Next();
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
