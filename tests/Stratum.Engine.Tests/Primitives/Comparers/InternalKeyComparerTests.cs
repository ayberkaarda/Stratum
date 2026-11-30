using System.Buffers;
using Stratum.Engine.Primitives;
using Stratum.Engine.Primitives.Comparers;

namespace Stratum.Engine.Tests.Primitives.Comparers;

public sealed class InternalKeyComparerTests
{
    private const int Seed = 1302;

    private static readonly InternalKeyComparer Comparer = InternalKeyComparer.Bytewise;

    [Fact]
    public void Bytewise_WrapsTheDefaultComparer()
    {
        Assert.Same(BytewiseKeyComparer.Instance, Comparer.UserComparer);
        Assert.Same(Comparer, InternalKeyComparer.Bytewise);
    }

    [Fact]
    public void Constructor_RejectsNullComparer() =>
        Assert.Throws<ArgumentNullException>("userComparer", () => new InternalKeyComparer(null!));

    [Fact]
    public void Compare_OrdersUserKeysAscendingFirst()
    {
        Assert.True(Comparer.Compare(Key("apple", 1, EntryType.Put), Key("apricot", 2, EntryType.Put)) < 0);
        Assert.True(Comparer.Compare(Key("b", 1, EntryType.Put), Key("a", 9, EntryType.Put)) > 0);
        Assert.True(Comparer.Compare(Key("a", 1, EntryType.Put), Key("ab", 100, EntryType.Put)) < 0);
        Assert.True(Comparer.Compare(Key("\u007f", 1, EntryType.Put), Key("\u0080", 1, EntryType.Put)) < 0);
    }

    [Fact]
    public void Compare_OrdersNewerSequenceFirstForEqualUserKeys()
    {
        Assert.True(Comparer.Compare(Key("k", 5, EntryType.Put), Key("k", 4, EntryType.Put)) < 0);
        Assert.True(Comparer.Compare(Key("k", 4, EntryType.Delete), Key("k", 5, EntryType.Delete)) > 0);
        Assert.True(Comparer.Compare(Key("k", 0x100, EntryType.Delete), Key("k", 0xFF, EntryType.Put)) < 0);
        Assert.True(Comparer.Compare(Key("k", InternalKey.MaxSequence, EntryType.Delete), Key("k", 1, EntryType.Put)) < 0);
    }

    [Fact]
    public void Compare_OrdersHigherTypeFirstForEqualSequence()
    {
        Assert.True(Comparer.Compare(Key("k", 3, EntryType.Put), Key("k", 3, EntryType.Delete)) < 0);
        Assert.True(Comparer.Compare(Key("k", 3, EntryType.Delete), Key("k", 3, EntryType.Put)) > 0);
        Assert.Equal(0, Comparer.Compare(Key("k", 3, EntryType.Put), Key("k", 3, EntryType.Put)));
    }

    [Fact]
    public void SeekKey_IsTheSmallestKeyVisibleAtItsSnapshot()
    {
        byte[] seek = Key("k", 5, EntryType.Put);

        Assert.True(Comparer.Compare(seek, Key("k", 6, EntryType.Delete)) > 0);
        Assert.True(Comparer.Compare(seek, Key("k", 5, EntryType.Put)) == 0);
        Assert.True(Comparer.Compare(seek, Key("k", 5, EntryType.Delete)) < 0);
        Assert.True(Comparer.Compare(seek, Key("k", 1, EntryType.Put)) < 0);
        Assert.True(Comparer.Compare(seek, Key("j", 1, EntryType.Put)) > 0);
    }

    [Fact]
    public void MaxSequenceSeparator_OrdersBeforeEveryEntryOfItsUserKey()
    {
        byte[] separator = new byte[9];
        InternalKey.Encode(separator, "b"u8, InternalKey.MaxSequenceTrailer);

        Assert.True(Comparer.Compare(separator, Key("b", InternalKey.MaxSequence, EntryType.Delete)) < 0);
        Assert.True(Comparer.Compare(separator, Key("b", 1, EntryType.Put)) < 0);
        Assert.True(Comparer.Compare(separator, Key("az", InternalKey.MaxSequence, EntryType.Put)) > 0);
    }

    [Fact]
    public void Compare_SplitOverloadAgreesWithEncodedOverload()
    {
        byte[] left = Key("abc", 7, EntryType.Put);
        byte[] right = Key("abc", 9, EntryType.Delete);

        Assert.Equal(
            Math.Sign(Comparer.Compare(left, right)),
            Math.Sign(Comparer.Compare("abc"u8, 0x701, "abc"u8, 0x900)));
        Assert.True(Comparer.CompareUserKeys(left, right) == 0);
        Assert.True(Comparer.CompareUserKeys(Key("a", 1, EntryType.Put), Key("b", 9, EntryType.Put)) < 0);
    }

    [Fact]
    public void Compare_DelegatesUserOrderingToTheDatabaseComparer()
    {
        var reverse = new InternalKeyComparer(new ReverseComparer());

        Assert.True(reverse.Compare(Key("a", 1, EntryType.Put), Key("b", 1, EntryType.Put)) > 0);
        Assert.True(reverse.Compare(Key("a", 2, EntryType.Put), Key("a", 1, EntryType.Put)) < 0);
        Assert.True(reverse.CompareUserKeys(Key("a", 1, EntryType.Put), Key("b", 1, EntryType.Put)) > 0);
    }

