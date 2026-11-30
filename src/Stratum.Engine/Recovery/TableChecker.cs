using System.Buffers;
using System.Globalization;
using Stratum.Engine.IO;
using Stratum.Engine.SSTable;
using Stratum.Engine.Version;

namespace Stratum.Engine.Recovery;

/// <summary>Counts the files and bytes a verification traversed.</summary>
internal sealed class TraversalCounters
{
    public long Files { get; set; }

    public long Bytes { get; set; }
}

/// <summary>
/// Verifies one table through the public inspection service (<see cref="StratumInspection"/>) and compares it with
/// its manifest metadata. A table that cannot be opened is reported at the damaged block or footer.
/// </summary>
internal static class TableChecker
{
    /// <summary>Verifies one table.</summary>
    /// <param name="fileSystem">The file system.</param>
    /// <param name="directory">The database directory.</param>
    /// <param name="name">The relative table name.</param>
    /// <param name="expected">The manifest metadata, or <see langword="null"/> for a standalone check.</param>
    /// <param name="options">The configured identities.</param>
    /// <param name="findings">Receives the findings.</param>
    /// <param name="counters">Receives the traversed files and bytes.</param>
    /// <param name="ct">Observed between blocks.</param>
    /// <returns>False when the traversal was canceled or the file could not be read.</returns>
    public static async ValueTask<bool> VerifyAsync(IFileSystem fileSystem, string directory, string name,
        FileMetadata? expected, StratumOptions options, FindingList findings, TraversalCounters counters,
        CancellationToken ct)
    {
        string path = Path.Combine(directory, name);
        if (!fileSystem.FileExists(path))
        {
            findings.Error(FindingCodes.MissingFile, name, 0, 0, "The manifest references a table that does not exist.");
            return true;
        }

        long length;
        try
        {
            using IRandomAccessFile file = fileSystem.OpenFile(path, writable: false, inspection: true);
            length = file.Length;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            findings.Error(FindingCodes.TraversalIncomplete, name, 0, 0, "The table could not be opened: " + error.Message);
            return false;
        }

        if (expected is not null && expected.Size != length)
        {
            findings.Error(FindingCodes.TableMetadataMismatch, name, 0, length, string.Create(CultureInfo.InvariantCulture,
                $"The manifest records a size of {expected.Size} bytes; the file holds {length} bytes."));
        }

        // Bytes are counted as they are read, so an early stop or cancellation never credits unread bytes.
        var reads = new ReadCountingFileSystem(fileSystem);
        bool complete = false;
        try
        {
            complete = await TraverseAsync(reads, path, name, length, expected, options, findings, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            complete = false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            findings.Error(FindingCodes.TraversalIncomplete, name, 0, 0, "The table could not be read: " + error.Message);
        }

        counters.Files++;
        counters.Bytes += Math.Min(reads.BytesRead, length);
        return complete;
    }

    private static async ValueTask<bool> TraverseAsync(IFileSystem fileSystem, string path, string name, long length,
        FileMetadata? expected, StratumOptions options, FindingList findings, CancellationToken ct)
    {
        var inspectionOptions = new InspectionOptions { Comparer = options.Comparer, PrefixExtractor = options.PrefixExtractor };
        SstInspection inspection;
        try
        {
            inspection = await StratumInspection.OpenSstAsync(path, inspectionOptions, fileSystem, ct).ConfigureAwait(false);
        }
        catch (StratumCorruptionException error)
        {
            LocateDamage(fileSystem, path, name, length, error, findings);
            return true;
        }
        catch (StratumException error) when (error.Code == StratumErrorCode.IdentityMismatch)
        {
            findings.Error(FindingCodes.IdentityMismatch, name, 0, 0, error.Message);
            return true;
        }

        await using (inspection.ConfigureAwait(false))
        {
            VerifyReport report = await inspection.VerifyAsync(ct).ConfigureAwait(false);
            foreach (InspectionFinding finding in report.Findings)
            {
                findings.Add(finding);
            }

            if (expected is not null)
            {
                CompareMetadata(expected, inspection.Properties, name, findings);
            }

            return report.Complete;
        }
    }

    private static void CompareMetadata(FileMetadata expected, SstProperties actual, string name, FindingList findings)
    {
        if (!expected.Smallest.SequenceEqual(actual.SmallestInternalKey.Span))
        {
            Mismatch(name, findings, "The manifest smallest key differs from the smallest key of the table.");
        }

        if (!expected.Largest.SequenceEqual(actual.LargestInternalKey.Span))
        {
            Mismatch(name, findings, "The manifest largest key differs from the largest key of the table.");
        }

        if (expected.SmallestSequence != actual.SmallestSequence || expected.LargestSequence != actual.LargestSequence)
        {
            Mismatch(name, findings, string.Create(CultureInfo.InvariantCulture,
                $"The manifest records sequences {expected.SmallestSequence}..{expected.LargestSequence}; the table holds {actual.SmallestSequence}..{actual.LargestSequence}."));
        }
    }

    private static void Mismatch(string name, FindingList findings, string message) =>
        findings.Error(FindingCodes.TableMetadataMismatch, name, 0, 0, message);

    /// <summary>
    /// Reports a table that failed to open at its damaged region: the footer when it does not decode, otherwise the
    /// first metadata block (metaindex, index, properties or a filter) whose extent or trailer is invalid, otherwise
    /// the block that contains the reported offset.
    /// </summary>
    internal static void LocateDamage(IFileSystem fileSystem, string path, string name, long length,
        StratumCorruptionException error, FindingList findings)
    {
        string message = "The table cannot be opened: " + error.Message;
        long footerOffset = length - TableFormat.FooterSize;
        if (footerOffset < 0)
        {
            findings.Error(FindingCodes.BlockStructureInvalid, name, 0, length, message);
            return;
        }

        using IRandomAccessFile file = fileSystem.OpenFile(path, writable: false, inspection: true);
        byte[] footer = new byte[TableFormat.FooterSize];
        TableFooter decoded = default;
        bool decodable = ReadFully(file, footer, footerOffset);
        try
        {
            decoded = decodable ? TableFooter.Decode(footer, length, name) : decoded;
        }
        catch (StratumCorruptionException)
        {
            decodable = false;
        }

        if (!decodable)
        {
            findings.Error(FindingCodes.BlockStructureInvalid, name, footerOffset, TableFormat.FooterSize, message);
            return;
        }

        var blocks = new List<(TableBlockHandle Handle, int Limit)>
        {
            (decoded.Metaindex, TableFormat.MaxMetaBlockContents),
            (decoded.Index, TableFormat.MaxMetaBlockContents),
        };
        AddMetaBlocks(file, decoded.Metaindex, footerOffset, name, blocks);
        foreach ((TableBlockHandle handle, int limit) in blocks)
        {
            string? code = CheckBlock(file, footerOffset, handle, limit);
            if (code is not null)
            {
                findings.Error(code, name, (long)handle.Offset, (long)handle.Size + TableFormat.BlockTrailerSize, message);
                return;
            }
        }

        // Every extent is intact, so the contents of a block are invalid: report the block that holds the offset.
        long offset = error.Offset ?? footerOffset;
        long extent = 0;
        foreach ((TableBlockHandle handle, _) in blocks)
        {
            if ((ulong)offset >= handle.Offset && (ulong)offset < handle.Offset + handle.Size + TableFormat.BlockTrailerSize)
            {
                (offset, extent) = ((long)handle.Offset, (long)handle.Size + TableFormat.BlockTrailerSize);
                break;
            }
        }

        findings.Error(FindingCodes.BlockStructureInvalid, name, offset, extent, message);
    }

    /// <summary>Adds the blocks named by a readable metaindex; a damaged metaindex adds nothing.</summary>
    private static void AddMetaBlocks(IRandomAccessFile file, TableBlockHandle metaindex, long footerOffset,
        string name, List<(TableBlockHandle Handle, int Limit)> blocks)
    {
        if (CheckBlock(file, footerOffset, metaindex, TableFormat.MaxMetaBlockContents) is not null)
        {
            return;
        }

        byte[] contents = new byte[(int)metaindex.Size];
        ReadFully(file, contents, (long)metaindex.Offset);
        try
        {
            var iterator = new BlockIterator(null);
            iterator.Reset(BlockReader.Open(contents, name, (long)metaindex.Offset));
            for (iterator.SeekToFirst(); iterator.IsValid; iterator.Next())
            {
                int cursor = 0;
                var handle = TableBlockHandle.Decode(iterator.Value, ref cursor, name, (long)metaindex.Offset);
                bool filter = !iterator.Key.SequenceEqual(TableFormat.PropertiesName);
                blocks.Add((handle, filter ? TableFormat.MaxFilterBlockContents : TableFormat.MaxMetaBlockContents));
            }
        }
        catch (StratumCorruptionException)
        {
            // The metaindex itself is the damaged block; the structural pass below locates it.
        }
    }

    /// <summary>Checks the extent and trailer of one block.</summary>
    /// <returns>The finding code, or <see langword="null"/> when the block is intact.</returns>
    private static string? CheckBlock(IRandomAccessFile file, long footerOffset, TableBlockHandle handle, int limit)
    {
        if (!handle.IsWithin(footerOffset) || handle.Size > (ulong)limit)
        {
            return handle.Size > (ulong)limit ? FindingCodes.BlockSizeExceedsLimit : FindingCodes.BlockChecksumMismatch;
        }

        int size = (int)handle.Size;
        byte[] stored = ArrayPool<byte>.Shared.Rent(size + TableFormat.BlockTrailerSize);
        try
        {
            // The extent lies inside the file, so the read is complete unless the file changed meanwhile, which the
            // trailer check then reports.
            ReadFully(file, stored.AsSpan(0, size + TableFormat.BlockTrailerSize), (long)handle.Offset);
            return BlockTrailer.Verify(stored.AsSpan(0, size), stored.AsSpan(size, TableFormat.BlockTrailerSize), out _) switch
            {
                BlockTrailerStatus.Valid => null,
                BlockTrailerStatus.UnknownCompression => FindingCodes.BlockUnknownCompression,
                _ => FindingCodes.BlockChecksumMismatch,
            };
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(stored);
        }
    }

    private static bool ReadFully(IRandomAccessFile file, Span<byte> destination, long offset)
    {
        int total = 0;
        while (total < destination.Length)
        {
            int read = file.Read(destination[total..], offset + total);
            if (read == 0)
            {
                return false;
            }

            total += read;
        }

        return true;
    }
}

/// <summary>A pass-through file system that sums the bytes returned by reads of the files it opens.</summary>
internal sealed class ReadCountingFileSystem(IFileSystem inner) : IFileSystem
{
    private long _bytesRead;

