using Microsoft.Win32.SafeHandles;
using Stratum.Engine.IO;

namespace Stratum.Engine.Tests.IO;

public sealed class PhysicalFileSystemTests
{
    public static bool IsWindows => OperatingSystem.IsWindows();
    public static bool IsUnix => OperatingSystem.IsLinux() || OperatingSystem.IsMacOS();

    [Theory]
    [InlineData(50, true)]
    [InlineData(87, true)]
    [InlineData(0, false)]
    [InlineData(2, false)]
    [InlineData(5, false)]
    [InlineData(17, false)]
    [InlineData(32, false)]
    [InlineData(33, false)]
    [InlineData(112, false)]
    [InlineData(1117, false)]
    public void Posix_rename_fallback_is_limited_to_unsupported_semantics(int error, bool expected)
    {
        Assert.Equal(expected, PlatformDurability.ShouldFallbackFromPosixRename(error));
    }

    [Theory(SkipUnless = nameof(IsWindows), Skip = "Requires Windows replacement semantics.")]
    [InlineData(false)]
    [InlineData(true)]
    public void Replacement_preserves_open_readers_with_a_variable_length_unicode_name(bool longPath)
    {
        using var fixture = new FileSystemFixture(physical: true);
        IFileSystem fs = fixture.FileSystem;
        string directory = fixture.DirectoryPath;
        if (longPath)
        {
            for (int depth = 0; depth < 4; depth++)
            {
                directory = Path.Combine(directory, new string('d', 120));
            }

            fs.CreateDirectory(directory);
        }

        string source = Path.Combine(directory, "replacement.dbtmp");
        string destination = Path.Combine(directory, "\u00e9\u6587\U0001F600.data");
        using (IRandomAccessFile file = fs.CreateFile(source))
        {
            file.Write([2], 0);
            file.FlushToDisk();
        }

        using (IRandomAccessFile file = fs.CreateFile(destination))
        {
            file.Write([1], 0);
            file.FlushToDisk();
        }

        using IRandomAccessFile old = fs.OpenFile(destination);
        fs.RenameFile(source, destination, replace: true);
        Assert.False(fs.FileExists(source));
        using IRandomAccessFile current = fs.OpenFile(destination);
        Span<byte> bytes = stackalloc byte[1];
        Assert.Equal(1, old.Read(bytes, 0));
        Assert.Equal(1, bytes[0]);
        Assert.Equal(1, current.Read(bytes, 0));
        Assert.Equal(2, bytes[0]);
    }

    [Theory(SkipUnless = nameof(IsWindows), Skip = "Requires Windows write-through replacement semantics.")]
    [InlineData(false)]
    [InlineData(true)]
    public void Current_replacement_succeeds_while_a_read_handle_is_open(bool inspection)
    {
        using var fixture = new FileSystemFixture(physical: true);
        AssertCurrentReplacement(fixture, inspection);
    }

    internal static void AssertCurrentReplacement(FileSystemFixture fixture, bool inspection)
    {
        IFileSystem fs = fixture.FileSystem;
        using (IRandomAccessFile manifest = fs.CreateFile(fixture.PathFor("MANIFEST-000001"))) { manifest.FlushToDisk(); }
        using (IRandomAccessFile manifest = fs.CreateFile(fixture.PathFor("MANIFEST-000003"))) { manifest.FlushToDisk(); }
        fs.SyncDirectory(fixture.DirectoryPath);
        CurrentFile.Replace(fs, fixture.DirectoryPath, 1, 2);
        using IRandomAccessFile old = fs.OpenFile(fixture.PathFor("CURRENT"), inspection: inspection);
        CurrentFile.Replace(fs, fixture.DirectoryPath, 3, 4);
        Assert.Equal("MANIFEST-000003", CurrentFile.Read(fs, fixture.DirectoryPath));
        byte[] bytes = new byte[16];
        Assert.Equal(16, old.Read(bytes, 0));
        Assert.Equal("MANIFEST-000001\n", System.Text.Encoding.ASCII.GetString(bytes));
    }

