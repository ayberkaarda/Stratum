using System.Diagnostics;
using System.Text;
using Stratum.Studio.Services.Engine;
using Stratum.Studio.Services.Lsm;

namespace Stratum.Studio.Tests.Lsm;

/// <summary>Projection of versions, MemTables and jobs into the immutable LSM model.</summary>
public sealed class LsmTreeModelTests
{
    private const long MiB = LsmSamples.MiB;

    [Fact]
    public void Design_sample_projects_every_level_with_counts_bytes_and_scores()
    {
        var model = LsmTreeModel.Create(LsmSamples.Design());

        Assert.Equal(LsmTreeModel.LevelCount, model.Levels.Length);
        Assert.Equal([4, 9, 82, 590, 0, 0, 0], model.Levels.Select(level => level.Files.Length));
        Assert.Equal(685, model.FileCount);
        Assert.Equal(model.Levels.Sum(level => level.Bytes), model.TotalBytes);
        Assert.Equal(1.0, model.Levels[0].Score, 6);
        Assert.Null(model.Levels[0].TargetBytes);
        Assert.Equal(256 * MiB, model.Levels[1].TargetBytes);
        Assert.Equal(model.Levels[1].Bytes / (double)(256 * MiB), model.Levels[1].Score, 9);
        Assert.Equal(250L * 1024 * MiB, model.Levels[4].TargetBytes);
        Assert.True(model.Levels[1].IsCompactionSource);
        Assert.False(model.Levels[2].IsCompactionSource);
        Assert.Equal("L3", model.Levels[3].Name);
        Assert.True(model.Levels[5].IsEmpty);
    }

    [Fact]
    public void Level_zero_files_get_one_lane_each_newest_first()
    {
        var model = LsmTreeModel.Create(LsmSamples.Design());
        LsmLevel zero = model.Levels[0];

        Assert.Equal([134UL, 130UL, 128UL, 126UL], zero.Files.Select(file => file.Number));
        Assert.Equal([0, 1, 2, 3], zero.Files.Select(file => file.Lane));
        Assert.Equal(4, zero.LaneCount);
        Assert.True(model.TryGetFile(128, out LsmFile? laned));
        Assert.Equal(2, laned.Lane);
        Assert.True(laned.HasManyTombstones);
        Assert.Equal("000128", laned.DisplayName);
        Assert.Equal("000128.sst", laned.FileName);
    }

    [Fact]
    public void Lower_levels_are_ordered_on_the_axis_without_overlap_and_the_deepest_spans_it()
    {
        var model = LsmTreeModel.Create(LsmSamples.Design());

        for (int number = 1; number <= 3; number++)
        {
            LsmLevel level = model.Levels[number];
            for (int index = 0; index < level.Files.Length; index++)
            {
                LsmFile file = level.Files[index];
                Assert.InRange(file.KeyStart, 0, 1);
                Assert.InRange(file.KeyEnd, file.KeyStart, 1);
                Assert.Equal(0, file.Lane);
                if (index > 0)
                {
                    Assert.True(level.Files[index - 1].KeyEnd <= file.KeyStart + 1e-12);
                }
            }
        }

        LsmLevel deepest = model.Levels[3];
        Assert.Equal(0, deepest.Files[0].KeyStart, 9);
        Assert.Equal(1, deepest.Files[^1].KeyEnd, 9);
    }

    [Fact]
    public void Upper_files_line_up_with_the_lower_files_covering_the_same_keys()
    {
        var model = LsmTreeModel.Create(LsmSamples.Design());
        LsmFile upper = model.Levels[1].Files[0];

        // The first L1 file starts at the smallest key, as do the first L2 and L3 files.
        Assert.Equal(model.Levels[2].Files[0].KeyStart, upper.KeyStart, 9);
        Assert.Equal(model.Levels[3].Files[0].KeyStart, upper.KeyStart, 9);
        Assert.True(upper.KeyEnd > model.Levels[2].Files[0].KeyEnd);
    }

    [Fact]
    public void Files_of_equal_size_in_one_level_get_similar_widths()
    {
        List<LsmFileSource> files = [];
        for (int index = 0; index < 50; index++)
        {
            files.Add(Source((ulong)(index + 1), 1, 32 * MiB, $"k{index * 2:D4}", $"k{(index * 2) + 1:D4}"));
        }

        var model = LsmTreeModel.Create(Snapshot(files));
        double[] widths = [.. model.Levels[1].Files.Select(file => file.KeyEnd - file.KeyStart)];

        Assert.All(widths, width => Assert.Equal(1.0 / 50, width, 9));
        Assert.Equal(0, model.Levels[1].Files[0].KeyStart);
        Assert.Equal(1, model.Levels[1].Files[^1].KeyEnd, 9);
    }

