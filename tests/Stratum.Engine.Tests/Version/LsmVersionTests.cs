using System.Text;
using Stratum.Engine.Primitives.Comparers;
using Stratum.Engine.Version;
using static Stratum.Engine.Tests.Version.VersionTestKeys;

namespace Stratum.Engine.Tests.Version;

public sealed class LsmVersionTests
{
    private static readonly InternalKeyComparer Comparer = InternalKeyComparer.Bytewise;

    [Fact]
    public void LevelsAreSortedAndMeasured()
    {
        LsmVersion version = Create(
            level0: [File(9, "a", "m", 10), File(3, "c", "z", 20)],
            level1: [File(5, "n", "p", 30), File(4, "a", "c", 40), File(6, "q", "q", 50)]);

        Assert.Equal(7UL, version.Id);
        Assert.Same(Comparer, version.Comparer);
        Assert.Equal([3UL, 9UL], Numbers(version, 0));
        Assert.Equal([4UL, 5UL, 6UL], Numbers(version, 1));
        Assert.Equal(2, version.GetFileCount(0));
        Assert.Equal(30, version.GetLevelBytes(0));
        Assert.Equal(120, version.GetLevelBytes(1));
        Assert.Equal(0, version.GetLevelBytes(6));
        Assert.Equal(5, version.TotalFileCount);
        Assert.Equal(150, version.TotalBytes);
        Assert.True(version.ContainsFile(1, 5));
        Assert.False(version.ContainsFile(0, 5));
        var numbers = new HashSet<ulong>();
        version.AddFileNumbersTo(numbers);
        Assert.Equal([3UL, 4UL, 5UL, 6UL, 9UL], numbers.Order());
    }

    [Fact]
    public void InvalidInputIsRejected()
    {
        Assert.Throws<ArgumentException>(() => new LsmVersion(1, Comparer, new IReadOnlyList<FileMetadata>[6], new byte[]?[7]));
        Assert.Throws<ArgumentException>(() => new LsmVersion(1, Comparer, EmptyLevels(), new byte[]?[6]));
        Assert.Throws<ArgumentNullException>(() => new LsmVersion(1, null!, EmptyLevels(), new byte[]?[7]));
        IReadOnlyList<FileMetadata>[] withNullLevel = EmptyLevels();
        withNullLevel[2] = null!;
        Assert.Throws<ArgumentNullException>(() => new LsmVersion(1, Comparer, withNullLevel, new byte[]?[7]));
        Assert.Throws<ArgumentNullException>(() => Create(level0: [null!]));
        Assert.Throws<ArgumentException>(() => Create(level0: [File(1, "a", "b")], level1: [File(1, "c", "d")]));
        Assert.Throws<ArgumentException>(() => Create(level0: [new FileMetadata(1, 1, Key("b"), Key("a"), 1, 1)]));
        Assert.Throws<ArgumentException>(() => Create(level1: [File(1, "a", "c"), File(2, "c", "d")]));
        Assert.Throws<ArgumentException>(() => Create(level1: [File(1, "a", "f"), File(2, "b", "c")]));
        byte[]?[] pointers = new byte[]?[7];
        pointers[3] = [1, 2];
        Assert.Throws<ArgumentException>(() => new LsmVersion(1, Comparer, EmptyLevels(), pointers));
    }

    [Fact]
    public void OverlappingL0FilesAreAllowed()
    {
        LsmVersion version = Create(level0: [File(1, "a", "z"), File(2, "a", "z")]);

        Assert.Equal(2, version.GetFileCount(0));
    }

    [Fact]
    public void CompactPointersAreExposedPerLevel()
    {
        byte[]?[] pointers = new byte[]?[7];
        pointers[2] = Key("m", 9);
        var version = new LsmVersion(1, Comparer, EmptyLevels(), pointers);
        pointers[2] = null;

        Assert.True(version.TryGetCompactPointer(2, out ReadOnlySpan<byte> pointer));
        Assert.Equal(Key("m", 9), pointer.ToArray());
        Assert.False(version.TryGetCompactPointer(1, out pointer));
        Assert.True(pointer.IsEmpty);
        Assert.Throws<ArgumentOutOfRangeException>(() => version.TryGetCompactPointer(7, out _));
    }

    [Fact]
    public void FindFileUsesLargestUserKeys()
    {
        LsmVersion version = Create(level1: [File(1, "b", "d"), File(2, "f", "h"), File(3, "j", "l")]);

        Assert.Equal(0, version.FindFile(1, U("a")));
        Assert.Equal(0, version.FindFile(1, U("d")));
        Assert.Equal(1, version.FindFile(1, U("e")));
        Assert.Equal(2, version.FindFile(1, U("l")));
        Assert.Equal(3, version.FindFile(1, U("m")));
        Assert.Throws<ArgumentOutOfRangeException>(() => version.FindFile(0, U("a")));
        Assert.Throws<ArgumentOutOfRangeException>(() => version.FindFile(7, U("a")));

        Assert.True(version.TryGetFileForKey(1, U("g"), out FileMetadata? file));
        Assert.Equal(2UL, file.Number);
        Assert.False(version.TryGetFileForKey(1, U("e"), out file));
        Assert.Null(file);
        Assert.False(version.TryGetFileForKey(1, U("z"), out _));
        Assert.False(version.TryGetFileForKey(2, U("b"), out _));
    }

