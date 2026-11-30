using Stratum.Engine.Compaction;
using Stratum.Engine.Primitives;
using Stratum.Engine.Primitives.Comparers;
using Stratum.Engine.Version;
using static Stratum.Engine.Tests.Version.VersionTestKeys;

namespace Stratum.Engine.Tests.Compaction;

public sealed class CompactionPickerTests
{
    private static readonly StratumOptions Options = new()
    {
        L0CompactionTrigger = 4,
        Level1Bytes = 1000,
        LevelSizeMultiplier = 10,
        TargetFileBytes = 100,
    };

    private static readonly CompactionPicker Picker = new(Options, InternalKeyComparer.Bytewise);

    private static LsmVersion Version(params (int Level, FileMetadata File)[] files) =>
        new(1, InternalKeyComparer.Bytewise, TestVersionCoordinator.Levels(files), new byte[]?[LsmVersion.LevelCount]);

    private static LsmVersion VersionWithPointer(int pointerLevel, byte[] pointer, params (int Level, FileMetadata File)[] files)
    {
        byte[]?[] pointers = new byte[]?[LsmVersion.LevelCount];
        pointers[pointerLevel] = pointer;
        return new LsmVersion(1, InternalKeyComparer.Bytewise, TestVersionCoordinator.Levels(files), pointers);
    }

    private static ulong[] Numbers(IReadOnlyList<FileMetadata> files)
    {
        ulong[] numbers = new ulong[files.Count];
        for (int index = 0; index < numbers.Length; index++)
        {
            numbers[index] = files[index].Number;
        }

        Array.Sort(numbers);
        return numbers;
    }

