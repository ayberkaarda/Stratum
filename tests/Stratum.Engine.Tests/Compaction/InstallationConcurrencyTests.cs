using Stratum.Engine.Compaction;
using Stratum.Engine.IO;
using Stratum.Engine.Read;
using Stratum.Engine.Version;

namespace Stratum.Engine.Tests.Compaction;

/// <summary>Flush and compaction installations that overlap each other or a MemTable rotation.</summary>
public sealed class InstallationConcurrencyTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static List<Entry> Range(string prefix, int count, ulong firstSequence)
    {
        var entries = new List<Entry>();
        for (int index = 0; index < count; index++)
        {
            entries.Add(Entry.Put($"{prefix}{index:D3}", firstSequence + (ulong)index, $"v{firstSequence + (ulong)index}"));
        }

        return entries;
    }

    private static (int, FileMetadata)[] Level0(CompactionTestKit kit)
    {
        var files = new (int, FileMetadata)[4];
        for (int file = 0; file < files.Length; file++)
        {
            files[file] = (0, kit.BuildTable((ulong)file + 1, Range("k", 10, 100 + (ulong)file * 10)));
        }

        return files;
    }

    [Fact]
    public async Task Rotation_during_a_flush_installation_survives_the_publication()
    {
        using var kit = new CompactionTestKit();
        MemTableSegment immutable = CompactionTestKit.Segment(80, [.. Range("a", 5, 1)]);
        MemTableSegment active = CompactionTestKit.Segment(90);
        MemTableSegment rotated = CompactionTestKit.Segment(95);
        using var versions = new TestVersionCoordinator(kit, active: active, immutables: [immutable]);
        versions.BeforeAppend = _ => versions.Rotate(rotated);
        await using var compaction = new CompactionWorker(kit.Context(versions));
        await using var flush = new FlushWorker(kit.Context(versions), compaction);

        await kit.Events.WaitAsync(EngineEventKind.FlushEnd);

        lock (versions.MetadataLock)
        {
            ReadView view = versions.CurrentView;
            Assert.Same(rotated, view.Active);
            Assert.Same(active, Assert.Single(view.Immutables.ToArray()));
            Assert.True(view.Version.ContainsFile(0, 100));
        }
    }

    [Fact]
    public async Task Overlapping_flush_and_compaction_installations_both_survive()
    {
        using var kit = new CompactionTestKit();
        MemTableSegment immutable = CompactionTestKit.Segment(80, [.. Range("k", 10, 500)]);
        using var versions = new TestVersionCoordinator(kit, TestVersionCoordinator.Levels(Level0(kit)),
            active: CompactionTestKit.Segment(90), immutables: [immutable]);
        int entered = 0;
        using var bothEntered = new ManualResetEventSlim();
        versions.EnteringLogAndApply = () =>
        {
            if (Interlocked.Increment(ref entered) == 2)
            {
                bothEntered.Set();
            }
        };
        versions.BeforeAppend = _ => Assert.True(bothEntered.Wait(TimeSpan.FromSeconds(30), Token));
        await using var compaction = new CompactionWorker(kit.Context(versions));
        await using var flush = new FlushWorker(kit.Context(versions), compaction);

        await kit.Events.WaitAsync(EngineEventKind.FlushEnd);
        await kit.Events.WaitAsync(EngineEventKind.CompactionEnd);

        Assert.All(kit.Events.Of(EngineEventKind.FlushEnd), e => Assert.Equal(JobStatus.Succeeded, e.Job!.Status));
        Assert.All(kit.Events.Of(EngineEventKind.CompactionEnd), e => Assert.Equal(JobStatus.Succeeded, e.Job!.Status));
        LsmVersion current = versions.CurrentVersion;
        FileMetadata flushed = Assert.Single(current.GetFiles(0).ToArray());
        Assert.Equal(Range("k", 10, 500), kit.ReadTable(flushed.Number));
        Assert.Equal(Range("k", 10, 130), kit.ReadLevel(current, 1));
        Assert.Equal(2, versions.Edits.Count);
        RecoveredState recovered = TestVersionCoordinator.Recover(kit.FileSystem, kit.Directory);
        Assert.True(recovered.Contains(0, flushed.Number));
        Assert.Equal(current.GetFileCount(1), recovered.Levels[1].Count);
    }

    [Fact]
    public async Task Overlapping_installations_on_the_production_version_set_both_survive_recovery()
    {
        using var kit = new CompactionTestKit();
        ProductionVersions.WriteWal(kit, 80, [Range("k", 10, 500)]);
        ProductionVersions.WriteWal(kit, 90, []);
        ulong last = 0;
        MemTableSegment immutable = ProductionVersions.Replay(kit.FileSystem, kit, 80, ref last);
        var hooks = new HookFileSystem(kit.FileSystem);
        using VersionSet versions = ProductionVersions.Create(kit, hooks, 80, CompactionTestKit.Segment(90), [immutable],
            last, Level0(kit));
        int tableSyncs = 0;
        int manifestWrites = 0;
        using var released = new ManualResetEventSlim();
        hooks.Before = (operation, path) =>
        {
            if (operation == FileSystemOperation.SyncDirectory && Interlocked.Increment(ref tableSyncs) == 2)
            {
                released.Set();
            }
            else if (operation == FileSystemOperation.Write && path.Contains("MANIFEST", StringComparison.Ordinal)
                && Interlocked.Increment(ref manifestWrites) == 1)
            {
                Assert.True(released.Wait(TimeSpan.FromSeconds(30), Token));
            }
        };
        await using (var compaction = new CompactionWorker(kit.Context(versions, fileSystem: hooks)))
        await using (var flush = new FlushWorker(kit.Context(versions, fileSystem: hooks), compaction))
        {
            await kit.Events.WaitAsync(EngineEventKind.FlushEnd);
            await kit.Events.WaitAsync(EngineEventKind.CompactionEnd);
        }

        Assert.Empty(kit.Failures);
        List<Entry> visible = ProductionVersions.RecoverEntries(kit, [80, 90], out ulong logNumber, out List<FileMetadata>[] levels);
        Assert.Equal(90UL, logNumber);
        Assert.Single(levels[0]);
        Assert.NotEmpty(levels[1]);
        Assert.Equal(ProductionVersions.Newest(Range("k", 10, 500)), ProductionVersions.Newest(visible));
        Assert.Equal(Range("k", 10, 130), kit.ReadLevel(versions.CurrentVersion, 1));
    }
}
