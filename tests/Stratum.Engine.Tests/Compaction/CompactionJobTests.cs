using Stratum.Engine.Compaction;
using Stratum.Engine.IO;
using Stratum.Engine.Version;
using static Stratum.Engine.Tests.Version.VersionTestKeys;

namespace Stratum.Engine.Tests.Compaction;

public sealed class CompactionJobTests
{
    private const int PropertySeed = 20261130;

    private static IReadOnlyList<FileMetadata> Execute(CompactionTestKit kit, TestVersionCoordinator versions,
        CompactionPlan plan, ulong boundary, CancellationToken? ct = null)
    {
        var picker = new CompactionPicker(kit.Options, kit.Comparer);
        return CompactionJob.Execute(kit.Context(versions), versions.CurrentVersion, plan, boundary,
            picker.MaxGrandparentOverlapBytes, ct ?? TestContext.Current.CancellationToken);
    }

    private static CompactionPlan PickRange(CompactionTestKit kit, TestVersionCoordinator versions, int level) =>
        new CompactionPicker(kit.Options, kit.Comparer).PickRange(versions.CurrentVersion, level, [], [])!;

    private static List<Entry> Survivors(CompactionTestKit kit, IReadOnlyList<FileMetadata> outputs)
    {
        var entries = new List<Entry>();
        foreach (FileMetadata output in outputs)
        {
            entries.AddRange(kit.ReadTable(output.Number));
        }

        return entries;
    }

    /// <summary>The retention rule of ARCHITECTURE.md 7 applied to a sorted entry list.</summary>
    private static List<Entry> Model(List<Entry> entries, ulong boundary, Func<string, bool> deeperMayContain)
    {
        entries.Sort(CompactionTestKit.CompareEntries);
        var kept = new List<Entry>();
        string? run = null;
        bool keptAtOrBelow = false;
        foreach (Entry entry in entries)
        {
            if (entry.Key != run)
            {
                run = entry.Key;
                keptAtOrBelow = false;
            }

            if (entry.Sequence > boundary)
            {
                kept.Add(entry);
            }
            else if (!keptAtOrBelow)
            {
                keptAtOrBelow = true;
                if (entry.Type != Stratum.EntryType.Delete || deeperMayContain(entry.Key))
                {
                    kept.Add(entry);
                }
            }
        }

        return kept;
    }

    [Fact]
    public void Merge_matches_the_retention_model_at_every_boundary()
    {
        var random = new Random(PropertySeed);
        var upper = new List<Entry>();
        var lower = new List<Entry>();
        var deep = new List<Entry>();
        var all = new List<Entry>();
        ulong sequence = 1;
        for (int key = 0; key < 40; key++)
        {
            string name = $"k{key:D2}";
            if (key is >= 15 and < 25)
            {
                deep.Add(Entry.Put(name, sequence++, "deep"));
            }

            int versions = random.Next(1, 6);
            for (int version = 0; version < versions; version++)
            {
                Entry entry = random.Next(10) < 3
                    ? Entry.Delete(name, sequence++)
                    : Entry.Put(name, sequence++, $"v{random.Next(1000)}{new string('x', random.Next(40))}");
                (version < versions / 2 ? lower : upper).Add(entry);
                all.Add(entry);
            }
        }

        ulong maxSequence = sequence;
        for (ulong boundary = 0; boundary <= maxSequence; boundary++)
        {
            using var kit = new CompactionTestKit(new StratumOptions
            {
                Compression = BlockCompression.None,
                DataBlockBytes = 128,
                TargetFileBytes = 512,
            });
            var levels = new List<(int, FileMetadata)> { (1, kit.BuildTable(1, upper)), (2, kit.BuildTable(2, lower)) };
            levels.Add((3, kit.BuildTable(3, deep)));
            using var versions = new TestVersionCoordinator(kit, TestVersionCoordinator.Levels([.. levels]));

            IReadOnlyList<FileMetadata> outputs = Execute(kit, versions, PickRange(kit, versions, 1), boundary);

            List<Entry> expected = Model([.. all], boundary, key => string.CompareOrdinal(key, "k15") >= 0
                && string.CompareOrdinal(key, "k24") <= 0);
            List<Entry> actual = Survivors(kit, outputs);
            Assert.True(expected.SequenceEqual(actual),
                $"seed {PropertySeed}, boundary {boundary}: expected [{string.Join(", ", expected)}] but got [{string.Join(", ", actual)}]");
            for (int index = 1; index < outputs.Count; index++)
            {
                Assert.True(kit.Comparer.UserComparer.Compare(outputs[index - 1].LargestUserKey, outputs[index].SmallestUserKey) < 0,
                    $"seed {PropertySeed}, boundary {boundary}: outputs {index - 1} and {index} share a user key");
            }

            LsmVersion installed = versions.CurrentVersion;
            Assert.Equal(0, installed.GetFileCount(1));
            Assert.Equal(outputs.Count, installed.GetFileCount(2));
            Assert.True(installed.ContainsFile(3, 3));
            Assert.Equal(0, versions.PendingCount);
        }
    }

