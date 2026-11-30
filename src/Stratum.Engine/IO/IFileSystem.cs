namespace Stratum.Engine.IO;

/// <summary>Storage operations shared by the physical and crash-test implementations.</summary>
/// <remarks>
/// File handles have independent lifetimes and positional access, including after rename or unlink.
/// A flush persists contents, not the containing directory entry. Callers serialize writes and flushes
/// for a file and must stop database mutations after any required durability operation fails.
/// Read and inspection handles share read, write and delete access, allowing replacement while open.
/// Directory creation persists each new entry by synchronizing its parent. Network filesystems with
/// unreliable advisory locks are unsupported.
/// </remarks>
internal interface IFileSystem
{
    void CreateDirectory(string path);
    bool FileExists(string path);
    IRandomAccessFile CreateFile(string path);
    IRandomAccessFile OpenFile(string path, bool writable = false, bool inspection = false);
    void RenameFile(string source, string destination, bool replace = false);
    void DeleteFile(string path);
    string[] ListFiles(string directory);
    void SyncDirectory(string directory);
    IDisposable AcquireLock(string directory, bool readOnly = false);
}

/// <summary>An owned file handle; a read may return fewer bytes than requested, including zero at EOF.</summary>
internal interface IRandomAccessFile : IDisposable
{
    long Length { get; }
    int Read(Span<byte> destination, long offset);
    void Write(ReadOnlySpan<byte> source, long offset);
    void SetLength(long length);
    void FlushToDisk();
}
