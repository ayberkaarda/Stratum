using System.Text;
using Stratum.Engine.IO;
using Stratum.Engine.MemTable;
using Stratum.Engine.Primitives.Comparers;
using Stratum.Engine.Read;
using Stratum.Engine.Version;
using Stratum.Engine.Wal;


namespace Stratum.Engine.Tests.Version;

public sealed class VersionSetTests(ITestOutputHelper output)
{
    internal const string DirectoryName = "version-db";

    internal static MemTableSegment Segment(ulong number) => new(new SkipListMemTable(InternalKeyComparer.Bytewise, 17), number);

    internal static VersionSet Running(InMemoryFileSystem fs, long roll = VersionSet.DefaultManifestRollBytes)
    {
        fs.CreateDirectory(DirectoryName);
        var versions = VersionSet.CreateEmpty(fs, DirectoryName, new StratumOptions(), roll);
        ulong wal = versions.AllocateFileNumber();
        versions.ApplyRecovered(new VersionEdit { LogNumber = wal });
        versions.WriteSnapshotManifest();
        versions.Start(Segment(wal), [], 0);
        return versions;
    }

    [Fact]
    public void RoundTripRetainsFilesPointersAndHighWaterMark()
    {
        var fs = new InMemoryFileSystem();
        using (VersionSet versions = Running(fs))
        {
            versions.PublishVisibleSequence(100);
            for (int i = 0; i < 7; i++)
            {
                ulong number = versions.AllocatePendingFileNumber();
                var edit = new VersionEdit();
                edit.AddNewFile(i, VersionTestKeys.File(number, "a", "z"));
                edit.SetCompactPointer(i, VersionTestKeys.Key("m"));
                versions.LogAndApply(edit, null);
                versions.ReleasePendingFileNumber(number);
            }
            Assert.Equal(100UL, versions.LastSequence);
            Assert.Equal(7, versions.Describe().Files.Count);
            using IRandomAccessFile current = fs.OpenFile(Path.Combine(DirectoryName, "CURRENT"));
            byte[] text = new byte[(int)current.Length];
            Assert.Equal(text.Length, current.Read(text, 0));
            Assert.Equal(DatabaseFileNames.Manifest((long)versions.ManifestNumber) + "\n", Encoding.ASCII.GetString(text));
        }
        fs.Crash();
        fs.ClearBoundaries();
        using var recovered = VersionSet.Recover(fs, DirectoryName, new StratumOptions());
        Assert.DoesNotContain(fs.Boundaries, b => b.Operation is FileSystemOperation.Write or FileSystemOperation.Create);
        Assert.Equal(7, recovered.CurrentVersion.TotalFileCount);
        Assert.Equal(7, recovered.Describe().CompactPointers.Count);
        Assert.Equal(100UL, recovered.LastSequence);
        ulong oldManifest = recovered.ManifestNumber;
        recovered.WriteSnapshotManifest();
        Assert.True(recovered.ManifestNumber > oldManifest);
        Assert.Equal(recovered.ManifestNumber + 2, recovered.NextFileNumber);
    }

    [Fact]
    public void FlushPublishesRemovalAndTableTogetherAndKeepsPinnedVersions()
    {
        var fs = new InMemoryFileSystem();
        using VersionSet versions = Running(fs);
        MemTableSegment oldest = versions.CurrentView.Active;
        versions.InstallActiveMemTable(Segment(versions.AllocateFileNumber()));
        MemTableSegment middle = versions.CurrentView.Active;
        versions.InstallActiveMemTable(Segment(versions.AllocateFileNumber()));
        ReadView pinned = versions.AcquireView();
        ulong id = versions.CurrentVersion.Id;
        ulong number = versions.AllocatePendingFileNumber();
        var edit = new VersionEdit(); edit.AddNewFile(0, VersionTestKeys.File(number, "a", "z"));
        versions.PublishVisibleSequence(50);
        versions.LogAndApply(edit, oldest);
        Assert.Equal(middle.WalNumber, versions.LogNumber);
        Assert.Single(versions.CurrentView.Immutables.ToArray());
        Assert.Equal(2, pinned.Immutables.Length);
        Assert.True(versions.CurrentVersion.Id > id);
        Assert.Equal(2, versions.LiveVersionCount);
        pinned.Release();
        Assert.Equal(1, versions.LiveVersionCount);
        versions.LogAndApply(new VersionEdit(), middle);
        Assert.Equal(versions.CurrentView.Active.WalNumber, versions.LogNumber);
        versions.LogAndApply(new VersionEdit(), null);
        Assert.Equal(50UL, versions.LastSequence);
        versions.ReleasePendingFileNumber(number);
    }