    [Fact]
    public void Hidden_versions_are_dropped_and_versions_above_the_boundary_kept()
    {
        using var kit = new CompactionTestKit();
        using var versions = new TestVersionCoordinator(kit, TestVersionCoordinator.Levels(
            (1, kit.BuildTable(1, [Entry.Put("a", 10, "a10"), Entry.Put("a", 8, "a8"), Entry.Put("b", 4, "b4")])),
            (2, kit.BuildTable(2, [Entry.Put("a", 5, "a5"), Entry.Put("a", 3, "a3"), Entry.Put("b", 2, "b2")]))));

        IReadOnlyList<FileMetadata> outputs = Execute(kit, versions, PickRange(kit, versions, 1), 9);

        Assert.Equal([Entry.Put("a", 10, "a10"), Entry.Put("a", 8, "a8"), Entry.Put("b", 4, "b4")], Survivors(kit, outputs));
        Assert.Equal(4UL, Assert.Single(outputs).SmallestSequence);
    }

    [Fact]
    public void Tombstone_at_the_boundary_is_dropped_with_hidden_versions_when_no_deeper_level_may_contain_it()
    {
        using var kit = new CompactionTestKit();
        using var versions = new TestVersionCoordinator(kit, TestVersionCoordinator.Levels(
            (0, kit.BuildTable(1, [Entry.Delete("a", 9), Entry.Put("b", 7, "b7"), Entry.Delete("c", 12)])),
            (1, kit.BuildTable(2, [Entry.Put("a", 4, "a4"), Entry.Put("c", 3, "c3")])),
            (2, File(3, "x", "z"))));

        IReadOnlyList<FileMetadata> outputs = Execute(kit, versions, PickRange(kit, versions, 0), 10);

        Assert.Equal([Entry.Put("b", 7, "b7"), Entry.Delete("c", 12), Entry.Put("c", 3, "c3")], Survivors(kit, outputs));
    }

    [Fact]
    public void Tombstone_is_kept_when_a_deeper_level_may_contain_the_key()
    {
        using var kit = new CompactionTestKit();
        using var versions = new TestVersionCoordinator(kit, TestVersionCoordinator.Levels(
            (0, kit.BuildTable(1, [Entry.Delete("a", 9), Entry.Delete("m", 8)])),
            (1, kit.BuildTable(2, [Entry.Put("a", 4, "a4"), Entry.Put("m", 3, "m3")])),
            (2, File(3, "a", "c")),
            (6, File(4, "l", "n"))));

        IReadOnlyList<FileMetadata> outputs = Execute(kit, versions, PickRange(kit, versions, 0), 100);

        Assert.Equal([Entry.Delete("a", 9), Entry.Delete("m", 8)], Survivors(kit, outputs));
    }

    [Fact]
    public void All_entries_dropped_installs_an_edit_without_outputs_or_directory_sync()
    {
        using var kit = new CompactionTestKit();
        using var versions = new TestVersionCoordinator(kit, TestVersionCoordinator.Levels(
            (1, kit.BuildTable(1, [Entry.Delete("a", 9)])),
            (2, kit.BuildTable(2, [Entry.Put("a", 4, "a4")]))));
        kit.FileSystem.ClearBoundaries();

        IReadOnlyList<FileMetadata> outputs = Execute(kit, versions, PickRange(kit, versions, 1), 100);

        Assert.Empty(outputs);
        Assert.Equal(0, versions.CurrentVersion.TotalFileCount);
        Assert.DoesNotContain(kit.FileSystem.Boundaries, b => b.Operation is FileSystemOperation.SyncDirectory or FileSystemOperation.Create);
        VersionEdit edit = Assert.Single(versions.Edits);
        Assert.Equal([new DeletedFileEntry(1, 1), new DeletedFileEntry(2, 2)], edit.DeletedFiles);
        Assert.Empty(edit.NewFiles);
        Assert.Equal(1, Assert.Single(edit.CompactPointers).Level);
    }

