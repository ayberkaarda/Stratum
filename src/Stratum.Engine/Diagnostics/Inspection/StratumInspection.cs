using Stratum.Engine.Diagnostics.Inspection;
using Stratum.Engine.IO;
using Stratum.Engine.Primitives.Comparers;
using Stratum.Engine.SSTable;

namespace Stratum;

/// <summary>
/// Opens persisted files for read-only inspection without an open database.
/// </summary>
/// <remarks>
/// Standalone inspection does not take the database lock. Files are opened with a handle that shares read, write and
/// delete access, so a database or another inspector can keep them open; concurrent external modification is not
/// stabilized and is reported by verification.
/// </remarks>
public static partial class StratumInspection
{
    private static readonly PhysicalFileSystem PhysicalFiles = new();

    /// <summary>Opens a table file for inspection.</summary>
    /// <param name="path">The path of the table file.</param>
    /// <param name="options">The comparer and prefix extractor identities; <see langword="null"/> for the
    /// defaults.</param>
    /// <param name="ct">A token observed while the blocks are checked during open.</param>
    /// <returns>The inspection, which owns the file handle until it is disposed.</returns>
    /// <exception cref="ArgumentException"><paramref name="path"/> is null or empty.</exception>
    /// <exception cref="StratumCorruptionException">The file is not a Stratum table, has an unsupported format
    /// version, or its footer, metaindex, properties, index or filters are damaged.</exception>
    /// <exception cref="StratumException">The comparer or prefix extractor identity differs from the one recorded in
    /// the file (<see cref="StratumErrorCode.IdentityMismatch"/>).</exception>
    /// <exception cref="IOException">The file cannot be opened or read.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was canceled.</exception>
    public static ValueTask<SstInspection> OpenSstAsync(string path, InspectionOptions? options = null,
        CancellationToken ct = default) => OpenSstAsync(path, options, PhysicalFiles, ct);

    /// <summary>Opens a table file for inspection through a file system abstraction.</summary>
    /// <param name="path">The path of the table file.</param>
    /// <param name="options">The comparer and prefix extractor identities; <see langword="null"/> for the
    /// defaults.</param>
    /// <param name="fileSystem">The file system that holds the file.</param>
    /// <param name="ct">A token observed while the blocks are checked during open.</param>
    /// <returns>The inspection, which owns the file handle until it is disposed.</returns>
    internal static ValueTask<SstInspection> OpenSstAsync(string path, InspectionOptions? options,
        IFileSystem fileSystem, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(fileSystem);
        ct.ThrowIfCancellationRequested();
        options ??= new InspectionOptions();
        ArgumentNullException.ThrowIfNull(options.Comparer, nameof(options));
        string fileName = Path.GetFileName(path);
        ulong fileNumber = DatabaseFileNames.TryParse(fileName, out DatabaseFileKind kind, out long number)
            && kind == DatabaseFileKind.Table ? (ulong)number : 0;
        IRandomAccessFile file = fileSystem.OpenFile(path, writable: false, inspection: true);
        TableReader reader;
        try
        {
            reader = TableReader.Open(file, fileName, fileNumber, new InternalKeyComparer(options.Comparer),
                options.PrefixExtractor, blockCache: null);
        }
        catch
        {
            file.Dispose();
            throw;
        }

        try
        {
            return ValueTask.FromResult<SstInspection>(new TableInspection(reader, file, options, ct));
        }
        catch
        {
            reader.Dispose();
            throw;
        }
    }
}
