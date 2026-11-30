using System.Text;
using Stratum.Engine.IO;

namespace Stratum.Engine.Tests.IO;

public sealed class CurrentFileTests
{
    [Fact]
    public void Oversized_current_is_typed_corruption_before_name_resolution()
    {
        using var fixture = new FileSystemFixture();
        using (IRandomAccessFile file = fixture.FileSystem.CreateFile(fixture.PathFor("CURRENT")))
        {
            file.Write(Encoding.ASCII.GetBytes("MANIFEST-" + new string('0', 10000) + "1\n"), 0);
        }

        Assert.Throws<StratumCorruptionException>(() => CurrentFile.Read(fixture.FileSystem, fixture.DirectoryPath));
    }

    [Fact]
    public void Temporary_cleanup_reports_failure_continues_and_syncs()
    {
        using var fixture = new FileSystemFixture();
        var fs = (InMemoryFileSystem)fixture.FileSystem;
        string first = fixture.PathFor("000001.dbtmp");
        string second = fixture.PathFor("000002.dbtmp");
        using (fs.CreateFile(first)) { Assert.True(fs.FileExists(first)); }
        using (fs.CreateFile(second)) { Assert.True(fs.FileExists(second)); }
        fs.InjectFault(FileSystemOperation.Delete, pathPredicate: path => path == first);
        Assert.Single(CurrentFile.DeleteTemporaryFiles(fs, fixture.DirectoryPath));
        fs.Crash();
        Assert.True(fs.FileExists(first));
        Assert.False(fs.FileExists(second));
        Assert.Empty(CurrentFile.DeleteTemporaryFiles(fs, fixture.DirectoryPath));
    }

    [Theory]
    [InlineData("")]
    [InlineData("MANIFEST-000001")]
    [InlineData("MANIFEST-000001\r\n")]
    [InlineData("MANIFEST-000001\nextra")]
    [InlineData("MANIFEST-000000\n")]
    [InlineData("MANIFEST-00001\n")]
    [InlineData("MANIFEST-9223372036854775808\n")]
    [InlineData("manifest-000001\n")]
    [InlineData("\uFEFFMANIFEST-000001\n")]
    [InlineData("MANIFEST-../000001\n")]
    public void Current_rejects_malformed_bytes(string content)
    {
        using var fixture = new FileSystemFixture();
        using (IRandomAccessFile manifest = fixture.FileSystem.CreateFile(fixture.PathFor("MANIFEST-000001")))
        {
            manifest.FlushToDisk();
        }

        using (IRandomAccessFile file = fixture.FileSystem.CreateFile(fixture.PathFor("CURRENT")))
        {
            file.Write(Encoding.UTF8.GetBytes(content), 0);
        }

        StratumCorruptionException error = Assert.Throws<StratumCorruptionException>(() => CurrentFile.Read(fixture.FileSystem, fixture.DirectoryPath));
        Assert.Equal("CURRENT", error.FileName);
    }

    [Fact]
    public void Current_requires_existing_manifest_and_preserves_leading_zeroes()
    {
        using var fixture = new FileSystemFixture();
        const string Name = "MANIFEST-0000000000000000000000001";
        using (IRandomAccessFile file = fixture.FileSystem.CreateFile(fixture.PathFor("CURRENT")))
        {
            file.Write(Encoding.ASCII.GetBytes(Name + "\n"), 0);
        }

        Assert.Throws<StratumCorruptionException>(() => CurrentFile.Read(fixture.FileSystem, fixture.DirectoryPath));
        using (fixture.FileSystem.CreateFile(fixture.PathFor(Name)))
        {
            Assert.True(fixture.FileSystem.FileExists(fixture.PathFor(Name)));
        }

        Assert.Equal(Name, CurrentFile.Read(fixture.FileSystem, fixture.DirectoryPath));
    }
}