    [Fact]
    public void Outputs_are_cut_at_the_target_size_at_user_key_boundaries()
    {
        using var kit = new CompactionTestKit(new StratumOptions
        {
            Compression = BlockCompression.None,
            DataBlockBytes = 256,
            TargetFileBytes = 2048,
        });
        var entries = new List<Entry>();
        for (int index = 0; index < 200; index++)
        {
            entries.Add(Entry.Put($"key{index:D4}", (ulong)index + 1, new string('v', 50)));
        }

        var older = new List<Entry> { Entry.Put("key0000", 500, "older") };
        using var versions = new TestVersionCoordinator(kit, TestVersionCoordinator.Levels(
            (1, kit.BuildTable(1, entries)), (2, kit.BuildTable(2, older))));

        IReadOnlyList<FileMetadata> outputs = Execute(kit, versions, PickRange(kit, versions, 1), 0);
        entries.AddRange(older);

        Assert.True(outputs.Count > 3);
        for (int index = 0; index < outputs.Count - 1; index++)
        {
            Assert.True(outputs[index].Size >= kit.Options.TargetFileBytes, $"output {index} is {outputs[index].Size} bytes");
            Assert.True(outputs[index].Size < kit.Options.TargetFileBytes + 1024, $"output {index} is {outputs[index].Size} bytes");
        }

        entries.Sort(CompactionTestKit.CompareEntries);
        Assert.Equal(entries, Survivors(kit, outputs));
    }

    [Fact]
    public void A_single_key_run_larger_than_the_target_is_never_split()
    {
        using var kit = new CompactionTestKit(new StratumOptions
        {
            Compression = BlockCompression.None,
            DataBlockBytes = 256,
            TargetFileBytes = 1024,
        });
        var entries = new List<Entry>();
        ulong sequence = 1;
        for (int index = 0; index < 30; index++)
        {
            entries.Add(Entry.Put($"a{index:D2}", sequence++, new string('a', 60)));
        }

        for (int index = 0; index < 100; index++)
        {
            entries.Add(Entry.Put("big", sequence++, new string('b', 100)));
        }

        for (int index = 0; index < 30; index++)
        {
            entries.Add(Entry.Put($"c{index:D2}", sequence++, new string('c', 60)));
        }

        using var versions = new TestVersionCoordinator(kit, TestVersionCoordinator.Levels(
            (1, kit.BuildTable(1, entries)), (2, kit.BuildTable(2, [Entry.Put("big", 1000, "older")]))));

        IReadOnlyList<FileMetadata> outputs = Execute(kit, versions, PickRange(kit, versions, 1), 0);

        int holders = 0;
        foreach (FileMetadata output in outputs)
        {
            List<Entry> content = kit.ReadTable(output.Number);
            int big = content.Count(entry => entry.Key == "big");
            if (big > 0)
            {
                holders++;
                Assert.Equal(101, big);
                Assert.True(output.Size > 10 * kit.Options.TargetFileBytes);
            }
        }

        Assert.Equal(1, holders);
        Assert.True(outputs.Count > 2);
    }

    [Fact]
    public void Outputs_are_cut_early_once_grandparent_overlap_exceeds_ten_targets()
    {
        using var kit = new CompactionTestKit(new StratumOptions
        {
            Compression = BlockCompression.None,
            TargetFileBytes = 1_000_000,
        });
        var entries = new List<Entry>();
        for (char key = 'a'; key <= 'z'; key++)
        {
            entries.Add(Entry.Put(key.ToString(), (ulong)key, "value"));
        }

        using var versions = new TestVersionCoordinator(kit, TestVersionCoordinator.Levels(
            (1, kit.BuildTable(1, entries)),
            (3, File(10, "b", "c", size: 6_000_000)),
            (3, File(11, "e", "f", size: 6_000_000)),
            (3, File(12, "h", "i", size: 6_000_000))));
        CompactionPlan plan = PickRange(kit, versions, 1);
        Assert.Equal(3, plan.Grandparents.Count);
        Assert.False(plan.IsTrivialMove);

        IReadOnlyList<FileMetadata> outputs = Execute(kit, versions, plan, 1000);

        Assert.Equal(2, outputs.Count);
        Assert.Equal("a", CompactionTestKit.Text(outputs[0].SmallestUserKey));
        Assert.Equal("f", CompactionTestKit.Text(outputs[0].LargestUserKey));
        Assert.Equal("g", CompactionTestKit.Text(outputs[1].SmallestUserKey));
        Assert.Equal("z", CompactionTestKit.Text(outputs[1].LargestUserKey));
    }

