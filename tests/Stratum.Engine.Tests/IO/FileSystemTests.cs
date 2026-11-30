using Stratum.Engine.IO;

namespace Stratum.Engine.Tests.IO;

public sealed class FileSystemTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Readers_allow_a_writer_to_open_and_observe_its_writes(bool physical)
    {
        using var fixture = new FileSystemFixture(physical);
        string path = fixture.PathFor("000001.log");
        using (IRandomAccessFile file = fixture.FileSystem.CreateFile(path)) { file.Write([1], 0); }
        using IRandomAccessFile reader = fixture.FileSystem.OpenFile(path);
        using IRandomAccessFile writer = fixture.FileSystem.OpenFile(path, writable: true);
        writer.Write([2], 0);
        Assert.Equal(2, ReadByte(reader));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Positional_access_truncation_and_handle_lifetime(bool physical)
    {
        using var fixture = new FileSystemFixture(physical);
        IFileSystem fs = fixture.FileSystem;
        string path = fixture.PathFor("000001.log");
        using IRandomAccessFile file = fs.CreateFile(path);
        file.Write([4, 5], 3);
        file.Write([1, 2], 0);
        Assert.Equal(5, file.Length);
        byte[] bytes = new byte[8];
        Assert.Equal(5, file.Read(bytes, 0));
        Assert.Equal(new byte[] { 1, 2, 0, 4, 5, 0, 0, 0 }, bytes);
        Assert.Equal(2, file.Read(bytes.AsSpan(0, 2), 3));
        Assert.Equal(4, bytes[0]);
        Assert.Equal(0, file.Read(bytes, 100));
        Assert.Throws<ArgumentOutOfRangeException>(() => file.Read(bytes, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => file.Write(bytes, -1));
        file.SetLength(2);
        file.SetLength(4);
        Assert.Equal(4, file.Read(bytes, 0));
        Assert.Equal(new byte[] { 1, 2, 0, 0 }, bytes[..4]);
        file.FlushToDisk();
        fs.SyncDirectory(fixture.DirectoryPath);
        Assert.ThrowsAny<IOException>(() => fs.CreateFile(path));
        using IRandomAccessFile inspection = fs.OpenFile(path, inspection: true);
        Assert.Equal(4, inspection.Length);
        Assert.Throws<UnauthorizedAccessException>(() => inspection.Write([8], 0));
        Assert.Throws<UnauthorizedAccessException>(() => inspection.SetLength(0));
        Assert.Throws<UnauthorizedAccessException>(() => inspection.FlushToDisk());
        file.Dispose();
        Assert.Throws<ObjectDisposedException>(() => file.Write([9], 0));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Rename_replace_and_unlink_preserve_open_file_identity(bool physical)
    {
        using var fixture = new FileSystemFixture(physical);
        IFileSystem fs = fixture.FileSystem;
        string first = fixture.PathFor("000001.log");
        string second = fixture.PathFor("000002.log");
        using IRandomAccessFile old = fs.CreateFile(first);
        old.Write([1], 0);
        using IRandomAccessFile fresh = fs.CreateFile(second);
        fresh.Write([2], 0);
        fresh.Dispose();
        Assert.ThrowsAny<IOException>(() => fs.RenameFile(second, first));
        if (physical)
        {
            old.Dispose();
        }

        fs.RenameFile(second, first, replace: true);
        Assert.False(fs.FileExists(second));
        if (!physical)
        {
            Assert.Equal(1, ReadByte(old));
        }
        using IRandomAccessFile reader = fs.OpenFile(first, inspection: true);
        Assert.Equal(2, ReadByte(reader));
        fs.DeleteFile(first);
        fs.DeleteFile(first);
        Assert.False(fs.FileExists(first));
        Assert.Equal(2, ReadByte(reader));
        Assert.Empty(fs.ListFiles(fixture.DirectoryPath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Lock_is_exclusive_reusable_and_never_deleted(bool physical)
    {
        using var fixture = new FileSystemFixture(physical);
        IFileSystem fs = fixture.FileSystem;
        Assert.Throws<FileNotFoundException>(() => fs.AcquireLock(fixture.DirectoryPath, readOnly: true));
        using IDisposable held = fs.AcquireLock(fixture.DirectoryPath);
        Assert.Throws<DatabaseLockedException>(() => fs.AcquireLock(fixture.DirectoryPath));
        Assert.Throws<DatabaseLockedException>(() => fs.AcquireLock(Path.Combine(fixture.DirectoryPath, "."), readOnly: true));
        Assert.Throws<IOException>(() => fs.DeleteFile(fixture.PathFor("LOCK")));
        Assert.Throws<IOException>(() => fs.RenameFile(fixture.PathFor("LOCK"), fixture.PathFor("old")));
        held.Dispose();
        using (IRandomAccessFile file = fs.OpenFile(fixture.PathFor("LOCK")))
        {
            Assert.Equal(0, file.Length);
        }

        using IDisposable readOnly = fs.AcquireLock(fixture.DirectoryPath, readOnly: true);
        held.Dispose();
        Assert.Throws<DatabaseLockedException>(() => fs.AcquireLock(fixture.DirectoryPath));
        readOnly.Dispose();
        using IDisposable reopened = fs.AcquireLock(fixture.DirectoryPath);
        Assert.True(fs.FileExists(fixture.PathFor("LOCK")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Current_replacement_and_cleanup_follow_format(bool physical)
    {
        using var fixture = new FileSystemFixture(physical);
        IFileSystem fs = fixture.FileSystem;
        using (IRandomAccessFile manifest = fs.CreateFile(fixture.PathFor(DatabaseFileNames.Manifest(1))))
        {
            manifest.Write([7], 0);
            manifest.FlushToDisk();
        }

        fs.SyncDirectory(fixture.DirectoryPath);
        CurrentFile.Replace(fs, fixture.DirectoryPath, 1, 2);
        Assert.Equal("MANIFEST-000001", CurrentFile.Read(fs, fixture.DirectoryPath));
        Assert.False(fs.FileExists(fixture.PathFor("000002.dbtmp")));
        Assert.Throws<ArgumentException>(() => CurrentFile.Replace(fs, fixture.DirectoryPath, 1, 1));
        Assert.Throws<FileNotFoundException>(() => CurrentFile.Replace(fs, fixture.DirectoryPath, 3, 4));
        using (fs.CreateFile(fixture.PathFor("000005.dbtmp")))
        {
            Assert.True(fs.FileExists(fixture.PathFor("000005.dbtmp")));
        }

        using (fs.CreateFile(fixture.PathFor("notes.dbtmp")))
        {
            Assert.True(fs.FileExists(fixture.PathFor("notes.dbtmp")));
        }

        CurrentFile.DeleteTemporaryFiles(fs, fixture.DirectoryPath);
        Assert.False(fs.FileExists(fixture.PathFor("000005.dbtmp")));
        Assert.True(fs.FileExists(fixture.PathFor("notes.dbtmp")));
    }

    private static byte ReadByte(IRandomAccessFile file)
    {
        Span<byte> bytes = stackalloc byte[1];
        Assert.Equal(1, file.Read(bytes, 0));
        return bytes[0];
    }
}

internal sealed class FileSystemFixture : IDisposable
{
    private readonly bool _physical;

    internal FileSystemFixture(bool physical = false)
    {
        _physical = physical;
        FileSystem = physical ? new PhysicalFileSystem() : new InMemoryFileSystem();
        DirectoryPath = Path.Combine(Path.GetTempPath(), "stratum-io-" + Guid.NewGuid().ToString("N"));
        FileSystem.CreateDirectory(DirectoryPath);
    }

    internal IFileSystem FileSystem { get; }
    internal string DirectoryPath { get; }
    internal string PathFor(string name) => Path.Combine(DirectoryPath, name);

    public void Dispose()
    {
        if (_physical)
        {
            Directory.Delete(DirectoryPath, recursive: true);
        }
    }
}