    [Fact]
    public void LevelMayContainKeyChecksEveryLevelZeroFile()
    {
        LsmVersion version = Create(level0: [File(1, "a", "c"), File(2, "x", "z")], level1: [File(3, "e", "g")]);

        Assert.True(version.LevelMayContainKey(0, U("y")));
        Assert.False(version.LevelMayContainKey(0, U("m")));
        Assert.True(version.LevelMayContainKey(1, U("f")));
        Assert.False(version.LevelMayContainKey(1, U("h")));
        Assert.False(version.LevelMayContainKey(4, U("f")));
    }

    [Fact]
    public void GetOverlappingFilesHonorsClosedAndUnboundedRanges()
    {
        LsmVersion version = Create(
            level0: [File(1, "a", "c"), File(2, "x", "z"), File(3, "b", "y")],
            level1: [File(4, "b", "d"), File(5, "f", "h"), File(6, "j", "l")]);

        Assert.Equal([4UL, 5UL], Overlapping(version, 1, "c", "f"));
        Assert.Equal([5UL], Overlapping(version, 1, "e", "i"));
        Assert.Empty(Overlapping(version, 1, "m", "z"));
        Assert.Equal([4UL, 5UL, 6UL], Overlapping(version, 1, string.Empty, string.Empty));
        Assert.Equal([4UL], Overlapping(version, 1, string.Empty, "e"));
        Assert.Equal([6UL], Overlapping(version, 1, "i", string.Empty));
        Assert.Equal([1UL, 3UL], Overlapping(version, 0, "a", "b"));
        Assert.Equal([2UL, 3UL], Overlapping(version, 0, "x", string.Empty));
        Assert.Throws<ArgumentNullException>(() => version.GetOverlappingFiles(0, default, default, null!));
    }

    [Fact]
    public void ReferenceCountingNeverResurrectsAndCallsBackOnce()
    {
        int calls = 0;
        LsmVersion? released = null;
        var version = new LsmVersion(1, Comparer, EmptyLevels(), new byte[]?[7], v =>
        {
            calls++;
            released = v;
        });

        Assert.Equal(1, version.ReferenceCount);
        Assert.True(version.TryAcquire());
        version.Acquire();
        Assert.Equal(3, version.ReferenceCount);
        version.Release();
        version.Release();
        Assert.Equal(0, calls);
        version.Release();
        Assert.Equal(1, calls);
        Assert.Same(version, released);
        Assert.False(version.TryAcquire());
        Assert.Throws<ObjectDisposedException>(version.Acquire);
        Assert.Throws<InvalidOperationException>(version.Release);
        Assert.Equal(0, version.ReferenceCount);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void ConcurrentAcquireAndReleaseKeepTheCountExact()
    {
        int calls = 0;
        var version = new LsmVersion(1, Comparer, EmptyLevels(), new byte[]?[7], _ => Interlocked.Increment(ref calls));
        Parallel.For(0, 8, _ =>
        {
            for (int iteration = 0; iteration < 10000; iteration++)
            {
                Assert.True(version.TryAcquire());
                version.Release();
            }
        });

        Assert.Equal(1, version.ReferenceCount);
        version.Release();
        Assert.Equal(1, calls);
    }

    private static byte[] U(string text) => Encoding.UTF8.GetBytes(text);

    private static ulong[] Numbers(LsmVersion version, int level)
    {
        var numbers = new List<ulong>();
        foreach (FileMetadata file in version.GetFiles(level))
        {
            numbers.Add(file.Number);
        }

        return [.. numbers];
    }

    private static ulong[] Overlapping(LsmVersion version, int level, string smallest, string largest)
    {
        var files = new List<FileMetadata>();
        version.GetOverlappingFiles(level, U(smallest), U(largest), files);
        return [.. files.Select(static file => file.Number)];
    }

    private static IReadOnlyList<FileMetadata>[] EmptyLevels()
    {
        var levels = new IReadOnlyList<FileMetadata>[LsmVersion.LevelCount];
        for (int level = 0; level < levels.Length; level++)
        {
            levels[level] = [];
        }

        return levels;
    }

    private static LsmVersion Create(FileMetadata[]? level0 = null, FileMetadata[]? level1 = null)
    {
        IReadOnlyList<FileMetadata>[] levels = EmptyLevels();
        levels[0] = level0 ?? [];
        levels[1] = level1 ?? [];
        return new LsmVersion(7, Comparer, levels, new byte[]?[7]);
    }
}