    [Fact]
    public void Trivial_move_changes_only_metadata()
    {
        using var kit = new CompactionTestKit();
        FileMetadata source = kit.BuildTable(1, [Entry.Put("a", 1, "x"), Entry.Put("b", 2, "y")]);
        using var versions = new TestVersionCoordinator(kit, TestVersionCoordinator.Levels((1, source)));
        CompactionPlan plan = PickRange(kit, versions, 1);
        Assert.True(plan.IsTrivialMove);
        kit.FileSystem.ClearBoundaries();

        IReadOnlyList<FileMetadata> outputs = Execute(kit, versions, plan, 0);

        Assert.Same(source, Assert.Single(outputs));
        Assert.DoesNotContain(kit.FileSystem.Boundaries, b => b.Path.EndsWith(".sst", StringComparison.Ordinal));
        VersionEdit edit = Assert.Single(versions.Edits);
        Assert.Equal([new DeletedFileEntry(1, 1)], edit.DeletedFiles);
        Assert.Same(source, Assert.Single(edit.NewFiles).File);
        Assert.Equal(2, edit.NewFiles[0].Level);
        Assert.Equal(source.Largest.ToArray(), Assert.Single(edit.CompactPointers).InternalKey.ToArray());
        Assert.True(versions.CurrentVersion.ContainsFile(2, 1));
        Assert.True(versions.CurrentVersion.TryGetCompactPointer(1, out _));
    }

    [Fact]
    public void Durability_order_is_outputs_then_one_directory_sync_then_manifest_then_release()
    {
        using var kit = new CompactionTestKit(new StratumOptions { Compression = BlockCompression.None, TargetFileBytes = 1024 });
        var entries = new List<Entry>();
        for (int index = 0; index < 100; index++)
        {
            entries.Add(Entry.Put($"key{index:D3}", (ulong)index + 1, new string('v', 30)));
        }

        using var versions = new TestVersionCoordinator(kit, TestVersionCoordinator.Levels(
            (1, kit.BuildTable(1, entries.Where((_, index) => index % 2 == 0))),
            (2, kit.BuildTable(2, entries.Where((_, index) => index % 2 == 1)))));
        kit.FileSystem.ClearBoundaries();

        IReadOnlyList<FileMetadata> outputs = Execute(kit, versions, PickRange(kit, versions, 1), 1000);

        Assert.True(outputs.Count > 1);
        FileSystemBoundary[] boundaries = kit.FileSystem.Boundaries;
        int[] syncs = Indexes(boundaries, b => b.Operation == FileSystemOperation.SyncDirectory && b.Timing == FaultTiming.After);
        int sync = Assert.Single(syncs);
        int lastTableFlush = Array.FindLastIndex(boundaries, b => b.Operation == FileSystemOperation.Flush && b.Path.EndsWith(".sst", StringComparison.Ordinal));
        int firstManifestWrite = Array.FindIndex(boundaries, b => b.Path.EndsWith(TestVersionCoordinator.ManifestName, StringComparison.Ordinal));
        Assert.True(lastTableFlush < sync && sync < firstManifestWrite);
        Assert.Equal(outputs.Count, Indexes(boundaries, b => b.Operation == FileSystemOperation.Create && b.Timing == FaultTiming.After).Length);

        CoordinatorOperation[] operations = versions.Operations;
        int publish = Array.FindIndex(operations, op => op.Name == "publish");
        int manifestSync = Array.FindIndex(operations, op => op.Name == "sync");
        Assert.True(manifestSync < publish);
        foreach (FileMetadata output in outputs)
        {
            int allocate = Array.FindIndex(operations, op => op.Name == "allocate" && op.Number == output.Number);
            int release = Array.FindIndex(operations, op => op.Name == "release" && op.Number == output.Number);
            Assert.True(allocate >= 0 && allocate < publish && release > publish);
        }

        Assert.Equal(0, versions.PendingCount);
    }

    [Fact]
    public void Cancellation_before_installation_releases_pendings_and_installs_nothing()
    {
        using var kit = new CompactionTestKit();
        using var versions = new TestVersionCoordinator(kit, TestVersionCoordinator.Levels(
            (1, kit.BuildTable(1, [Entry.Put("a", 2, "x")])), (2, kit.BuildTable(2, [Entry.Put("a", 1, "y")]))));
        using var cts = new CancellationTokenSource();
        versions.BeforeAppend = _ => Assert.Fail("No edit may be appended.");
        var hooks = new HookFileSystem(kit.FileSystem)
        {
            Before = (operation, _) =>
            {
                if (operation == FileSystemOperation.SyncDirectory)
                {
                    cts.Cancel();
                }
            },
        };
        var picker = new CompactionPicker(kit.Options, kit.Comparer);

        Assert.Throws<OperationCanceledException>(() => CompactionJob.Execute(kit.Context(versions, fileSystem: hooks),
            versions.CurrentVersion, PickRange(kit, versions, 1), 0, picker.MaxGrandparentOverlapBytes, cts.Token));

        Assert.Equal(0, versions.PendingCount);
        Assert.Empty(versions.Edits);
        Assert.True(kit.FileSystem.FileExists(kit.PathOf(100)));
        Assert.True(versions.CurrentVersion.ContainsFile(1, 1));
    }

