using System.Buffers;
using System.Buffers.Binary;
using Stratum.Engine.Primitives;
using Stratum.Engine.Primitives.Comparers;

namespace Stratum.Engine.SSTable;

internal static class IndexKeys
{
    public static void WriteSeparator(InternalKeyComparer comparer, ReadOnlySpan<byte> lastKey, ReadOnlySpan<byte> nextFirstKey, ArrayBufferWriter<byte> destination)
    {
        ReadOnlySpan<byte> user = InternalKey.ExtractUserKey(lastKey);
        ReadOnlySpan<byte> next = InternalKey.ExtractUserKey(nextFirstKey);
        if (comparer.UserComparer.Compare(user, next) == 0)
        {
            destination.Write(lastKey);
            return;
        }
        var scratch = new ArrayBufferWriter<byte>();
        comparer.UserComparer.FindShortestSeparator(user, next, scratch);
        Write(comparer, lastKey, scratch.WrittenSpan, destination);
    }

    public static void WriteSuccessor(InternalKeyComparer comparer, ReadOnlySpan<byte> lastKey, ArrayBufferWriter<byte> destination)
    {
        var scratch = new ArrayBufferWriter<byte>();
        comparer.UserComparer.FindShortSuccessor(InternalKey.ExtractUserKey(lastKey), scratch);
        Write(comparer, lastKey, scratch.WrittenSpan, destination);
    }

    private static void Write(InternalKeyComparer comparer, ReadOnlySpan<byte> key, ReadOnlySpan<byte> shortened, ArrayBufferWriter<byte> destination)
    {
        ReadOnlySpan<byte> user = InternalKey.ExtractUserKey(key);
        if (shortened.Length < user.Length && comparer.UserComparer.Compare(user, shortened) < 0)
        {
            InternalKey.Write(destination, shortened, InternalKey.MaxSequenceTrailer);
        }
        else
        {
            destination.Write(key);
        }
    }
}

internal enum BlockTrailerStatus
{
    Valid, UnknownCompression, ChecksumMismatch
}

internal static class BlockTrailer
{
    public static void Write(Span<byte> destination, ReadOnlySpan<byte> stored, BlockCompression compression)
    {
        if (destination.Length < TableFormat.BlockTrailerSize)
        {
            throw new ArgumentException("Trailer destination is too short.", nameof(destination));
        }
        if ((byte)compression > 2)
        {
            throw new ArgumentOutOfRangeException(nameof(compression));
        }
        destination[0] = (byte)compression;
        BinaryPrimitives.WriteUInt32LittleEndian(destination[1..], Checksum.Compute(stored, (byte)compression));
    }

    public static BlockTrailerStatus Verify(ReadOnlySpan<byte> stored, ReadOnlySpan<byte> trailer, out BlockCompression compression)
    {
        compression = trailer.Length == 0 ? BlockCompression.None : (BlockCompression)trailer[0];
        if ((byte)compression > 2)
        {
            return BlockTrailerStatus.UnknownCompression;
        }
        return trailer.Length == 5 && BinaryPrimitives.ReadUInt32LittleEndian(trailer[1..]) == Checksum.Compute(stored, (byte)compression) ? BlockTrailerStatus.Valid : BlockTrailerStatus.ChecksumMismatch;
    }
}

internal readonly record struct TableFooter(TableBlockHandle Metaindex, TableBlockHandle Index)
{
    public void Encode(Span<byte> destination)
    {
        if (destination.Length != TableFormat.FooterSize)
        {
            throw new ArgumentException("Footer must be exactly 52 bytes.", nameof(destination));
        }
        destination.Clear();
        int offset = Metaindex.Encode(destination);
        Index.Encode(destination[offset..]);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[40..], TableFormat.FormatVersion);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[44..], TableFormat.Magic);
    }

    public static TableFooter Decode(ReadOnlySpan<byte> footer, long fileLength, string fileName)
    {
        if (fileLength < 52 || footer.Length != 52)
        {
            throw new StratumCorruptionException("Table footer is truncated.", fileName, 0);
        }
        long start = fileLength - 52;
        if (BinaryPrimitives.ReadUInt64LittleEndian(footer[44..]) != TableFormat.Magic)
        {
            throw new StratumCorruptionException("Not a Stratum table: invalid magic.", fileName, start + 44);
        }
        if (BinaryPrimitives.ReadUInt32LittleEndian(footer[40..]) != TableFormat.FormatVersion)
        {
            throw new StratumCorruptionException("Unsupported table format version.", fileName, start + 40);
        }
        int offset = 0;
        var meta = TableBlockHandle.Decode(footer[..40], ref offset, fileName, start);
        int indexOffset = offset;
        var index = TableBlockHandle.Decode(footer[..40], ref offset, fileName, start);
        for (int i = offset; i < 40; i++)
        {
            if (footer[i] != 0)
            {
                throw new StratumCorruptionException("Nonzero footer padding.", fileName, start + i);
            }
        }
        if (!meta.IsWithin(start))
        {
            throw new StratumCorruptionException("Metaindex handle is outside the table.", fileName, start);
        }
        if (!index.IsWithin(start))
        {
            throw new StratumCorruptionException("Index handle is outside the table.", fileName, start + indexOffset);
        }
        return new(meta, index);
    }
}