    [Fact]
    public void RejectsInvalidEditsWithoutPublication()
    {
        var fs = new InMemoryFileSystem(); using VersionSet versions = Running(fs);
        LsmVersion before = versions.CurrentVersion;
        Assert.Throws<ArgumentException>(() => versions.LogAndApply(new VersionEdit { LogNumber = 1 }, null));
        Assert.Throws<ArgumentException>(() => versions.LogAndApply(new VersionEdit { LastSequence = 1 }, null));
        Assert.Throws<ArgumentException>(() => versions.LogAndApply(new VersionEdit { NextFileNumber = 10 }, null));
        Assert.Throws<ArgumentException>(() => versions.LogAndApply(new VersionEdit { ComparerName = "other" }, null));
        Assert.Throws<ArgumentException>(() => versions.LogAndApply(new VersionEdit { PrefixExtractorName = "other" }, null));
        Assert.Throws<ArgumentException>(() => versions.LogAndApply(new VersionEdit { IsSnapshot = true }, null));
        Assert.Throws<ArgumentException>(() => versions.LogAndApply(new VersionEdit(), versions.CurrentView.Active));
        var deleted = new VersionEdit(); deleted.AddDeletedFile(0, 999);
        Assert.Throws<InvalidOperationException>(() => versions.LogAndApply(deleted, null));
        Assert.Throws<ArgumentException>(() => versions.InstallActiveMemTable(versions.CurrentView.Active));
        Assert.Same(before, versions.CurrentVersion);
        ulong number = versions.AllocateFileNumber();
        var added = new VersionEdit(); added.AddNewFile(0, VersionTestKeys.File(number, "a", "z"));
        versions.LogAndApply(added, null);
        Assert.Throws<InvalidOperationException>(() => versions.LogAndApply(added, null));
        Assert.Throws<InvalidOperationException>(() => versions.ApplyRecovered(new VersionEdit()));
        Assert.Throws<InvalidOperationException>(() => versions.Start(Segment(20), [], 0));
    }

    [Theory]
    [InlineData((int)FileSystemOperation.Write)]
    [InlineData((int)FileSystemOperation.Flush)]
    public void ManifestFailureStopsFurtherMutations(int operation)
    {
        var fs = new InMemoryFileSystem(); using VersionSet versions = Running(fs);
        ReadView before = versions.CurrentView;
        LsmVersion versionBefore = versions.CurrentVersion;
        int liveBefore = versions.LiveVersionCount;
        fs.InjectFault((FileSystemOperation)operation);
        Assert.Throws<IOException>(() => versions.LogAndApply(new VersionEdit(), null));
        Assert.Same(before, versions.CurrentView);
        Assert.Same(versionBefore, versions.CurrentVersion);
        Assert.Equal(liveBefore, versions.LiveVersionCount);
        Assert.NotNull(versions.Failure);
        Assert.Equal(StratumErrorCode.BackgroundFailure,
            Assert.Throws<StratumException>(() => versions.LogAndApply(new VersionEdit(), null)).Code);
        Assert.Throws<StratumException>(() => versions.AllocatePendingFileNumber());
        ReadView view = versions.AcquireView(); view.Release();
    }

    [Fact]
    public void RandomEditsAgreeWithModelAcrossRollsAndReopen()
    {
        const int Seed = 482719;
        output.WriteLine($"Seed: {Seed}");
        var random = new Random(Seed); var fs = new InMemoryFileSystem();
        var expected = new SortedSet<ulong>();
        using (VersionSet versions = Running(fs, 512))
        {
            for (int i = 0; i < 350; i++)
            {
                var edit = new VersionEdit();
                if (expected.Count > 0 && random.Next(3) == 0)
                { ulong number = expected.Min; edit.AddDeletedFile(0, number); expected.Remove(number); }
                else
                {
                    ulong number = versions.AllocateFileNumber(); expected.Add(number);
                    edit.AddNewFile(0, VersionTestKeys.File(number, "a", "z"));
                }
                edit.SetCompactPointer(random.Next(7), VersionTestKeys.Key($"key{i:D4}"));
                versions.PublishVisibleSequence((ulong)i);
                versions.LogAndApply(edit, null);
                Assert.Equal(expected, versions.CurrentVersion.GetFiles(0).ToArray().Select(f => f.Number));
            }
        }
        fs.Crash(); using var recovered = VersionSet.Recover(fs, DirectoryName, new StratumOptions());
        Assert.Equal(expected, recovered.CurrentVersion.GetFiles(0).ToArray().Select(f => f.Number));
        Assert.Equal(349UL, recovered.LastSequence);
    }