    [Fact]
    public void A_small_file_keeps_a_visible_share_of_the_axis()
    {
        List<LsmFileSource> files =
        [
            Source(1, 1, 1024, "a", "b"),
            Source(2, 1, 64 * MiB, "c", "d"),
        ];

        var model = LsmTreeModel.Create(Snapshot(files));
        LsmFile small = model.Levels[1].Files[0];

        Assert.True(small.KeyEnd - small.KeyStart >= 0.1, "a floor keeps a tiny file visible");
    }

    [Fact]
    public void Compaction_inputs_are_marked_and_the_job_spans_their_keys()
    {
        var model = LsmTreeModel.Create(LsmSamples.Design());
        LsmJob compaction = model.Jobs.Single(job => job.Kind == EngineJobKind.Compaction);

        Assert.Equal(412UL, compaction.JobId);
        Assert.Equal(1, compaction.SourceLevel);
        Assert.Equal(2, compaction.TargetLevel);
        LsmFile[] inputs = [.. compaction.InputFileNumbers.Select(number => model.TryGetFile(number, out LsmFile? file) ? file : throw new InvalidOperationException())];
        Assert.All(inputs, file => Assert.Equal(412UL, file.CompactionJobId));
        Assert.All(inputs, file => Assert.True(file.IsCompactionInput));
        Assert.Equal(inputs.Min(file => file.KeyStart), compaction.KeyStart, 12);
        Assert.Equal(inputs.Max(file => file.KeyEnd), compaction.KeyEnd, 12);
        Assert.Contains(inputs, file => file.Level == 1);
        Assert.Contains(inputs, file => file.Level == 2);
        Assert.Null(model.Levels[3].Files.FirstOrDefault(file => file.IsCompactionInput));
        Assert.True(model.TryGetJob(412, out LsmJob? found));
        Assert.Same(compaction, found);
        Assert.False(model.TryGetJob(1, out _));
    }

    [Fact]
    public void Running_flushes_take_the_oldest_immutable_memtables()
    {
        LsmSnapshotSource source = LsmSamples.Design() with
        {
            Memory = new LsmMemorySource(140, 4 * MiB, 32 * MiB, [137, 136], 60 * MiB, 3, StallState.Slowdown, 8, 12),
            Jobs = [new LsmJobSource(500, EngineJobKind.Flush, [], 0, 31 * MiB, LsmSamples.Now, null)],
        };

        var model = LsmTreeModel.Create(source);

        Assert.Equal([136UL, 137UL], model.Memory.Immutables.Select(table => table.WalNumber));
        Assert.Equal(500UL, model.Memory.Immutables[0].FlushJobId);
        Assert.Equal(31 * MiB, model.Memory.Immutables[0].Bytes);
        Assert.Null(model.Memory.Immutables[1].FlushJobId);
        Assert.Equal(29 * MiB, model.Memory.Immutables[1].Bytes);
        Assert.Equal(136UL, model.Jobs[0].InputWalNumber);
        Assert.Equal((0.0, 1.0), (model.Jobs[0].KeyStart, model.Jobs[0].KeyEnd));
        Assert.Null(model.Jobs[0].SourceLevel);
        Assert.Equal("000136.log", model.Memory.Immutables[0].WalFileName);
        Assert.Equal("000140.log", model.Memory.ActiveWalFileName);
        Assert.Equal(0.125, model.Memory.ActiveRatio, 9);
        Assert.Equal(StallState.Slowdown, model.Memory.Stall);
        Assert.Equal(4, model.Memory.L0FileCount);
    }

    [Fact]
    public void Estimated_progress_follows_the_expected_duration_and_never_completes_a_job()
    {
        var model = LsmTreeModel.Create(LsmSamples.Design());
        LsmJob flush = model.Jobs.Single(job => job.Kind == EngineJobKind.Flush);

        Assert.Equal(0.9 / 1.32, flush.EstimatedProgress(LsmSamples.Now)!.Value, 6);
        Assert.Equal(0, flush.EstimatedProgress(flush.StartedAt - TimeSpan.FromSeconds(5))!.Value);
        Assert.Equal(LsmJob.MaxEstimatedProgress, flush.EstimatedProgress(LsmSamples.Now + TimeSpan.FromMinutes(5))!.Value);
        Assert.Null((flush with { ExpectedDuration = null }).EstimatedProgress(LsmSamples.Now));
        Assert.Null((flush with { ExpectedDuration = TimeSpan.Zero }).EstimatedProgress(LsmSamples.Now));
    }

