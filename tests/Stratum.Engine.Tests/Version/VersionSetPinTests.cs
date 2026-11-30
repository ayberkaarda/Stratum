using Stratum.Engine.Cache;
using Stratum.Engine.Diagnostics;
using Stratum.Engine.IO;
using Stratum.Engine.Primitives.Comparers;
using Stratum.Engine.Version;

namespace Stratum.Engine.Tests.Version;

public sealed class VersionSetPinTests
{
    private static string FilePath(string name) => Path.Combine(VersionSetTests.DirectoryName, name);

    private static void Create(InMemoryFileSystem fs, string name)
    {
        using IRandomAccessFile file = fs.CreateFile(FilePath(name));
        file.Write(new byte[] { 1, 2, 3 }, 0);
        file.FlushToDisk();
        fs.SyncDirectory(VersionSetTests.DirectoryName);
    }

    [Fact]
    public void PinnedNumbers_AreNeverObsoleteAndAreReportedAsPending()
    {
        var fs = new InMemoryFileSystem();
        using VersionSet versions = VersionSetTests.Running(fs);
        ulong oldManifest = versions.ManifestNumber;
        versions.WriteSnapshotManifest();

        Assert.True(versions.IsObsolete(DatabaseFileKind.Table, 90));
        Assert.True(versions.IsObsolete(DatabaseFileKind.Manifest, oldManifest));
        using (FilePin pin = versions.PinFiles([90, oldManifest]))
        {
            Assert.Equal([90UL, oldManifest], pin.Numbers);
            Assert.False(versions.IsObsolete(DatabaseFileKind.Table, 90));
            Assert.False(versions.IsObsolete(DatabaseFileKind.Manifest, oldManifest));
            HashSet<ulong> live = [];
            HashSet<ulong> pending = [];
            versions.CaptureLiveFiles(live, pending, out _, out _);
            Assert.Contains(90UL, pending);
            Assert.Contains(oldManifest, pending);
        }

        Assert.True(versions.IsObsolete(DatabaseFileKind.Table, 90));
        Assert.True(versions.IsObsolete(DatabaseFileKind.Manifest, oldManifest));
    }

    [Fact]
    public void Pins_NestAndDisposeOnce()
    {
        var fs = new InMemoryFileSystem();
        using VersionSet versions = VersionSetTests.Running(fs);
        int requests = 0;
        versions.SetObsoleteFileListener(() => Interlocked.Increment(ref requests));

        FilePin first = versions.PinFiles([7, 7]);
        FilePin second = versions.PinFiles([7]);
        first.Dispose();
        Assert.True(first.IsDisposed);
        Assert.False(versions.IsObsolete(DatabaseFileKind.Table, 7));
        first.Dispose();
        Assert.False(versions.IsObsolete(DatabaseFileKind.Table, 7));
        second.Dispose();
        Assert.True(versions.IsObsolete(DatabaseFileKind.Table, 7));
        Assert.Equal(2, requests);
    }

    [Fact]
    public void Pin_UnderMetadataLockAndAfterDisposal_Succeeds()
    {
        var fs = new InMemoryFileSystem();
        VersionSet versions = VersionSetTests.Running(fs);
        FilePin pin;
        lock (versions.MetadataLock)
        {
            pin = versions.PinFiles([versions.ManifestNumber]);
        }

        versions.Dispose();
        using FilePin late = versions.PinFiles([3]);
        pin.Dispose();
        Assert.True(pin.IsDisposed);
    }

    [Fact]
    public async Task Collector_KeepsPinnedFilesUntilThePinIsReleased()
    {
        var fs = new InMemoryFileSystem();
        using VersionSet versions = VersionSetTests.Running(fs);
        using var cache = new TableCache(fs, VersionSetTests.DirectoryName, 10, InternalKeyComparer.Bytewise, null, null);
        Create(fs, "000090.sst");
        ulong oldManifest = versions.ManifestNumber;
        versions.WriteSnapshotManifest();
        string oldManifestName = DatabaseFileNames.Manifest((long)oldManifest);
        FilePin pin = versions.PinFiles([90, oldManifest]);
        await using var collector = new ObsoleteFileCollector(fs, VersionSetTests.DirectoryName, versions, cache,
            new NullSink(), TimeProvider.System, manualCollection: true);

        collector.CollectNow();
        Assert.True(fs.FileExists(FilePath("000090.sst")));
        Assert.True(fs.FileExists(FilePath(oldManifestName)));

        pin.Dispose();
        collector.CollectNow();
        Assert.False(fs.FileExists(FilePath("000090.sst")));
        Assert.False(fs.FileExists(FilePath(oldManifestName)));
    }

    [Fact]
    public void ManifestBoundary_TracksAppendedLength()
    {
        var fs = new InMemoryFileSystem();
        using VersionSet versions = VersionSetTests.Running(fs);

        Assert.True(versions.TryCaptureManifestBoundary(out ulong number, out long length));
        Assert.Equal(versions.ManifestNumber, number);
        using (IRandomAccessFile manifest = fs.OpenFile(FilePath(DatabaseFileNames.Manifest((long)number))))
        {
            Assert.Equal(manifest.Length, length);
        }

        ulong table = versions.AllocatePendingFileNumber();
        var add = new VersionEdit();
        add.AddNewFile(0, VersionTestKeys.File(table, "a", "z"));
        versions.LogAndApply(add, null);
        versions.ReleasePendingFileNumber(table);

        Assert.True(versions.TryCaptureManifestBoundary(out ulong after, out long grown));
        Assert.Equal(number, after);
        Assert.True(grown > length);
    }

    [Fact]
    public void ManifestBoundary_WithoutWritableManifest_ReturnsFalse()
    {
        var fs = new InMemoryFileSystem();
        fs.CreateDirectory(VersionSetTests.DirectoryName);
        using var versions = VersionSet.CreateEmpty(fs, VersionSetTests.DirectoryName, new StratumOptions());

        Assert.False(versions.TryCaptureManifestBoundary(out ulong number, out long length));
        Assert.Equal(0UL, number);
        Assert.Equal(0L, length);
    }

    private sealed class NullSink : IEngineEventSink
    {
        public void Publish(EngineEventKind kind, JobEventData? job = null, StallEventData? stall = null,
            WalRollEventData? walRoll = null, ErrorEventData? error = null)
        {
            Assert.NotEqual(EngineEventKind.BackgroundError, kind);
        }
    }
}