    [Fact]
    public void Canceled_trivial_move_installs_nothing()
    {
        using var kit = new CompactionTestKit();
        using var versions = new TestVersionCoordinator(kit, TestVersionCoordinator.Levels((1, kit.BuildTable(1, [Entry.Put("a", 2, "x")]))));
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.Throws<OperationCanceledException>(() => Execute(kit, versions, PickRange(kit, versions, 1), 0, cts.Token));
        Assert.Empty(versions.Edits);
    }

    [Fact]
    public void Cancellation_is_checked_during_long_merges()
    {
        using var kit = new CompactionTestKit();
        var entries = new List<Entry>();
        for (int index = 0; index < 3000; index++)
        {
            entries.Add(Entry.Put($"key{index:D5}", (ulong)index + 1, "v"));
        }

        using var versions = new TestVersionCoordinator(kit, TestVersionCoordinator.Levels((1, kit.BuildTable(1, entries)), (2, kit.BuildTable(2, [Entry.Put("key00000", 9999, "n")]))));
        using var cts = new CancellationTokenSource();
        var hooks = new HookFileSystem(kit.FileSystem) { Before = (operation, _) => cts.Cancel() };
        var picker = new CompactionPicker(kit.Options, kit.Comparer);

        Assert.Throws<OperationCanceledException>(() => CompactionJob.Execute(kit.Context(versions, fileSystem: hooks),
            versions.CurrentVersion, picker.PickRange(versions.CurrentVersion, 1, [], CompactionTestKit.Bytes("key00001"))!,
            0, picker.MaxGrandparentOverlapBytes, cts.Token));
        Assert.Equal(0, versions.PendingCount);
    }

    [Fact]
    public void Write_failure_releases_pendings_and_installs_nothing()
    {
        using var kit = new CompactionTestKit();
        using var versions = new TestVersionCoordinator(kit, TestVersionCoordinator.Levels(
            (1, kit.BuildTable(1, [Entry.Put("a", 2, "x")])), (2, kit.BuildTable(2, [Entry.Put("a", 1, "y")]))));
        kit.FileSystem.InjectFault(FileSystemOperation.Write, pathPredicate: path => path.EndsWith(".sst", StringComparison.Ordinal));

        Assert.Throws<IOException>(() => Execute(kit, versions, PickRange(kit, versions, 1), 0));

        Assert.Equal(0, versions.PendingCount);
        Assert.Empty(versions.Edits);
    }

    [Fact]
    public void Missing_input_propagates_and_releases_opened_inputs()
    {
        using var kit = new CompactionTestKit();
        using var versions = new TestVersionCoordinator(kit, TestVersionCoordinator.Levels(
            (1, kit.BuildTable(1, [Entry.Put("a", 2, "x")])), (2, File(2, "a", "b"))));

        Assert.ThrowsAny<IOException>(() => Execute(kit, versions, PickRange(kit, versions, 1), 0));
        Assert.Equal(0, versions.PendingCount);
        Assert.Empty(versions.Edits);
    }

    [Fact]
    public void Long_user_keys_grow_the_merge_buffers()
    {
        using var kit = new CompactionTestKit();
        string longKey = new('z', 2000);
        using var versions = new TestVersionCoordinator(kit, TestVersionCoordinator.Levels(
            (1, kit.BuildTable(1, [Entry.Put("a", 3, "x"), Entry.Put(longKey, 4, "y")])),
            (2, kit.BuildTable(2, [Entry.Put(longKey, 1, "old")]))));

        IReadOnlyList<FileMetadata> outputs = Execute(kit, versions, PickRange(kit, versions, 1), 100);

        Assert.Equal([Entry.Put("a", 3, "x"), Entry.Put(longKey, 4, "y")], Survivors(kit, outputs));
    }

    private static int[] Indexes(FileSystemBoundary[] boundaries, Predicate<FileSystemBoundary> match)
    {
        var indexes = new List<int>();
        for (int index = 0; index < boundaries.Length; index++)
        {
            if (match(boundaries[index]))
            {
                indexes.Add(index);
            }
        }

        return [.. indexes];
    }
}
