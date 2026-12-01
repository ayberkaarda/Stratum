using System.Globalization;
using System.Text;
using Stratum.Studio.Services.Engine;
using Stratum.Studio.Services.Lsm;

namespace Stratum.Studio.Tests.Lsm;

/// <summary>
/// Deterministic trees for the LSM model and control tests, shaped like the design: overlapping level 0
/// files, a full level 1, denser levels below, a running L1 to L2 compaction and a running flush.
/// </summary>
internal static class LsmSamples
{
    public const long MiB = 1024 * 1024;

    /// <summary>The capture time every sample uses as "now".</summary>
    public static readonly DateTimeOffset Now = new(2026, 11, 30, 11, 47, 52, TimeSpan.Zero);

    /// <summary>Key number <paramref name="index"/> of <paramref name="count"/>, ascending bytewise with the index.</summary>
    public static string Key(int index, int count)
    {
        double f = index / (double)count;
        if (f < 0.12)
        {
            return string.Create(CultureInfo.InvariantCulture, $"acct/{index:D6}");
        }

        if (f < 0.30)
        {
            return string.Create(CultureInfo.InvariantCulture, $"dev/{index:D6}");
        }

        if (f < 0.84)
        {
            (int month, double start) = f < 0.48 ? (9, 0.30) : f < 0.66 ? (10, 0.48) : (11, 0.66);
            double g = (f - start) / 0.18 * 30;
            int day = 1 + (int)g;
            double hours = (g - Math.Floor(g)) * 24;
            int hour = (int)hours;
            int minute = (int)((hours - hour) * 60);
            return string.Create(CultureInfo.InvariantCulture, $"evt/2026-{month:D2}-{day:D2}T{hour:D2}:{minute:D2}:00Z/dev-{index:D5}");
        }

        return f < 0.93
            ? string.Create(CultureInfo.InvariantCulture, $"idx/{index:D6}")
            : string.Create(CultureInfo.InvariantCulture, $"user/{index:D6}");
    }

    /// <summary>
    /// Builds a design-like source. <paramref name="l3Files"/> sets the size of the deepest populated level,
    /// so the same tree scales to thousands of files.
    /// </summary>
    public static LsmSnapshotSource Design(int l3Files = 590, bool withJobs = true, long sessionId = 1)
    {
        int keyCount = Math.Max(4000, l3Files * 6);
        Random random = new(20261130);
        List<LsmFileSource> files = [];

        // Level 0: four overlapping files, newest first in lanes; one carries 14 % tombstones.
        (ulong Number, double From, double To, double MiBs, double? Tombstones)[] l0 =
        [
            (134, 0.018, 0.968, 30.4, null), (130, 0.042, 0.951, 31.9, null), (128, 0.006, 0.992, 29.8, 0.14), (126, 0.095, 0.921, 31.2, null),
        ];
        foreach ((ulong file, double from, double to, double mibs, double? tombstones) in l0)
        {
            files.Add(File(file, 0, (long)(mibs * MiB), (int)(from * keyCount), (int)(to * keyCount), keyCount, tombstones));
        }

        // Level 1: nine files.
        int[] l1Bounds = [0, 420, 880, 1320, 1760, 2220, 2640, 3080, 3540, 4000];
        ulong[] l1Numbers = [108, 111, 113, 115, 118, 119, 120, 121, 123];
        double[] l1MiBs = [29.6, 31.2, 30.8, 28.9, 31.4, 30.2, 29.7, 31.9, 27.6];
        for (int index = 0; index < l1Numbers.Length; index++)
        {
            int from = l1Bounds[index] * keyCount / 4000;
            int to = (l1Bounds[index + 1] * keyCount / 4000) - 1;
            files.Add(File(l1Numbers[index], 1, (long)(l1MiBs[index] * MiB), from, to, keyCount, index == 6 ? 0.18 : null));
        }

        List<ulong> inputs = [118];
        int compactFrom = l1Bounds[4] * keyCount / 4000;
        int compactTo = (l1Bounds[5] * keyCount / 4000) - 1;
        ulong next = AddLevel(files, random, 2, 82, keyCount, 200, compactFrom, compactTo, inputs);
        _ = AddLevel(files, random, 3, l3Files, keyCount, next, -1, -1, null);

        LsmMemorySource memory = new(135, (long)(21.4 * MiB), 32 * MiB, withJobs ? [133] : [], withJobs ? 32 * MiB : 0, 2, StallState.Normal, 8, 12);
        List<LsmJobSource> jobs = withJobs
            ?
            [
                new LsmJobSource(411, EngineJobKind.Flush, [], 0, 32 * MiB, Now - TimeSpan.FromSeconds(0.9), TimeSpan.FromSeconds(1.32)),
                new LsmJobSource(412, EngineJobKind.Compaction, inputs, 2, (long)(369.2 * MiB), Now - TimeSpan.FromSeconds(4.1), TimeSpan.FromSeconds(22.8)),
            ]
            : [];
        return new LsmSnapshotSource(sessionId, 3127, 18_442_907, Now, LsmShape.Default, files, memory, jobs);
    }

