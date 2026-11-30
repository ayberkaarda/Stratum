using Stratum.Engine.Diagnostics.Inspection;
using Stratum.Engine.IO;

namespace Stratum;

public static partial class StratumInspection
{
    /// <summary>Opens a write-ahead log at its current length. Standalone inspection assumes a non-tail segment;
    /// all framing and checksum defects are errors.</summary>
    public static ValueTask<LogInspection> OpenWalAsync(string path, InspectionOptions? options = null,
        CancellationToken ct = default) => OpenWalAsync(path, options, PhysicalFiles, ct);

    /// <summary>Opens a manifest file, or the manifest named by a directory's CURRENT file.</summary>
    public static ValueTask<LogInspection> OpenManifestAsync(string path, InspectionOptions? options = null,
        CancellationToken ct = default) => OpenManifestAsync(path, options, PhysicalFiles, ct);

    internal static ValueTask<LogInspection> OpenWalAsync(string path, InspectionOptions? options,
        IFileSystem fileSystem, CancellationToken ct = default) => OpenLog(path, options, fileSystem, LogKind.Wal, ct);

    internal static ValueTask<LogInspection> OpenManifestAsync(string path, InspectionOptions? options,
        IFileSystem fileSystem, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(fileSystem);
        ct.ThrowIfCancellationRequested();
        if (!fileSystem.FileExists(path))
        {
            path = Path.Combine(path, CurrentFile.Read(fileSystem, path));
        }

        return OpenLog(path, options, fileSystem, LogKind.Manifest, ct);
    }

    private static ValueTask<LogInspection> OpenLog(string path, InspectionOptions? options,
        IFileSystem fileSystem, LogKind kind, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(fileSystem);
        ct.ThrowIfCancellationRequested();
        options ??= new InspectionOptions();
        ArgumentNullException.ThrowIfNull(options.Comparer);
        IRandomAccessFile file = fileSystem.OpenFile(path, writable: false, inspection: true);
        try
        {
            return ValueTask.FromResult<LogInspection>(new SegmentInspection(file, Path.GetFileName(path), kind, options));
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }
}