    [Fact]
    public void Finalized_lock_does_not_reserve_the_directory_forever()
    {
        using var fixture = new FileSystemFixture(physical: true);
        WeakReference leaked = LeakLock(fixture.DirectoryPath);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.False(leaked.IsAlive);
        using IDisposable fresh = fixture.FileSystem.AcquireLock(fixture.DirectoryPath);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static WeakReference LeakLock(string directory) => new(DatabaseLock.Acquire(directory, readOnly: false));

    [Theory]
    [InlineData("lock")]
    [InlineData("Lock")]
    [InlineData("LOCK.")]
    [InlineData("LOCK ")]
    public void Lock_aliases_cannot_be_deleted_or_renamed(string name)
    {
        if (!OperatingSystem.IsWindows() && (!OperatingSystem.IsMacOS() || name.EndsWith('.') || name.EndsWith(' ')))
        {
            return;
        }

        using var fixture = new FileSystemFixture(physical: true);
        using (fixture.FileSystem.AcquireLock(fixture.DirectoryPath)) { Assert.True(fixture.FileSystem.FileExists(fixture.PathFor("LOCK"))); }
        Assert.Throws<IOException>(() => fixture.FileSystem.DeleteFile(fixture.PathFor(name)));
        Assert.Throws<IOException>(() => fixture.FileSystem.RenameFile(fixture.PathFor(name), fixture.PathFor("old")));
    }

    [Fact(SkipUnless = nameof(IsUnix), Skip = "Requires a Unix special file whose required sync is unsupported.")]
    public void Unsupported_file_sync_is_fatal()
    {
        string path = Path.Combine(Path.GetPathRoot(Path.GetTempPath())!, "dev", "null");
        using SafeFileHandle handle = File.OpenHandle(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        Assert.Throws<IOException>(() => PlatformDurability.FlushFile(handle));
    }

    [Fact]
    public void Os_lock_conflict_is_typed_and_registry_is_released_on_acquisition_failure()
    {
        using var fixture = new FileSystemFixture(physical: true);
        string path = fixture.PathFor("LOCK");
        using (SafeFileHandle external = File.OpenHandle(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Throws<DatabaseLockedException>(() => fixture.FileSystem.AcquireLock(fixture.DirectoryPath));
        }

        using IDisposable held = fixture.FileSystem.AcquireLock(fixture.DirectoryPath);
        var other = new PhysicalFileSystem();
        Assert.Throws<DatabaseLockedException>(() => other.AcquireLock(fixture.DirectoryPath));
    }

    [Fact]
    public void Physical_sharing_allows_inspection()
    {
        using var fixture = new FileSystemFixture(physical: true);
        string path = fixture.PathFor("000001.log");
        using IRandomAccessFile writer = fixture.FileSystem.CreateFile(path);
        writer.Write([1], 0);
        using IRandomAccessFile inspection = fixture.FileSystem.OpenFile(path, inspection: true);
        Assert.Equal(1, inspection.Length);
    }

    [Fact(SkipUnless = nameof(IsWindows), Skip = "Requires Windows enforcement of FileShare between handles.")]
    public void Physical_sharing_rejects_another_writer()
    {
        using var fixture = new FileSystemFixture(physical: true);
        string path = fixture.PathFor("000001.log");
        using IRandomAccessFile writer = fixture.FileSystem.CreateFile(path);
        Assert.ThrowsAny<IOException>(() => fixture.FileSystem.OpenFile(path, writable: true));
    }

    [Fact]
    public void Cross_directory_rename_is_rejected_before_mutation()
    {
        using var first = new FileSystemFixture(physical: true);
        using var second = new FileSystemFixture(physical: true);
        string path = first.PathFor("000001.log");
        using (IRandomAccessFile file = first.FileSystem.CreateFile(path))
        {
            file.FlushToDisk();
        }

        Assert.Throws<IOException>(() => first.FileSystem.RenameFile(path, second.PathFor("000001.log")));
        Assert.True(first.FileSystem.FileExists(path));
    }

    [Fact]
    public void Native_failures_are_reported_without_a_fallback()
    {
        using var fixture = new FileSystemFixture(physical: true);
        Assert.ThrowsAny<IOException>(() => fixture.FileSystem.RenameFile(fixture.PathFor("missing"), fixture.PathFor("CURRENT"), replace: true));
        if (!OperatingSystem.IsWindows())
        {
            Assert.ThrowsAny<IOException>(() => fixture.FileSystem.SyncDirectory(fixture.PathFor("missing")));
        }
    }
}
