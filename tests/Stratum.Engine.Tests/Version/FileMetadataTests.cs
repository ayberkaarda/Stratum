using System.Text;
using Stratum.Engine.Version;
using static Stratum.Engine.Tests.Version.VersionTestKeys;

namespace Stratum.Engine.Tests.Version;

public sealed class FileMetadataTests
{
    private static readonly IKeyComparer Comparer = BytewiseKeyComparer.Instance;

    [Fact]
    public void ExposesKeysAndUserKeys()
    {
        var file = new FileMetadata(12, 345, Key("apple", 9), Key("pear", 3), 3, 9);

        Assert.Equal(12UL, file.Number);
        Assert.Equal(345, file.Size);
        Assert.Equal("000012.sst", file.FileName);
        Assert.Equal(Key("apple", 9), file.Smallest.ToArray());
        Assert.Equal(Key("pear", 3), file.Largest.ToArray());
        Assert.Equal(Key("apple", 9), file.SmallestMemory.ToArray());
        Assert.Equal(Key("pear", 3), file.LargestMemory.ToArray());
        Assert.Equal("apple"u8.ToArray(), file.SmallestUserKey.ToArray());
        Assert.Equal("pear"u8.ToArray(), file.LargestUserKey.ToArray());
        Assert.Equal(3UL, file.SmallestSequence);
        Assert.Equal(9UL, file.LargestSequence);
    }

    [Fact]
    public void ConstructorValidatesEveryField()
    {
        Assert.Throws<ArgumentNullException>(() => new FileMetadata(1, 1, null!, Key("a"), 1, 1));
        Assert.Throws<ArgumentNullException>(() => new FileMetadata(1, 1, Key("a"), null!, 1, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FileMetadata(0, 1, Key("a"), Key("a"), 1, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FileMetadata(FileMetadata.MaxFileNumber + 1, 1, Key("a"), Key("a"), 1, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FileMetadata(1, -1, Key("a"), Key("a"), 1, 1));
        Assert.Throws<ArgumentException>(() => new FileMetadata(1, 1, [1, 2], Key("a"), 1, 1));
        Assert.Throws<ArgumentException>(() => new FileMetadata(1, 1, Key("a"), new byte[9], 1, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FileMetadata(1, 1, Key("a"), Key("a"), 0, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FileMetadata(1, 1, Key("a"), Key("a"), 2, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FileMetadata(1, 1, Key("a"), Key("a"), 1, ulong.MaxValue));
    }

    [Fact]
    public void RangeHelpersUseClosedUserKeyIntervals()
    {
        FileMetadata file = File(1, "c", "f");

        Assert.True(file.IsBefore(Comparer, U("g")));
        Assert.False(file.IsBefore(Comparer, U("f")));
        Assert.True(file.IsAfter(Comparer, U("b")));
        Assert.False(file.IsAfter(Comparer, U("c")));
        Assert.True(file.ContainsUserKey(Comparer, U("c")));
        Assert.True(file.ContainsUserKey(Comparer, U("f")));
        Assert.True(file.ContainsUserKey(Comparer, U("d")));
        Assert.False(file.ContainsUserKey(Comparer, U("fa")));
        Assert.True(file.OverlapsUserRange(Comparer, U("a"), U("c")));
        Assert.True(file.OverlapsUserRange(Comparer, U("f"), U("z")));
        Assert.False(file.OverlapsUserRange(Comparer, U("a"), U("b")));
        Assert.False(file.OverlapsUserRange(Comparer, U("g"), U("z")));
        Assert.True(file.OverlapsUserRange(Comparer, default, default));
        Assert.True(file.OverlapsUserRange(Comparer, default, U("c")));
        Assert.False(file.OverlapsUserRange(Comparer, default, U("b")));
        Assert.True(file.OverlapsUserRange(Comparer, U("f"), default));
        Assert.False(file.OverlapsUserRange(Comparer, U("g"), default));
    }

    [Fact]
    public void DescribeUsesUserKeysAndTheLevel()
    {
        var file = new FileMetadata(5, 1234, Key("apple", 1), Key("apricot", 2), 1, 2);

        FileDescription description = file.Describe(3);

        Assert.Equal(5UL, description.Number);
        Assert.Equal(3, description.Level);
        Assert.Equal(1234, description.SizeBytes);
        Assert.Equal("apple"u8.ToArray(), description.SmallestKey.ToArray());
        Assert.Equal("apricot"u8.ToArray(), description.LargestKey.ToArray());
        Assert.Equal(1UL, description.SmallestSequence);
        Assert.Equal(2UL, description.LargestSequence);
        Assert.Throws<ArgumentOutOfRangeException>(() => file.Describe(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => file.Describe(7));
    }

    private static byte[] U(string text) => Encoding.UTF8.GetBytes(text);
}
