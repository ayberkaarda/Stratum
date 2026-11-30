using System.Text;

namespace Stratum.Engine.IO;

/// <summary>Installs CURRENT only through a distinct, flushed staging file and atomic replacement.</summary>
internal static class CurrentFile
{
    internal static void Replace(IFileSystem fileSystem, string directory, long manifestNumber, long temporaryNumber)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        if (manifestNumber == temporaryNumber)
        {
            throw new ArgumentException("The manifest and staging file must have different numbers.", nameof(temporaryNumber));
        }

        string manifest = DatabaseFileNames.Manifest(manifestNumber);
        string temporary = Path.Combine(directory, DatabaseFileNames.Temporary(temporaryNumber));
        if (!fileSystem.FileExists(Path.Combine(directory, manifest)))
        {
            throw new FileNotFoundException("The target manifest does not exist.");
        }

        byte[] bytes = Encoding.ASCII.GetBytes(manifest + "\n");
        using (IRandomAccessFile file = fileSystem.CreateFile(temporary))
        {
            file.Write(bytes, 0);
            file.FlushToDisk();
        }

        fileSystem.RenameFile(temporary, Path.Combine(directory, "CURRENT"), replace: true);
        fileSystem.SyncDirectory(directory);
    }

    /// <summary>Validates every byte before resolving the manifest; a torn terminator is always corruption.</summary>
    internal static string Read(IFileSystem fileSystem, string directory)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        using IRandomAccessFile file = fileSystem.OpenFile(Path.Combine(directory, "CURRENT"));
        long length = file.Length;
        if (length < 16 || length > 256)
        {
            throw Corruption();
        }

        Span<byte> buffer = stackalloc byte[(int)length];
        int position = 0;
        while (position < buffer.Length)
        {
            int count = file.Read(buffer[position..], position);
            if (count == 0)
            {
                throw Corruption();
            }

            position += count;
        }

        if (buffer[^1] != (byte)'\n')
        {
            throw Corruption();
        }

        string manifest = Encoding.ASCII.GetString(buffer[..^1]);
        if (!DatabaseFileNames.TryParse(manifest, out DatabaseFileKind kind, out _) || kind != DatabaseFileKind.Manifest)
        {
            throw Corruption();
        }

        if (!fileSystem.FileExists(Path.Combine(directory, manifest)))
        {
            throw Corruption();
        }

        return manifest;
    }

    /// <summary>Writable recovery calls this after taking LOCK; unrecognized names remain untouched.</summary>
    /// <returns>Deletion failures for caller reporting and a later cleanup attempt.</returns>
    internal static IReadOnlyList<Exception> DeleteTemporaryFiles(IFileSystem fileSystem, string directory)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        List<Exception> failures = [];
        foreach (string path in fileSystem.ListFiles(directory))
        {
            if (DatabaseFileNames.TryParse(Path.GetFileName(path), out DatabaseFileKind kind, out _)
                && kind == DatabaseFileKind.Temporary)
            {
                try
                {
                    fileSystem.DeleteFile(path);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    failures.Add(error);
                }
            }
        }

        fileSystem.SyncDirectory(directory);
        return failures;
    }

    private static StratumCorruptionException Corruption() => new("CURRENT is invalid or its manifest is missing.", "CURRENT");
}