    [Fact]
    public void Level_targets_grow_by_the_multiplier_and_saturate()
    {
        Assert.Equal(1000, CompactionPicker.GetLevelTargetBytes(Options, 1));
        Assert.Equal(10_000, CompactionPicker.GetLevelTargetBytes(Options, 2));
        Assert.Equal(10_000_000, CompactionPicker.GetLevelTargetBytes(Options, 5));
        Assert.Equal(long.MaxValue, CompactionPicker.GetLevelTargetBytes(Options with { Level1Bytes = long.MaxValue / 2 }, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => CompactionPicker.GetLevelTargetBytes(Options, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => CompactionPicker.GetLevelTargetBytes(Options, 6));
        Assert.Throws<ArgumentNullException>(() => CompactionPicker.GetLevelTargetBytes(null!, 1));
        Assert.Throws<ArgumentNullException>(() => new CompactionPicker(null!, InternalKeyComparer.Bytewise));
        Assert.Throws<ArgumentNullException>(() => new CompactionPicker(Options, null!));
        Assert.Equal(1000, Picker.MaxGrandparentOverlapBytes);
        Assert.Equal(long.MaxValue,
            new CompactionPicker(Options with { TargetFileBytes = long.MaxValue / 5 }, InternalKeyComparer.Bytewise)
                .MaxGrandparentOverlapBytes);
    }

    [Fact]
    public void Scores_follow_file_count_and_level_bytes()
    {
        LsmVersion version = Version(
            (0, File(1, "a", "b")), (0, File(2, "a", "b")),
            (1, File(3, "a", "b", size: 1500)),
            (2, File(4, "a", "b", size: 5000)),
            (6, File(5, "a", "b", size: long.MaxValue / 2)));

        Assert.Equal(0.5, Picker.GetScore(version, 0));
        Assert.Equal(1.5, Picker.GetScore(version, 1));
        Assert.Equal(0.5, Picker.GetScore(version, 2));
        Assert.Equal(0, Picker.GetScore(version, 3));
        Assert.Equal(0, Picker.GetScore(version, 6));
        Assert.Throws<ArgumentOutOfRangeException>(() => Picker.GetScore(version, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => Picker.GetScore(version, 7));
        Assert.Throws<ArgumentNullException>(() => Picker.GetScore(null!, 0));
    }

    [Fact]
    public void Configurable_level0_trigger_divides_the_file_count()
    {
        var picker = new CompactionPicker(Options with { L0CompactionTrigger = 2, L0SlowdownTrigger = 3, L0StopTrigger = 4 },
            InternalKeyComparer.Bytewise);
        LsmVersion version = Version((0, File(1, "a", "b")), (0, File(2, "c", "d")));

        Assert.Equal(1, picker.GetScore(version, 0));
        Assert.Equal(0, picker.PickAutomatic(version)!.Level);
    }

    [Fact]
    public void Nothing_is_picked_below_score_one_and_level6_is_never_a_source()
    {
        LsmVersion version = Version(
            (0, File(1, "a", "b")), (0, File(2, "a", "b")), (0, File(3, "a", "b")),
            (1, File(4, "a", "b", size: 999)),
            (6, File(5, "a", "z", size: long.MaxValue / 2)));

        Assert.Null(Picker.PickAutomatic(version));
        Assert.Throws<ArgumentNullException>(() => Picker.PickAutomatic(null!));
    }

    [Fact]
    public void Highest_score_wins()
    {
        LsmVersion version = Version(
            (0, File(1, "a", "b")), (0, File(2, "a", "b")), (0, File(3, "a", "b")), (0, File(4, "a", "b")),
            (1, File(5, "a", "b", size: 1100)),
            (2, File(6, "c", "d", size: 30_000)));

        CompactionPlan plan = Picker.PickAutomatic(version)!;

        Assert.Equal(2, plan.Level);
        Assert.Equal(3, plan.OutputLevel);
        Assert.Equal([6UL], Numbers(plan.Inputs));
    }

    [Fact]
    public void Ties_go_to_the_shallower_level()
    {
        LsmVersion version = Version(
            (0, File(1, "a", "b")), (0, File(2, "a", "b")), (0, File(3, "a", "b")), (0, File(4, "a", "b")),
            (0, File(5, "a", "b")), (0, File(6, "a", "b")), (0, File(7, "a", "b")), (0, File(8, "a", "b")),
            (1, File(9, "m", "n", size: 2000)),
            (2, File(10, "p", "q", size: 20_000)));

        Assert.Equal(2, Picker.GetScore(version, 0));
        Assert.Equal(0, Picker.PickAutomatic(version)!.Level);

        LsmVersion deeper = Version((1, File(9, "m", "n", size: 2000)), (2, File(10, "p", "q", size: 20_000)));
        Assert.Equal(1, Picker.PickAutomatic(deeper)!.Level);
    }

    [Fact]
    public void Compact_pointer_rotates_and_wraps()
    {
        (int, FileMetadata)[] files =
        [
            (1, File(1, "a", "b", size: 400)), (1, File(2, "c", "d", size: 400)), (1, File(3, "e", "f", size: 400)),
        ];

        Assert.Equal([1UL], Numbers(Picker.PickAutomatic(Version(files))!.Inputs));
        Assert.Equal([3UL], Numbers(Picker.PickAutomatic(VersionWithPointer(1, Key("d", 1), files))!.Inputs));
        Assert.Equal([2UL], Numbers(Picker.PickAutomatic(VersionWithPointer(1, Key("c", 9), files))!.Inputs));
        Assert.Equal([1UL], Numbers(Picker.PickAutomatic(VersionWithPointer(1, Key("f", 1), files))!.Inputs));
        Assert.Equal([1UL], Numbers(Picker.PickAutomatic(VersionWithPointer(1, Key("zzz", 1), files))!.Inputs));
        Assert.Equal([2UL], Numbers(Picker.PickAutomatic(VersionWithPointer(1, Key("b", 1), files))!.Inputs));
    }

    [Fact]
    public void A_file_whose_largest_key_equals_the_pointer_is_not_after_it()
    {
        FileMetadata first = File(1, "a", "b", size: 600);
        FileMetadata second = File(2, "c", "d", size: 600);

        CompactionPlan plan = Picker.PickAutomatic(VersionWithPointer(1, first.Largest.ToArray(), (1, first), (1, second)))!;

        Assert.Equal([2UL], Numbers(plan.Inputs));
    }

    [Fact]
    public void Equal_largest_keys_order_by_file_number()
    {
        FileMetadata newer = new(9, 10, Key("a", 8), Key("m", 3), 3, 8);
        FileMetadata older = new(4, 10, Key("c", 7), Key("m", 3), 3, 7);
        FileMetadata other = new(6, 10, Key("x", 9), Key("y", 9), 9, 9);
        LsmVersion version = Version((0, newer), (0, older), (0, other));

        Assert.Same(older, Picker.SelectSeed(version, 0));
        Assert.Same(other, Picker.SelectSeed(VersionWithPointer(0, Key("m", 3), (0, newer), (0, older), (0, other)), 0));
        Assert.Same(older, Picker.SelectSeed(VersionWithPointer(0, Key("m", 4), (0, newer), (0, older), (0, other)), 0));
    }

    [Fact]
    public void Level0_takes_the_transitive_overlap_closure()
    {
        LsmVersion version = Version(
            (0, File(1, "a", "c")), (0, File(2, "b", "e")), (0, File(3, "d", "g")), (0, File(4, "x", "z")));

        CompactionPlan plan = Picker.PickAutomatic(version)!;

        Assert.Equal(0, plan.Level);
        Assert.Equal([1UL, 2UL, 3UL], Numbers(plan.Inputs));
        Assert.Empty(plan.NextLevelInputs);
        Assert.False(plan.IsTrivialMove);
    }

    [Fact]
    public void Level0_closure_grows_through_next_level_overlap()
    {
        LsmVersion version = Version(
            (0, File(1, "a", "b")), (0, File(2, "x", "y")), (0, File(3, "f", "g")), (0, File(4, "p", "q")),
            (1, File(10, "b", "f")));

        CompactionPlan plan = Picker.PickAutomatic(version)!;

        Assert.Equal([1UL, 3UL], Numbers(plan.Inputs));
        Assert.Equal([10UL], Numbers(plan.NextLevelInputs));
    }

    [Fact]
    public void Expansion_repeats_until_stable()
    {
        LsmVersion version = Version(
            (1, File(1, "c", "e", size: 1200)), (1, File(2, "f", "g")), (1, File(3, "k", "m")), (1, File(4, "s", "t")),
            (2, File(10, "a", "d")), (2, File(11, "e", "k")), (2, File(12, "l", "n")),
            (3, File(20, "a", "b")), (3, File(21, "j", "j")), (3, File(22, "o", "z")));

        CompactionPlan plan = Picker.PickAutomatic(version)!;

        Assert.Equal(1, plan.Level);
        Assert.Equal([1UL, 2UL, 3UL], Numbers(plan.Inputs));
        Assert.Equal([10UL, 11UL, 12UL], Numbers(plan.NextLevelInputs));
        Assert.Equal([20UL, 21UL], Numbers(plan.Grandparents));
        Assert.Equal(Key("m", 1), plan.CompactPointer.ToArray());
        Assert.False(plan.IsTrivialMove);
    }

    [Fact]
    public void Trivial_move_requires_one_input_no_overlap_and_bounded_grandparents()
    {
        FileMetadata source = File(1, "c", "d", size: 1500);

        CompactionPlan move = Picker.PickAutomatic(Version((1, source)))!;
        Assert.True(move.IsTrivialMove);
        Assert.Empty(move.Grandparents);

        CompactionPlan bounded = Picker.PickAutomatic(Version((1, source), (2, File(5, "a", "b")), (3, File(6, "c", "c", size: 1000))))!;
        Assert.True(bounded.IsTrivialMove);
        Assert.Equal([6UL], Numbers(bounded.Grandparents));

        CompactionPlan tooMuch = Picker.PickAutomatic(Version((1, source), (3, File(6, "c", "c", size: 1001))))!;
        Assert.False(tooMuch.IsTrivialMove);

        CompactionPlan overlap = Picker.PickAutomatic(Version((1, source), (2, File(5, "d", "e"))))!;
        Assert.False(overlap.IsTrivialMove);

        CompactionPlan level0 = Picker.PickAutomatic(Version(
            (0, File(1, "a", "b")), (0, File(2, "c", "d")), (0, File(3, "e", "f")), (0, File(4, "g", "h"))))!;
        Assert.True(level0.IsTrivialMove);
        Assert.Equal([1UL], Numbers(level0.Inputs));
    }

    [Fact]
    public void Level5_outputs_have_no_grandparents()
    {
        CompactionPlan plan = Picker.PickRange(Version((5, File(1, "a", "b")), (6, File(2, "b", "c"))), 5, [], [])!;

        Assert.Equal(6, plan.OutputLevel);
        Assert.Empty(plan.Grandparents);
        Assert.Equal([2UL], Numbers(plan.NextLevelInputs));
    }

    [Fact]
    public void Pending_bytes_sum_excess_and_level0_at_trigger()
    {
        LsmVersion below = Version(
            (0, File(1, "a", "b", size: 50)), (0, File(2, "a", "b", size: 50)), (0, File(3, "a", "b", size: 50)),
            (1, File(4, "a", "b", size: 1000)),
            (2, File(5, "a", "b", size: 10_500)),
            (6, File(6, "a", "b", size: 1 << 30)));
        Assert.Equal(500, Picker.GetPendingBytes(below));

        LsmVersion atTrigger = Version(
            (0, File(1, "a", "b", size: 50)), (0, File(2, "a", "b", size: 50)), (0, File(3, "a", "b", size: 50)),
            (0, File(7, "a", "b", size: 50)),
            (1, File(4, "a", "b", size: 1001)));
        Assert.Equal(201, Picker.GetPendingBytes(atTrigger));
        Assert.Throws<ArgumentNullException>(() => Picker.GetPendingBytes(null!));
    }

    [Fact]
    public void Range_pick_uses_half_open_edges()
    {
        LsmVersion version = Version((2, File(1, "c", "e")), (2, File(2, "m", "p")), (2, File(3, "x", "y")));

        Assert.Null(Picker.PickRange(version, 2, CompactionTestKit.Bytes("f"), CompactionTestKit.Bytes("m")));
        Assert.Equal([2UL], Numbers(Picker.PickRange(version, 2, CompactionTestKit.Bytes("p"), CompactionTestKit.Bytes("q"))!.Inputs));
        Assert.Equal([2UL], Numbers(Picker.PickRange(version, 2, CompactionTestKit.Bytes("f"), CompactionTestKit.Bytes("m\0"))!.Inputs));
        Assert.Null(Picker.PickRange(version, 2, CompactionTestKit.Bytes("pa"), CompactionTestKit.Bytes("x")));
        Assert.Equal([1UL, 2UL, 3UL], Numbers(Picker.PickRange(version, 2, [], [])!.Inputs));
        Assert.Equal([1UL, 2UL], Numbers(Picker.PickRange(version, 2, [], CompactionTestKit.Bytes("q"))!.Inputs));
        Assert.Equal([3UL], Numbers(Picker.PickRange(version, 2, CompactionTestKit.Bytes("q"), [])!.Inputs));
        Assert.Null(Picker.PickRange(version, 1, [], []));
        Assert.Throws<ArgumentOutOfRangeException>(() => Picker.PickRange(version, 6, [], []));
        Assert.Throws<ArgumentOutOfRangeException>(() => Picker.PickRange(version, -1, [], []));
        Assert.Throws<ArgumentNullException>(() => Picker.PickRange(null!, 1, [], []));
    }

    [Fact]
    public void Range_pick_expands_level0_closure_and_next_level()
    {
        LsmVersion version = Version(
            (0, File(1, "a", "c")), (0, File(2, "c", "f")), (0, File(3, "x", "y")),
            (1, File(5, "f", "k")));

        CompactionPlan plan = Picker.PickRange(version, 0, CompactionTestKit.Bytes("a"), CompactionTestKit.Bytes("b"))!;

        Assert.Equal([1UL, 2UL], Numbers(plan.Inputs));
        Assert.Equal([5UL], Numbers(plan.NextLevelInputs));
        Assert.Equal(Key("f", 1), plan.CompactPointer.ToArray());
    }

    [Fact]
    public void Compact_pointer_is_the_largest_internal_key_of_the_inputs()
    {
        FileMetadata low = new(1, 10, Key("a", 5), Key("m", 9), 5, 9);
        FileMetadata high = new(2, 10, Key("b", 4), Key("m", 2), 2, 4);

        CompactionPlan plan = Picker.PickRange(Version((0, low), (0, high)), 0, [], [])!;

        Assert.Equal(Key("m", 2), plan.CompactPointer.ToArray());
        Assert.Equal(Stratum.EntryType.Put, EntryTypeOf(plan.CompactPointer.Span));
    }

    private static Stratum.EntryType EntryTypeOf(ReadOnlySpan<byte> key) =>
        InternalKey.GetEntryType(InternalKey.ExtractTrailer(key));
}
