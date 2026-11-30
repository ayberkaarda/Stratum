using System.Buffers;
using Stratum.Engine.IO;
using Stratum.Engine.MemTable;
using Stratum.Engine.Primitives;
using Stratum.Engine.SSTable;
using Stratum.Engine.Version;

namespace Stratum.Engine.Compaction;

/// <summary>Writes one MemTable as a level-0 table (ARCHITECTURE.md 8.1 steps 1 to 3).</summary>
internal static class FlushJob
{
    /// <summary>The number of entries between two cancellation checks.</summary>
    internal const int CancellationCheckInterval = 1024;

    /// <summary>
    /// Writes every entry of <paramref name="table"/> in internal-key order (all versions and tombstones, no sequence
    /// filtering) into <c>NNNNNN.sst</c> under its final name, finishes and flushes it, closes the handle and makes
    /// the name durable with a directory sync.
    /// </summary>
    /// <param name="fileSystem">The file system.</param>
    /// <param name="directory">The database directory.</param>
    /// <param name="fileNumber">The output number, reserved as pending by the caller.</param>
    /// <param name="table">A MemTable that no longer receives writes.</param>
    /// <param name="options">The table builder options.</param>
    /// <param name="ct">Checked before the file is created and at least every 1,024 entries.</param>
    /// <returns>The output metadata, or <see langword="null"/> (and no file) for an empty table.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was canceled; a created output stays
    /// unreferenced.</exception>
    /// <remarks>A failed or canceled output is never deleted here: it stays unreferenced and obsolete-file
    /// collection removes it once the caller releases the pending number.</remarks>
    public static FileMetadata? WriteLevel0Table(IFileSystem fileSystem, string directory, ulong fileNumber,
        SkipListMemTable table, TableBuilderOptions options, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        ArgumentException.ThrowIfNullOrEmpty(directory);
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(options);
        if (fileNumber is 0 or > FileMetadata.MaxFileNumber)
        {
            throw new ArgumentOutOfRangeException(nameof(fileNumber), fileNumber, "A file number must be 1 to 2^63 - 1.");
        }

        ct.ThrowIfCancellationRequested();
        MemTableIterator cursor = table.CreateIterator();
        cursor.SeekToFirst();
        if (!cursor.IsValid)
        {
            return null;
        }

        string name = DatabaseFileNames.Table((long)fileNumber);
        TableBuildResult result;
        byte[] key = ArrayPool<byte>.Shared.Rent(256);
        try
        {
            using IRandomAccessFile file = fileSystem.CreateFile(Path.Combine(directory, name));
            using var builder = new TableBuilder(file, name, options);
            int sinceCheck = 0;
            for (; cursor.IsValid; cursor.Next())
            {
                if (++sinceCheck == CancellationCheckInterval)
                {
                    sinceCheck = 0;
                    ct.ThrowIfCancellationRequested();
                }

                ReadOnlySpan<byte> userKey = cursor.UserKey;
                int length = InternalKey.GetEncodedLength(userKey.Length);
                if (length > key.Length)
                {
                    ArrayPool<byte>.Shared.Return(key);
                    key = ArrayPool<byte>.Shared.Rent(length);
                }

                InternalKey.Encode(key, userKey, cursor.Trailer);
                builder.Add(key.AsSpan(0, length), cursor.Value);
            }

            ct.ThrowIfCancellationRequested();
            result = builder.Finish();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(key);
        }

        fileSystem.SyncDirectory(directory);
        return new FileMetadata(fileNumber, result.FileSize, result.SmallestKey, result.LargestKey,
            result.SmallestSequence, result.LargestSequence);
    }
}
