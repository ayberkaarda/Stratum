using Stratum.Engine.IO;
using Stratum.Engine.Primitives.Comparers;
using Stratum.Engine.SSTable;
using Stratum.Engine.SSTable.Compression;

namespace Stratum.Engine.Recovery;

/// <summary>
/// Reads the data blocks of a table through only its footer and index block, validating every block on its own. A
/// damaged filter, properties or metaindex block does not hide intact data blocks the way a full
/// <see cref="TableReader"/> open would.
/// </summary>
internal static class TableSalvager
{
    /// <summary>Visits every data block that the index locates.</summary>
    /// <param name="file">The table file.</param>
    /// <param name="name">The relative table name, used in errors.</param>
    /// <param name="comparer">The database comparer that validates key order.</param>
    /// <param name="block">Receives each validated data block with its handle.</param>
    /// <param name="unreadable">Receives each data block that fails validation or reading, with the reason.</param>
    /// <returns>Null when the index was traversed, otherwise why the footer or index is unusable.</returns>
    public static string? VisitDataBlocks(IRandomAccessFile file, string name, InternalKeyComparer comparer,
        Action<TableBlockHandle, BlockReader> block, Action<TableBlockHandle, string> unreadable)
    {
        long length = file.Length;
        long footerOffset = length - TableFormat.FooterSize;
        if (footerOffset < 0)
        {
            return "the table is shorter than its footer";
        }

        var handles = new List<TableBlockHandle>();
        try
        {
            byte[] footerBytes = new byte[TableFormat.FooterSize];
            ReadExact(file, footerBytes, footerOffset);
            var footer = TableFooter.Decode(footerBytes, length, name);
            var index = BlockReader.Open(
                ReadBlock(file, name, footer.Index, footerOffset, TableFormat.MaxMetaBlockContents), name,
                (long)footer.Index.Offset);
            index.Validate(comparer);
            var iterator = new BlockIterator(comparer);
            iterator.Reset(index);
            for (iterator.SeekToFirst(); iterator.IsValid; iterator.Next())
            {
                int cursor = 0;
                handles.Add(TableBlockHandle.Decode(iterator.Value, ref cursor, name, (long)footer.Index.Offset));
            }
        }
        catch (StratumCorruptionException error)
        {
            return error.Message;
        }

        foreach (TableBlockHandle handle in handles)
        {
            BlockReader data;
            try
            {
                data = BlockReader.Open(ReadBlock(file, name, handle, footerOffset, TableFormat.MaxDataBlockContents),
                    name, (long)handle.Offset);
                data.Validate(comparer, isData: true);
            }
            catch (StratumCorruptionException error)
            {
                unreadable(handle, error.Message);
                continue;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                unreadable(handle, "the block could not be read: " + error.Message);
                continue;
            }

            block(handle, data);
        }

        return null;
    }

    /// <summary>Reads, checks and decodes one block.</summary>
    private static byte[] ReadBlock(IRandomAccessFile file, string name, TableBlockHandle handle, long footerOffset,
        int limit)
    {
        if (!handle.IsWithin(footerOffset) || handle.Size > (ulong)limit)
        {
            throw new StratumCorruptionException("The block handle is outside the table or exceeds its limit.", name,
                (long)Math.Min(handle.Offset, long.MaxValue));
        }

        int size = (int)handle.Size;
        byte[] stored = new byte[size + TableFormat.BlockTrailerSize];
        ReadExact(file, stored, (long)handle.Offset);
        BlockTrailerStatus status = BlockTrailer.Verify(stored.AsSpan(0, size), stored.AsSpan(size), out BlockCompression compression);
        if (status != BlockTrailerStatus.Valid)
        {
            throw new StratumCorruptionException("Invalid block trailer: " + status + ".", name, (long)handle.Offset);
        }

        if (compression == BlockCompression.None)
        {
            return stored.AsSpan(0, size).ToArray();
        }

        ReadOnlySpan<byte> bytes = stored.AsSpan(0, size);
        if (BlockCompressors.TryReadUncompressedLength(bytes, out int uncompressed, out int prefix) != BlockDecodeStatus.Success)
        {
            throw new StratumCorruptionException("Invalid decompressed size prefix.", name, (long)handle.Offset);
        }

        byte[] output = new byte[uncompressed];
        if (BlockCompressors.ForReading(compression).TryDecompress(bytes[prefix..], output) != BlockDecodeStatus.Success)
        {
            throw new StratumCorruptionException("Block decompression failed.", name, (long)handle.Offset);
        }

        return output;
    }

    private static void ReadExact(IRandomAccessFile file, Span<byte> destination, long offset)
    {
        int total = 0;
        while (total < destination.Length)
        {
            int read = file.Read(destination[total..], offset + total);
            if (read == 0)
            {
                throw new IOException("The file ended before the requested range.");
            }

            total += read;
        }
    }
}