    [Fact]
    public async Task ConcurrentAcquisitionRetainsViewsAndMonotonicCeilings()
    {
        const int Seed = 2917; output.WriteLine($"Seed: {Seed}");
        var random = new Random(Seed);
        var fs = new InMemoryFileSystem(); using VersionSet versions = Running(fs);
        Task[] readers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            ulong previous = 0;
            for (int i = 0; i < 3000; i++)
            {
                ReadView view = versions.AcquireView();
                Assert.True(view.ReferenceCount > 0);
                Assert.True(view.Ceiling >= previous); previous = view.Ceiling; view.Release();
            }
        })).ToArray();
        for (ulong i = 1; i <= 100; i++)
        {
            versions.PublishVisibleSequence(i);
            if (random.Next(3) == 0) { versions.LogAndApply(new VersionEdit(), null); }
            else
            {
                MemTableSegment old = versions.CurrentView.Active;
                versions.InstallActiveMemTable(Segment(versions.AllocateFileNumber()));
                versions.LogAndApply(new VersionEdit(), old);
            }
        }
        await Task.WhenAll(readers);
        Assert.Equal(1, versions.LiveVersionCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CrashAtEveryManifestAndCurrentBoundary(bool roll)
    {
        var baseline = new InMemoryFileSystem();
        using VersionSet initial = Running(baseline, roll ? 1 : VersionSet.DefaultManifestRollBytes);
        baseline.ClearBoundaries(); initial.PublishVisibleSequence(2); initial.LogAndApply(new VersionEdit(), null);
        FileSystemBoundary[] boundaries = baseline.Boundaries;
        int durableIndex = Array.FindIndex(boundaries, b => b.Operation == FileSystemOperation.Flush && b.Timing == FaultTiming.After);
        foreach (FileSystemOperation operation in new[] { FileSystemOperation.Create, FileSystemOperation.Write,
            FileSystemOperation.Flush, FileSystemOperation.SyncDirectory, FileSystemOperation.Rename })
        {
            foreach (FaultTiming timing in Enum.GetValues<FaultTiming>())
            {
                int count = boundaries.Count(b => b.Operation == operation && b.Timing == timing);
                for (int occurrence = 1; occurrence <= count; occurrence++)
                {
                    var fs = new InMemoryFileSystem(); using VersionSet versions = Running(fs, roll ? 1 : VersionSet.DefaultManifestRollBytes);
                    versions.PublishVisibleSequence(2);
                    fs.InjectFault(operation, occurrence, timing, crash: true);
                    Assert.Throws<SimulatedCrashException>(() => versions.LogAndApply(new VersionEdit(), null));
                    Assert.NotNull(versions.Failure);
                    fs.ClearFault();
                    using var recovered = VersionSet.Recover(fs, DirectoryName, new StratumOptions());
                    int seen = 0;
                    int crashIndex = Array.FindIndex(boundaries, b => b.Operation == operation && b.Timing == timing && ++seen == occurrence);
                    Assert.Equal(crashIndex >= durableIndex ? 2UL : 0UL, recovered.LastSequence);
                }
            }
        }
    }

    [Fact]
    public void SnapshotSyncsManifestAndDirectoryBeforeCreatingCurrentStagingFile()
    {
        var fs = new InMemoryFileSystem(); using VersionSet versions = Running(fs);
        fs.ClearBoundaries();
        versions.WriteSnapshotManifest();
        FileSystemBoundary[] boundaries = fs.Boundaries;
        int manifestSync = Array.FindIndex(boundaries, b => b.Operation == FileSystemOperation.Flush
            && b.Timing == FaultTiming.After && Path.GetFileName(b.Path).StartsWith("MANIFEST-", StringComparison.Ordinal));
        int directorySync = Array.FindIndex(boundaries, manifestSync + 1, b => b.Operation == FileSystemOperation.SyncDirectory
            && b.Timing == FaultTiming.After);
        int stagingCreate = Array.FindIndex(boundaries, b => b.Operation == FileSystemOperation.Create
            && b.Timing == FaultTiming.Before && b.Path.EndsWith(".dbtmp", StringComparison.Ordinal));
        Assert.True(manifestSync >= 0 && directorySync > manifestSync && stagingCreate > directorySync);
    }

    [Fact]
    public void RollFailureAfterCommitLeavesPublishedEditDurable()
    {
        var fs = new InMemoryFileSystem(); using VersionSet versions = Running(fs, 1);
        ulong number = versions.AllocateFileNumber();
        var edit = new VersionEdit(); edit.AddNewFile(0, VersionTestKeys.File(number, "a", "z"));
        fs.InjectFault(FileSystemOperation.Create);
        Assert.Throws<IOException>(() => versions.LogAndApply(edit, null));
        Assert.NotNull(versions.Failure);
        Assert.True(versions.CurrentVersion.ContainsFile(0, number));
        fs.ClearFault();
        using var recovered = VersionSet.Recover(fs, DirectoryName, new StratumOptions());
        Assert.True(recovered.CurrentVersion.ContainsFile(0, number));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReleaseNotificationRunsOnWorkerOutsideReleasingThreadsLocks(bool holdMetadataLock)
    {
        var fs = new InMemoryFileSystem(); using VersionSet versions = Running(fs);
        ReadView pinned = versions.AcquireView();
        LsmVersion retired = versions.CurrentVersion;
        versions.LogAndApply(new VersionEdit(), null);
        var notified = new TaskCompletionSource<(bool Inline, bool HoldsLock)>(TaskCreationOptions.RunContinuationsAsynchronously);
        int releasingThread = Environment.CurrentManagedThreadId;
        int releasing = 1;
        versions.SetObsoleteFileListener(() =>
        {
            if (retired.ReferenceCount == 0)
            {
                bool inline = Environment.CurrentManagedThreadId == releasingThread && Volatile.Read(ref releasing) != 0;
                notified.TrySetResult((inline, versions.MetadataLock.IsHeldByCurrentThread));
            }
        });
        if (holdMetadataLock) { lock (versions.MetadataLock) { pinned.Release(); } }
        else { pinned.Release(); }
        Volatile.Write(ref releasing, 0);
        (bool inline, bool holdsLock) = await notified.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.False(inline);
        Assert.False(holdsLock);
    }

    [Fact]
    public void OpeningAndRecoveryApiValidation()
    {
        var fs = new InMemoryFileSystem(); fs.CreateDirectory(DirectoryName);
        using var versions = VersionSet.CreateEmpty(fs, DirectoryName, new StratumOptions());
        Assert.Equal(0UL, versions.ManifestNumber); Assert.Equal(1UL, versions.NextFileNumber);
        Assert.Throws<InvalidOperationException>(() => versions.AcquireView());
        Assert.Throws<InvalidOperationException>(() => versions.WriteSnapshotManifest());
        Assert.Throws<ArgumentException>(() => versions.ApplyRecovered(new VersionEdit { NextFileNumber = 7 }));
        Assert.Throws<ArgumentException>(() => versions.ApplyRecovered(new VersionEdit { LogNumber = 2, IsSnapshot = true }));
        versions.MarkFileNumberUsed(10); Assert.Equal(11UL, versions.AllocateFileNumber());
        versions.ApplyRecovered(new VersionEdit { LogNumber = 5, LastSequence = 100 });
        versions.ApplyRecovered(new VersionEdit { LastSequence = 2 }); Assert.Equal(100UL, versions.LastSequence);
        Assert.Throws<ArgumentException>(() => versions.ApplyRecovered(new VersionEdit { LogNumber = 4 }));
        versions.MarkFileNumberUsed(FileMetadata.MaxFileNumber);
        Assert.Throws<InvalidOperationException>(() => versions.AllocateFileNumber());
        versions.Dispose(); versions.Dispose();
        Assert.Throws<ObjectDisposedException>(() => versions.AllocateFileNumber());
    }
}


