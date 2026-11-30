using Stratum.Engine.Compaction;
using Stratum.Engine.IO;
using Stratum.Engine.Read;
using Stratum.Engine.Version;

namespace Stratum.Engine.Tests.Compaction;

/// <summary>
/// Crash injection at every create, write, flush and directory-sync boundary of a flush and of a compaction, run on
/// the production version set. After recovering the manifest and replaying every WAL segment at or above the
/// recovered LogNumber through the production replay, either the old or the new version is visible, every referenced
/// table and WAL exists and is readable, and the visible data equals every acknowledged batch, whole.
/// </summary>
public sealed class CrashConsistencyTests
{
    private static readonly FileSystemOperation[] SyncPoints =
    [
        FileSystemOperation.Create, FileSystemOperation.Write, FileSystemOperation.Flush, FileSystemOperation.SyncDirectory,
    ];

    private static readonly StratumOptions Options = new()
    {
        Compression = BlockCompression.None,
        DataBlockBytes = 256,
        TargetFileBytes = 1024,
        L0CompactionTrigger = 2,
        L0SlowdownTrigger = 3,
        L0StopTrigger = 4,
    };

    private static List<Entry> Range(string prefix, int count, ulong firstSequence, string value)
    {
        var entries = new List<Entry>();
        for (int index = 0; index < count; index++)
        {
            entries.Add(Entry.Put($"{prefix}{index:D3}", firstSequence + (ulong)index, value + new string('x', 40)));
        }

        return entries;
    }

    private abstract class Scenario
    {
        /// <summary>Every acknowledged entry: synced WAL batches and installed tables.</summary>
        public List<Entry> All { get; } = [];

        public abstract EngineEventKind Terminal { get; }

        public abstract ulong[] WalNumbers { get; }

        public abstract VersionSet Setup(CompactionTestKit kit);

        public abstract IAsyncDisposable[] Start(CompactionTestKit kit, VersionSet versions);

        public abstract bool IsNew(ulong logNumber, List<FileMetadata>[] levels);
    }

    /// <summary>An immutable MemTable replayed from a durable WAL of ten atomic batches is flushed.</summary>
    private sealed class FlushScenario : Scenario
    {
        public override EngineEventKind Terminal => EngineEventKind.FlushEnd;

        public override ulong[] WalNumbers => [80, 90];

        public override VersionSet Setup(CompactionTestKit kit)
        {
            All.Clear();
            var batches = new List<IReadOnlyList<Entry>>();
            ulong sequence = 1;
            for (int batch = 0; batch < 10; batch++)
            {
                var entries = new List<Entry>();
                for (int operation = 0; operation < 4; operation++)
                {
                    string key = $"f{(batch * 3 + operation * 7) % 25:D3}";
                    entries.Add(operation == 3 && batch % 3 == 0
                        ? Entry.Delete(key, sequence++)
                        : Entry.Put(key, sequence++, $"b{batch}o{operation}" + new string('x', 30)));
                }

                batches.Add(entries);
                All.AddRange(entries);
            }

            ProductionVersions.WriteWal(kit, 80, batches);
            ProductionVersions.WriteWal(kit, 90, []);
            ulong last = 0;
            MemTableSegment immutable = ProductionVersions.Replay(kit.FileSystem, kit, 80, ref last);
            Assert.Equal(sequence - 1, last);
            return ProductionVersions.Create(kit, kit.FileSystem, 80, CompactionTestKit.Segment(90), [immutable], last);
        }

        public override IAsyncDisposable[] Start(CompactionTestKit kit, VersionSet versions)
        {
            var compaction = new CompactionWorker(kit.Context(versions));
            return [new FlushWorker(kit.Context(versions), compaction), compaction];
        }

        public override bool IsNew(ulong logNumber, List<FileMetadata>[] levels)
        {
            bool installed = logNumber == 90;
            Assert.True(installed || logNumber == 80, $"LogNumber {logNumber}");
            Assert.Equal(installed ? 1 : 0, levels[0].Count);
            return installed;
        }
    }

    /// <summary>Two overlapping level-0 tables and a level-1 table are compacted into several level-1 outputs.</summary>
    private sealed class CompactionScenario : Scenario
    {
        public override EngineEventKind Terminal => EngineEventKind.CompactionEnd;

        public override ulong[] WalNumbers => [90];