    /// <summary>Returns the source after compaction #412 finished: inputs gone, two outputs in L2.</summary>
    public static LsmSnapshotSource AfterCompaction(LsmSnapshotSource before)
    {
        ArgumentNullException.ThrowIfNull(before);
        LsmJobSource compaction = before.Jobs.Single(job => job.Kind == EngineJobKind.Compaction);
        HashSet<ulong> consumed = [.. compaction.InputFileNumbers];
        List<LsmFileSource> inputs = [.. before.Files.Where(file => consumed.Contains(file.Number))];
        ReadOnlyMemory<byte> smallest = inputs.MinBy(file => Encoding.UTF8.GetString(file.SmallestKey.Span), StringComparer.Ordinal).SmallestKey;
        ReadOnlyMemory<byte> largest = inputs.MaxBy(file => Encoding.UTF8.GetString(file.LargestKey.Span), StringComparer.Ordinal).LargestKey;
        string low = Encoding.UTF8.GetString(smallest.Span);
        string high = Encoding.UTF8.GetString(largest.Span);
        string middle = low.Length > 0 ? low + "~" : "m";
        List<LsmFileSource> files = [.. before.Files.Where(file => !consumed.Contains(file.Number))];
        files.Add(new LsmFileSource(900, 2, 31 * MiB, smallest, Encoding.UTF8.GetBytes(middle), 1, 2));
        files.Add(new LsmFileSource(901, 2, 30 * MiB, Encoding.UTF8.GetBytes(middle + "0"), Encoding.UTF8.GetBytes(high), 1, 2));
        return before with
        {
            VersionId = before.VersionId + 1,
            Files = files,
            Jobs = [.. before.Jobs.Where(job => job.Kind != EngineJobKind.Compaction)],
        };
    }

    private static ulong AddLevel(
        List<LsmFileSource> files, Random random, int level, int count, int keyCount, ulong number, int compactFrom, int compactTo, List<ulong>? inputs)
    {
        double[] weights = new double[count];
        double total = 0;
        for (int index = 0; index < count; index++)
        {
            weights[index] = 0.7 + (random.NextDouble() * 0.6);
            total += weights[index];
        }

        double cumulative = 0;
        int from = 0;
        for (int index = 0; index < count; index++)
        {
            cumulative += weights[index];
            int to = index == count - 1 ? keyCount - 1 : Math.Max(from, (int)(cumulative / total * keyCount) - 1);
            long bytes = (long)((29.6 + (random.NextDouble() * 2.4)) * MiB);
            double? tombstones = random.NextDouble() < 0.07 ? 0.12 : null;
            ulong fileNumber = ++number;
            files.Add(File(fileNumber, level, bytes, from, to, keyCount, tombstones));
            if (inputs is not null && from <= compactTo && to >= compactFrom)
            {
                inputs.Add(fileNumber);
            }

            from = Math.Min(keyCount - 1, to + 1);
        }

        return number;
    }

    private static LsmFileSource File(ulong number, int level, long bytes, int from, int to, int keyCount, double? tombstones) =>
        new(number, level, bytes, Encoding.UTF8.GetBytes(Key(from, keyCount)), Encoding.UTF8.GetBytes(Key(to, keyCount)),
            14_220_118 + (number * 1000), 15_031_442 + (number * 1000), tombstones);
}
