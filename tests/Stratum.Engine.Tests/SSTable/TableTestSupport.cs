using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using Stratum.Engine.IO;
using Stratum.Engine.Primitives;
using Stratum.Engine.Primitives.Comparers;
using Stratum.Engine.SSTable;

namespace Stratum.Engine.Tests.SSTable;

internal static class TableTestSupport
{
    internal const string FileName = "000007.sst";
    internal static readonly DateTimeOffset Time = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    internal static TableBuilderOptions Options(int target = 4096, BlockCompression compression = BlockCompression.None, int bits = 10, IPrefixExtractor? prefix = null) =>
        new(InternalKeyComparer.Bytewise, target, bits, prefix, 10, compression, 1, Time);
    internal static byte[] Key(string text, ulong sequence = 1, EntryType type = EntryType.Put)
    {
        byte[] user = Encoding.UTF8.GetBytes(text), key = new byte[user.Length + 8];
        InternalKey.Encode(key, user, sequence, type);
        return key;
    }

    internal static byte[] Build(IReadOnlyList<KeyValuePair<byte[], byte[]>> entries, TableBuilderOptions? options = null)
    {
        var fs = new InMemoryFileSystem();
        fs.CreateDirectory("table-tests");
        using IRandomAccessFile file = fs.CreateFile(Path.Combine("table-tests", FileName));
        using var builder = new TableBuilder(file, FileName, options ?? Options());
        foreach (KeyValuePair<byte[], byte[]> entry in entries)
        {
            builder.Add(entry.Key, entry.Value);
        }
        builder.Finish();
        byte[] bytes = new byte[(int)file.Length];
        Assert.Equal(bytes.Length, file.Read(bytes, 0));
        return bytes;
    }

    internal static IRandomAccessFile File(byte[] bytes)
    {
        var fs = new InMemoryFileSystem();
        fs.CreateDirectory("table-tests");
        IRandomAccessFile file = fs.CreateFile(Path.Combine("table-tests", FileName));
        file.Write(bytes, 0);
        return file;
    }

    internal static TableReader Open(byte[] bytes, Stratum.Engine.Cache.BlockCache? cache = null, IPrefixExtractor? prefix = null, InternalKeyComparer? comparer = null)
    {
        IRandomAccessFile file = File(bytes);
        try
        {
            return TableReader.Open(file, FileName, 7, comparer ?? InternalKeyComparer.Bytewise, prefix, cache);
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    internal static void AssertCorrupt(Action action, long? offset = null)
    {
        StratumCorruptionException error = Assert.Throws<StratumCorruptionException>(action);
        Assert.Equal(FileName, error.FileName);
        Assert.NotNull(error.Offset);
        if (offset.HasValue)
        {
            Assert.Equal(offset, error.Offset);
        }
    }

    internal static TableBlockHandle Handle(ReadOnlySpan<byte> bytes)
    {
        Assert.Equal(VarintStatus.Success, TableBlockHandle.TryDecode(bytes, out TableBlockHandle handle, out int length));
        Assert.Equal(bytes.Length, length);
        return handle;
    }

    internal static void RepairTrailer(byte[] bytes, TableBlockHandle handle)
    {
        BlockTrailer.Write(bytes.AsSpan((int)(handle.Offset + handle.Size), 5), bytes.AsSpan((int)handle.Offset, (int)handle.Size), BlockCompression.None);
    }

    internal static byte[] WrapEntries(ReadOnlySpan<byte> entries, params int[] restarts)
    {
        byte[] bytes = new byte[entries.Length + 4 * (restarts.Length + 1)];
        entries.CopyTo(bytes);
        for (int i = 0; i < restarts.Length; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(entries.Length + 4 * i), restarts[i]);
        }
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(bytes.Length - 4), restarts.Length);
        return bytes;
    }

    internal sealed class Prefix(string name = "fixed-three") : IPrefixExtractor
    {
        public string Name { get; } = name;
        public bool InDomain(ReadOnlySpan<byte> key) => key.Length >= 3;
        public ReadOnlySpan<byte> ExtractPrefix(ReadOnlySpan<byte> key) => key[..3];
        public PrefixBounds GetBounds(ReadOnlySpan<byte> prefix) => new(prefix.ToArray(), null);
    }

    internal sealed class UnchangedComparer(string name = "unchanged") : IKeyComparer
    {
        public string Name { get; } = name;
        public int Compare(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right) => left.SequenceCompareTo(right);
        public void FindShortestSeparator(ReadOnlySpan<byte> start, ReadOnlySpan<byte> limit, IBufferWriter<byte> destination) => destination.Write(start);
        public void FindShortSuccessor(ReadOnlySpan<byte> key, IBufferWriter<byte> destination) => destination.Write(key);
    }
}