        public override VersionSet Setup(CompactionTestKit kit)
        {
            All.Clear();
            List<Entry> older = Range("c", 30, 100, "old");
            List<Entry> newer = Range("c", 30, 200, "new");
            newer.Add(Entry.Delete("c005", 300));
            List<Entry> base1 = Range("c", 40, 1, "base");
            All.AddRange(older);
            All.AddRange(newer);
            All.AddRange(base1);
            ProductionVersions.WriteWal(kit, 90, []);
            return ProductionVersions.Create(kit, kit.FileSystem, 90, CompactionTestKit.Segment(90), [], 300,
                (0, kit.BuildTable(1, older)), (0, kit.BuildTable(2, newer)), (1, kit.BuildTable(3, base1)));
        }

        public override IAsyncDisposable[] Start(CompactionTestKit kit, VersionSet versions) =>
            [new CompactionWorker(kit.Context(versions))];

        public override bool IsNew(ulong logNumber, List<FileMetadata>[] levels)
        {
            Assert.Equal(90UL, logNumber);
            bool installed = levels[0].Count == 0;
            Assert.Equal(installed ? 0 : 2, levels[0].Count);
            Assert.True(installed ? levels[1].Count > 1 : levels[1].Exists(file => file.Number == 3));
            return installed;
        }
    }

    private static async Task<Dictionary<FileSystemOperation, int>> DryRunAsync(Scenario scenario)
    {
        using var kit = new CompactionTestKit(Options);
        using VersionSet versions = scenario.Setup(kit);
        kit.FileSystem.ClearBoundaries();
        await RunAsync(kit, scenario, versions);
        Assert.Equal(JobStatus.Succeeded, kit.Events.Of(scenario.Terminal)[0].Job!.Status);
        var counts = new Dictionary<FileSystemOperation, int>();
        foreach (FileSystemBoundary boundary in kit.FileSystem.Boundaries)
        {
            if (boundary.Timing == FaultTiming.Before && Array.IndexOf(SyncPoints, boundary.Operation) >= 0)
            {
                counts[boundary.Operation] = counts.GetValueOrDefault(boundary.Operation) + 1;
            }
        }

        return counts;
    }

    private static async Task RunAsync(CompactionTestKit kit, Scenario scenario, VersionSet versions)
    {
        IAsyncDisposable[] workers = scenario.Start(kit, versions);
        try
        {
            await kit.Events.WaitAsync(scenario.Terminal);
        }
        finally
        {
            foreach (IAsyncDisposable worker in workers)
            {
                await worker.DisposeAsync();
            }
        }
    }

    private static async Task CrashAtEveryBoundaryAsync(Scenario scenario)
    {
        Dictionary<FileSystemOperation, int> counts = await DryRunAsync(scenario);
        Assert.Equal(SyncPoints.Length, counts.Count);
        int oldOutcomes = 0;
        int newOutcomes = 0;
        foreach ((FileSystemOperation operation, int count) in counts)
        {
            for (int occurrence = 1; occurrence <= count; occurrence++)
            {
                foreach (FaultTiming timing in new[] { FaultTiming.Before, FaultTiming.After })
                {
                    string point = $"{operation} #{occurrence} {timing}";
                    using var kit = new CompactionTestKit(Options);
                    List<Entry> visible;
                    ulong logNumber;
                    List<FileMetadata>[] levels;
                    using (VersionSet versions = scenario.Setup(kit))
                    {
                        kit.FileSystem.InjectFault(operation, occurrence, timing, crash: true);
                        await RunAsync(kit, scenario, versions);
                        RecordedEvent end = kit.Events.Of(scenario.Terminal)[0];
                        Assert.True(end.Job!.Status == JobStatus.Failed, point);
                        Assert.IsType<SimulatedCrashException>(Assert.Single(kit.Failures));
                    }

                    visible = ProductionVersions.RecoverEntries(kit, scenario.WalNumbers, out logNumber, out levels);
                    if (scenario.IsNew(logNumber, levels))
                    {
                        newOutcomes++;
                    }
                    else
                    {
                        oldOutcomes++;
                    }

                    List<Entry> expected = ProductionVersions.Newest(scenario.All);
                    List<Entry> actual = ProductionVersions.Newest(visible);
                    Assert.True(expected.SequenceEqual(actual),
                        $"{point}: expected [{string.Join(", ", expected)}] but recovered [{string.Join(", ", actual)}]");
                }
            }
        }

        Assert.True(oldOutcomes > 0 && newOutcomes > 0, $"old {oldOutcomes}, new {newOutcomes}");
    }

    [Fact]
    public Task Flush_is_atomic_under_a_crash_at_every_sync_point() => CrashAtEveryBoundaryAsync(new FlushScenario());

    [Fact]
    public Task Compaction_is_atomic_under_a_crash_at_every_sync_point() =>
        CrashAtEveryBoundaryAsync(new CompactionScenario());
}
