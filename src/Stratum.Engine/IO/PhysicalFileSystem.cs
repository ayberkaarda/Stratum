using Microsoft.Win32.SafeHandles;

namespace Stratum.Engine.IO;

internal sealed class PhysicalFileSystem : IFileSystem
{
    public void CreateDirectory(string path)
    {
        string full = Path.GetFullPath(path);
        if (Directory.Exists(full))
        {
            return;
        }

        string? parent = Path.GetDirectoryName(full);
        if (parent is not null)
        {
            CreateDirectory(parent);
        }

        Directory.CreateDirectory(full);
        if (parent is not null)
        {
            SyncDirectory(parent);
        }
    }

    public bool FileExists(string path) => File.Exists(path);

    public IRandomAccessFile CreateFile(string path) => new PhysicalFile(PlatformDurability.CreateFile(path), writable: true);

    public IRandomAccessFile OpenFile(string path, bool writable = false, bool inspection = false)
    {
        SafeFileHandle handle = File.OpenHandle(path, FileMode.Open,
            writable ? FileAccess.ReadWrite : FileAccess.Read,
            !writable || inspection ? FileShare.ReadWrite | FileShare.Delete : FileShare.Read | FileShare.Delete,
            FileOptions.RandomAccess);
        return new PhysicalFile(handle, writable);
    }

    public void RenameFile(string source, string destination, bool replace = false)
    {
        if (IsLockName(Path.GetFileName(source))
            || IsLockName(Path.GetFileName(destination)))
        {
            throw new IOException("The database lock file must never be removed or renamed.");
        }

        string sourceParent = Path.GetFullPath(Path.GetDirectoryName(source) ?? ".");
        string destinationParent = Path.GetFullPath(Path.GetDirectoryName(destination) ?? ".");
        StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(sourceParent, destinationParent, comparison))
        {
            throw new IOException("Database file renames must stay within one directory.");
        }

        PlatformDurability.RenameFile(source, destination, replace);
    }

    public void DeleteFile(string path)
    {
        if (IsLockName(Path.GetFileName(path)))
        {
            throw new IOException("The database lock file must never be deleted.");
        }

        File.Delete(path);
    }

    internal static bool IsLockName(string name) => string.Equals(
        OperatingSystem.IsWindows() ? name.TrimEnd('.', ' ') : name, "LOCK",
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    public string[] ListFiles(string directory) => Directory.GetFiles(directory);

    public void SyncDirectory(string directory) => PlatformDurability.SyncDirectory(directory);

    public IDisposable AcquireLock(string directory, bool readOnly = false) => DatabaseLock.Acquire(directory, readOnly);

    private sealed class PhysicalFile(SafeFileHandle handle, bool writable) : IRandomAccessFile
    {
        public long Length => RandomAccess.GetLength(handle);

        public int Read(Span<byte> destination, long offset) => RandomAccess.Read(handle, destination, offset);

        public void Write(ReadOnlySpan<byte> source, long offset)
        {
            RequireWritable();
            RandomAccess.Write(handle, source, offset);
        }

        public void SetLength(long length)
        {
            RequireWritable();
            RandomAccess.SetLength(handle, length);
        }

        public void FlushToDisk()
        {
            RequireWritable();
            PlatformDurability.FlushFile(handle);
        }

        public void Dispose() => handle.Dispose();

        private void RequireWritable()
        {
            ObjectDisposedException.ThrowIf(handle.IsClosed, this);
            if (!writable)
            {
                throw new UnauthorizedAccessException("The file handle is read-only.");
            }
        }
    }
}