    [Fact]
    public void Compare_RejectsKeysShorterThanTrailer() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => Comparer.Compare(new byte[3], Key("a", 1, EntryType.Put)));

    [Fact]
    public void Sort_MatchesIndependentReferenceOrderForRandomKeys()
    {
        var random = new Random(Seed);
        for (int round = 0; round < 50; round++)
        {
            var entries = new List<(byte[] UserKey, ulong Sequence, EntryType Type, byte[] Encoded)>();
            for (int index = 0; index < 200; index++)
            {
                byte[] userKey = new byte[random.Next(1, 4)];
                for (int position = 0; position < userKey.Length; position++)
                {
                    userKey[position] = (byte)random.Next(0, 3) switch
                    {
                        0 => 0x00,
                        1 => 0x7F,
                        _ => 0xFF,
                    };
                }

                ulong sequence = random.Next(0, 4) == 0
                    ? InternalKey.MaxSequence - (ulong)random.Next(0, 3)
                    : (ulong)random.Next(1, 6);
                EntryType type = random.Next(0, 2) == 0 ? EntryType.Delete : EntryType.Put;
                entries.Add((userKey, sequence, type, Key(userKey, sequence, type)));
            }

            var actual = new List<byte[]>(entries.Count);
            foreach ((byte[] _, ulong _, EntryType _, byte[] encoded) in entries)
            {
                actual.Add(encoded);
            }

            actual.Sort((left, right) => Comparer.Compare(left, right));

            entries.Sort((left, right) =>
            {
                int byKey = ReferenceCompare(left.UserKey, right.UserKey);
                if (byKey != 0)
                {
                    return byKey;
                }

                int bySequence = right.Sequence.CompareTo(left.Sequence);
                return bySequence != 0 ? bySequence : ((byte)right.Type).CompareTo((byte)left.Type);
            });

            for (int index = 0; index < entries.Count; index++)
            {
                Assert.True(
                    entries[index].Encoded.AsSpan().SequenceEqual(actual[index]),
                    $"seed {Seed}, round {round}, position {index}: expected {Hex.Format(entries[index].Encoded)}, "
                    + $"got {Hex.Format(actual[index])}.");
            }
        }
    }

    [Fact]
    public void Compare_IsAntisymmetricAndTransitiveForRandomTriples()
    {
        var random = new Random(Seed + 1);
        for (int iteration = 0; iteration < 20_000; iteration++)
        {
            byte[] a = RandomKey(random);
            byte[] b = RandomKey(random);
            byte[] c = RandomKey(random);

            int ab = Math.Sign(Comparer.Compare(a, b));
            int ba = Math.Sign(Comparer.Compare(b, a));
            int bc = Math.Sign(Comparer.Compare(b, c));
            int ac = Math.Sign(Comparer.Compare(a, c));

            bool antisymmetric = ab == -ba && (ab != 0 || a.AsSpan().SequenceEqual(b));
            bool transitive = !(ab <= 0 && bc <= 0) || ac <= 0;
            Assert.True(
                antisymmetric && transitive,
                $"seed {Seed + 1}, iteration {iteration}: {Hex.Format(a)} / {Hex.Format(b)} / {Hex.Format(c)}.");
        }
    }

    private static byte[] RandomKey(Random random)
    {
        byte[] userKey = new byte[random.Next(1, 3)];
        for (int index = 0; index < userKey.Length; index++)
        {
            userKey[index] = (byte)random.Next(0, 3);
        }

        return Key(userKey, (ulong)random.Next(1, 4), random.Next(0, 2) == 0 ? EntryType.Delete : EntryType.Put);
    }

    private static int ReferenceCompare(byte[] left, byte[] right)
    {
        int shared = Math.Min(left.Length, right.Length);
        for (int index = 0; index < shared; index++)
        {
            if (left[index] != right[index])
            {
                return left[index] < right[index] ? -1 : 1;
            }
        }

        return left.Length.CompareTo(right.Length);
    }

    private static byte[] Key(string userKey, ulong sequence, EntryType type) =>
        Key(System.Text.Encoding.Latin1.GetBytes(userKey), sequence, type);

    private static byte[] Key(byte[] userKey, ulong sequence, EntryType type)
    {
        byte[] encoded = new byte[InternalKey.GetEncodedLength(userKey.Length)];
        InternalKey.Encode(encoded, userKey, sequence, type);
        return encoded;
    }

    private sealed class ReverseComparer : IKeyComparer
    {
        public string Name => "test.reverse";

        public int Compare(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right) => right.SequenceCompareTo(left);

        public void FindShortestSeparator(ReadOnlySpan<byte> start, ReadOnlySpan<byte> limit, IBufferWriter<byte> destination) =>
            destination.Write(start);

        public void FindShortSuccessor(ReadOnlySpan<byte> key, IBufferWriter<byte> destination) =>
            destination.Write(key);
    }
}