    /// <summary>Gets the bytes read so far through every opened file.</summary>
    public long BytesRead => Interlocked.Read(ref _bytesRead);

    public void CreateDirectory(string path) => inner.CreateDirectory(path);

    public bool FileExists(string path) => inner.FileExists(path);

    public IRandomAccessFile CreateFile(string path) => inner.CreateFile(path);

    public IRandomAccessFile OpenFile(string path, bool writable = false, bool inspection = false) =>
        new CountingFile(this, inner.OpenFile(path, writable, inspection));

    public void RenameFile(string source, string destination, bool replace = false) =>
        inner.RenameFile(source, destination, replace);

    public void DeleteFile(string path) => inner.DeleteFile(path);

    public string[] ListFiles(string directory) => inner.ListFiles(directory);

    public void SyncDirectory(string directory) => inner.SyncDirectory(directory);

    public IDisposable AcquireLock(string directory, bool readOnly = false) => inner.AcquireLock(directory, readOnly);

    private sealed class CountingFile(ReadCountingFileSystem owner, IRandomAccessFile file) : IRandomAccessFile
    {
        public long Length => file.Length;

        public int Read(Span<byte> destination, long offset)
        {
            int read = file.Read(destination, offset);
            Interlocked.Add(ref owner._bytesRead, read);
            return read;
        }

        public void Write(ReadOnlySpan<byte> source, long offset) => file.Write(source, offset);

        public void SetLength(long length) => file.SetLength(length);

        public void FlushToDisk() => file.FlushToDisk();

        public void Dispose() => file.Dispose();
    }
}