    [Fact]
    public void Axis_ticks_ascend_and_carry_short_labels()
    {
        var model = LsmTreeModel.Create(LsmSamples.Design());

        Assert.InRange(model.Axis.Length, 3, 7);
        Assert.Equal("acct", model.Axis[0].Label[..4]);
        for (int index = 1; index < model.Axis.Length; index++)
        {
            Assert.True(model.Axis[index].Position > model.Axis[index - 1].Position);
        }

        Assert.All(model.Axis, tick => Assert.InRange(tick.Label.Length, 1, 14));
        Assert.Contains(model.Axis, tick => tick.Label.StartsWith("evt/", StringComparison.Ordinal));
    }

    [Fact]
    public void Keys_that_are_not_utf8_are_shown_as_hex()
    {
        LsmFileSource file = new(7, 1, MiB, new byte[] { 0xff, 0x00 }, new byte[] { 0xff, 0x01 }, 1, 2);

        var model = LsmTreeModel.Create(Snapshot([file]));

        Assert.True(model.TryGetFile(7, out LsmFile? projected));
        Assert.Equal("ff00", projected.SmallestKeyText);
        Assert.Equal("ff01", projected.LargestKeyText);
    }

    [Fact]
    public void An_empty_version_projects_seven_empty_levels()
    {
        var model = LsmTreeModel.Create(Snapshot([]));

        Assert.All(model.Levels, level => Assert.True(level.IsEmpty));
        Assert.Equal(0, model.FileCount);
        Assert.Empty(model.Axis);
        Assert.Equal(0, model.Levels[0].Score);
        Assert.False(model.Contains(1));
    }

    [Fact]
    public void A_single_key_file_still_gets_a_span()
    {
        var model = LsmTreeModel.Create(Snapshot([Source(1, 2, MiB, "same", "same")]));

        Assert.True(model.TryGetFile(1, out LsmFile? file));
        Assert.Equal((0.0, 1.0), (file.KeyStart, file.KeyEnd));
    }

    [Fact]
    public void Levels_outside_the_tree_and_repeated_numbers_are_rejected()
    {
        Assert.Throws<ArgumentException>(() => LsmTreeModel.Create(Snapshot([Source(1, 7, MiB, "a", "b")])));
        Assert.Throws<ArgumentException>(() => LsmTreeModel.Create(Snapshot([Source(1, 1, MiB, "a", "b"), Source(1, 2, MiB, "c", "d")])));
        Assert.Throws<ArgumentOutOfRangeException>(() => LsmShape.Default.TargetBytes(7));
    }

    [Fact]
    public void Fill_ratio_is_size_over_the_target_file_size()
    {
        var model = LsmTreeModel.Create(Snapshot([Source(1, 1, 16 * MiB, "a", "b"), Source(2, 1, 64 * MiB, "c", "d")]));

        Assert.True(model.TryGetFile(1, out LsmFile? half));
        Assert.True(model.TryGetFile(2, out LsmFile? over));
        Assert.Equal(0.5, half.FillRatio(32 * MiB), 9);
        Assert.Equal(1, over.FillRatio(32 * MiB));
        Assert.Equal(1, half.FillRatio(0));
        Assert.Equal("16 MiB", half.SizeText);
    }

    [Fact]
    public void Ten_thousand_files_project_quickly()
    {
        LsmSnapshotSource source = LsmSamples.Design(l3Files: 10_000);
        _ = LsmTreeModel.Create(source);

        var watch = Stopwatch.StartNew();
        var model = LsmTreeModel.Create(source);
        watch.Stop();

        Assert.Equal(10_095, model.FileCount);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), $"projection took {watch.Elapsed.TotalMilliseconds:F0} ms");
    }

    private static LsmFileSource Source(ulong number, int level, long bytes, string smallest, string largest) =>
        new(number, level, bytes, Encoding.UTF8.GetBytes(smallest), Encoding.UTF8.GetBytes(largest), number, number + 1);

    private static LsmSnapshotSource Snapshot(IReadOnlyList<LsmFileSource> files) =>
        new(1, 1, 1, LsmSamples.Now, LsmShape.Default, files,
            new LsmMemorySource(1, 0, 32 * MiB, [], 0, 2, StallState.Normal, 8, 12), []);
}
