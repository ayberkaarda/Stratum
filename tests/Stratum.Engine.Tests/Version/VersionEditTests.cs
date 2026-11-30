using System.Buffers;
using System.Diagnostics;
using System.Text;
using Stratum.Engine.Primitives;
using Stratum.Engine.Primitives.Comparers;
using Stratum.Engine.Tests.Primitives;
using Stratum.Engine.Version;
using static Stratum.Engine.Tests.Version.VersionTestKeys;

namespace Stratum.Engine.Tests.Version;

public sealed class VersionEditTests
{
    private const string Manifest = "MANIFEST-000001";

    private const string GoldenFlushEdit =
        "02 04 03 06 04 02 07 00 05 d2 09 "
        + "0d 61 70 70 6c 65 01 01 00 00 00 00 00 00 "
        + "0f 61 70 72 69 63 6f 74 01 02 00 00 00 00 00 00 "
        + "01 02";

    [Fact]
    public void LargeReverseOrderedEditDecodesWithinTimeBudget()
    {
        const int Count = 80_000;
        var writer = new ArrayBufferWriter<byte>();
        byte[] key = Key("k", 1);
        for (int number = Count; number >= 1; number--)
        {
            Varint.Write(writer, 7u);
            Varint.Write(writer, (uint)(number % 7));
            Varint.Write(writer, (ulong)number);
            Varint.Write(writer, 0u);
            Varint.WriteSlice(writer, key);
            Varint.WriteSlice(writer, key);
            Varint.Write(writer, 1u);
            Varint.Write(writer, 1u);
        }

        var timer = Stopwatch.StartNew();
        var edit = VersionEdit.Decode(writer.WrittenSpan, Manifest, 0);
        timer.Stop();
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(5), $"Decoding took {timer.Elapsed}.");
        Assert.Equal(Count, edit.NewFiles.Count);
        for (int index = 1; index < Count; index++)
        {
            NewFileEntry before = edit.NewFiles[index - 1];
            NewFileEntry after = edit.NewFiles[index];
            Assert.True(before.Level < after.Level
                || (before.Level == after.Level && before.File.Number < after.File.Number));
        }
    }

    [Fact]
    public void FlushResultEncodesToTheFormatGoldenVector()
    {
        var edit = new VersionEdit { LogNumber = 4, NextFileNumber = 6, LastSequence = 2 };
        edit.AddNewFile(0, new FileMetadata(5, 1234, Key("apple", 1), Key("apricot", 2), 1, 2));

        byte[] encoded = edit.Encode();

        Assert.Equal(43, encoded.Length);
        Assert.Equal(Hex.Parse(GoldenFlushEdit), encoded);
    }

    [Fact]
    public void FlushResultGoldenVectorDecodes()
    {
        var edit = VersionEdit.Decode(Hex.Parse(GoldenFlushEdit), Manifest, 0);

        Assert.Equal(4UL, edit.LogNumber);
        Assert.Equal(6UL, edit.NextFileNumber);
        Assert.Equal(2UL, edit.LastSequence);
        Assert.Null(edit.ComparerName);
        Assert.Null(edit.PrefixExtractorName);
        Assert.False(edit.IsSnapshot);
        NewFileEntry added = Assert.Single(edit.NewFiles);
        Assert.Equal(0, added.Level);
        Assert.Equal(5UL, added.File.Number);
        Assert.Equal(1234, added.File.Size);
        Assert.Equal(Key("apple", 1), added.File.Smallest.ToArray());
        Assert.Equal(Key("apricot", 2), added.File.Largest.ToArray());
        Assert.Equal(1UL, added.File.SmallestSequence);
        Assert.Equal(2UL, added.File.LargestSequence);
        Assert.Empty(edit.DeletedFiles);
        Assert.Empty(edit.CompactPointers);
    }

    [Fact]
    public void ComparerNameEncodesToTheFormatGoldenVector()
    {
        var edit = new VersionEdit { ComparerName = "stratum.bytewise" };

        Assert.Equal(Hex.Parse("01 10 73 74 72 61 74 75 6d 2e 62 79 74 65 77 69 73 65"), edit.Encode());
    }

    [Fact]
    public void WriterOrderIsCanonicalRegardlessOfInsertionOrder()
    {
        VersionEdit first = CreateSnapshotEdit(reverse: false);
        VersionEdit second = CreateSnapshotEdit(reverse: true);

        byte[] encoded = first.Encode();
        Assert.Equal(encoded, second.Encode());

        var decoded = VersionEdit.Decode(encoded, Manifest, 0);
        Assert.Equal(encoded, decoded.Encode());
        Assert.True(decoded.IsSnapshot);
        Assert.Equal("stratum.bytewise", decoded.ComparerName);
        Assert.Equal(string.Empty, decoded.PrefixExtractorName);
        Assert.Equal([0, 3], decoded.CompactPointers.Select(static pointer => pointer.Level));
        Assert.Equal([(0, 9UL), (1, 7UL), (1, 8UL)], decoded.NewFiles.Select(static file => (file.Level, file.File.Number)));
    }

    [Fact]
    public void ReaderAcceptsFieldsInAnyOrder()
    {
        var canonical = new VersionEdit { LogNumber = 3, LastSequence = 9, PrefixExtractorName = "fixed3" };
        canonical.AddDeletedFile(2, 11);
        canonical.AddDeletedFile(1, 12);
        canonical.SetCompactPointer(4, Key("m", 5));
        canonical.AddNewFile(2, File(13, "a", "b"));
        byte[] expected = canonical.Encode();

        byte[] scrambled = Concat(
            Field(new VersionEdit { PrefixExtractorName = "fixed3" }),
            Field(Deleted(1, 12)),
            Field(new VersionEdit { LastSequence = 9 }),
            Field(Added(2, File(13, "a", "b"))),
            Field(Pointer(4, Key("m", 5))),
            Field(Deleted(2, 11)),
            Field(new VersionEdit { LogNumber = 3 }));

        Assert.Equal(expected, VersionEdit.Decode(scrambled, Manifest, 0).Encode());
    }

    [Fact]
    public void EmptyEditEncodesToNothingAndDecodesBack()
    {
        var edit = new VersionEdit();

        Assert.True(edit.IsEmpty);
        Assert.Empty(edit.Encode());
        Assert.True(VersionEdit.Decode([], Manifest, 0).IsEmpty);
    }

    [Fact]
    public void IsEmptyTurnsFalseForEveryField()
    {
        Assert.False(new VersionEdit { ComparerName = "c" }.IsEmpty);
        Assert.False(new VersionEdit { LogNumber = 1 }.IsEmpty);
        Assert.False(new VersionEdit { NextFileNumber = 1 }.IsEmpty);
        Assert.False(new VersionEdit { LastSequence = 0 }.IsEmpty);
        Assert.False(new VersionEdit { PrefixExtractorName = string.Empty }.IsEmpty);
        Assert.False(new VersionEdit { IsSnapshot = true }.IsEmpty);
        Assert.False(Pointer(0, Key("a")).IsEmpty);
        Assert.False(Deleted(0, 1).IsEmpty);
        Assert.False(Added(0, File(1, "a", "b")).IsEmpty);
    }

    [Fact]
    public void SetCompactPointerReplacesThePointerOfALevel()
    {
        var edit = new VersionEdit();
        edit.SetCompactPointer(2, Key("a"));
        edit.SetCompactPointer(1, Key("b"));
        edit.SetCompactPointer(2, Key("c"));

        Assert.Equal([1, 2], edit.CompactPointers.Select(static pointer => pointer.Level));
        Assert.Equal(Key("c"), edit.CompactPointers[1].InternalKey.ToArray());
    }

    [Fact]
    public void SettersRejectOutOfRangeValues()
    {
        var edit = new VersionEdit();

        Assert.Throws<ArgumentException>(() => edit.ComparerName = string.Empty);
        Assert.Throws<ArgumentException>(() => edit.ComparerName = new string('x', 256));
        Assert.Throws<ArgumentException>(() => edit.ComparerName = "\ud800");
        Assert.Throws<ArgumentException>(() => edit.PrefixExtractorName = new string('x', 256));
        Assert.Throws<ArgumentOutOfRangeException>(() => edit.LogNumber = 0);
        Assert.Throws<ArgumentOutOfRangeException>(() => edit.LogNumber = (ulong)long.MaxValue + 1);
        Assert.Throws<ArgumentOutOfRangeException>(() => edit.NextFileNumber = 0);
        Assert.Throws<ArgumentOutOfRangeException>(() => edit.NextFileNumber = VersionEdit.MaxNextFileNumber + 1);
        Assert.Throws<ArgumentOutOfRangeException>(() => edit.LastSequence = InternalKey.MaxSequence + 1);
        Assert.Throws<ArgumentOutOfRangeException>(() => edit.SetCompactPointer(7, Key("a")));
        Assert.Throws<ArgumentException>(() => edit.SetCompactPointer(0, [1, 2, 3]));
        Assert.Throws<ArgumentOutOfRangeException>(() => edit.AddDeletedFile(-1, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => edit.AddDeletedFile(0, 0));
        Assert.Throws<ArgumentNullException>(() => edit.AddNewFile(0, null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => edit.AddNewFile(7, File(1, "a", "b")));

        edit.ComparerName = null;
        edit.PrefixExtractorName = string.Empty;
        edit.LogNumber = null;
        edit.NextFileNumber = VersionEdit.MaxNextFileNumber;
        edit.LastSequence = InternalKey.MaxSequence;
        Assert.Equal(VersionEdit.MaxNextFileNumber, edit.NextFileNumber);
    }

    [Fact]
    public void DuplicateDeletionsAndNewFileNumbersAreRejected()
    {
        var edit = new VersionEdit();
        edit.AddDeletedFile(1, 5);
        edit.AddNewFile(1, File(6, "a", "b"));

        Assert.Throws<ArgumentException>(() => edit.AddDeletedFile(1, 5));
        Assert.Throws<ArgumentException>(() => edit.AddNewFile(2, File(6, "c", "d")));
        edit.AddDeletedFile(2, 5);
        edit.AddNewFile(1, File(5, "c", "d"));
        Assert.Equal(2, edit.DeletedFiles.Count);
        Assert.Equal(2, edit.NewFiles.Count);
    }

    [Theory]
    [InlineData("ComparerName")]
    [InlineData("LogNumber")]
    [InlineData("NextFileNumber")]
    [InlineData("LastSequence")]
    [InlineData("PrefixExtractorName")]
    [InlineData("DeletedFile")]
    public void IncompleteSnapshotCannotBeEncodedOrDecoded(string defect)
    {
        VersionEdit edit = CreateSnapshotEdit(reverse: false);
        switch (defect)
        {
            case "ComparerName":
                edit.ComparerName = null;
                break;
            case "LogNumber":
                edit.LogNumber = null;
                break;
            case "NextFileNumber":
                edit.NextFileNumber = null;
                break;
            case "LastSequence":
                edit.LastSequence = null;
                break;
            case "PrefixExtractorName":
                edit.PrefixExtractorName = null;
                break;
            default:
                edit.AddDeletedFile(1, 99);
                break;
        }

        Assert.Throws<InvalidOperationException>(edit.Encode);
        edit.IsSnapshot = false;
        byte[] record = Concat(edit.Encode(), [9]);
        StratumCorruptionException error = Assert.Throws<StratumCorruptionException>(
            () => VersionEdit.Decode(record, Manifest, 77));
        Assert.Equal(Manifest, error.FileName);
        Assert.Equal(77, error.Offset);
    }

    [Theory]
    [InlineData("0a", "unknown tag 10")]
    [InlineData("00", "unknown tag 0")]
    [InlineData("80", "tag truncated")]
    [InlineData("02 00", "LogNumber out of range")]
    [InlineData("02 01 02 02", "repeated LogNumber")]
    [InlineData("03 00", "NextFileNumber out of range")]
    [InlineData("03 81 80 80 80 80 80 80 80 80 01", "NextFileNumber out of range")]
    [InlineData("04 80 80 80 80 80 80 80 80 01", "LastSequence out of range")]
    [InlineData("04 01 04 01", "repeated LastSequence")]
    [InlineData("01 00", "ComparerName is empty")]
    [InlineData("01 02 ff fe", "ComparerName is not valid UTF-8")]
    [InlineData("01 01 61 01 01 62", "repeated ComparerName")]
    [InlineData("08 01 ff", "PrefixExtractorName is not valid UTF-8")]
    [InlineData("08 00 08 00", "repeated PrefixExtractorName")]
    [InlineData("09 09", "repeated SnapshotMarker")]
    [InlineData("06 07 01", "level 7 outside 0..6")]
    [InlineData("06 01 00", "DeletedFile number out of range")]
    [InlineData("06 01 05 06 01 05", "repeated DeletedFile")]
    [InlineData("05 00 09 61 01 01", "CompactPointer key truncated")]
    [InlineData("05 00 03 61 01 01", "CompactPointer key: shorter than")]
    [InlineData("05 00 09 61 00 00 00 00 00 00 00 00", "CompactPointer key: sequence number 0")]
    [InlineData("05 00 09 61 02 01 00 00 00 00 00 00", "CompactPointer key: undefined value type")]
    [InlineData("05 00 09 61 01 01 00 00 00 00 00 00 05 00 09 62 01 01 00 00 00 00 00 00", "repeated CompactPointer for level 0")]
    [InlineData("07 00 00", "NewFile number out of range")]
    [InlineData("07 00 05 80 80 80 80 80 80 80 80 80 80 01", "NewFile size longer than")]
    [InlineData("07 00 05 01 09 61 01 01 00 00 00 00 00 00 09 62 01 02 00 00 00 00 00 00 02 01", "NewFile smallest_sequence > largest_sequence")]
    [InlineData("07 00 05 01 09 61 01 01 00 00 00 00 00 00 09 62 01 02 00 00 00 00 00 00 00 01", "NewFile smallest_sequence out of range")]
    [InlineData("07 00 05 01 09 61 01 01 00 00 00 00 00 00 09 62 01 02 00 00 00 00 00 00 01", "NewFile largest_sequence truncated")]
    public void MalformedRecordsAreCorruption(string hex, string reason)
    {
        StratumCorruptionException error = Assert.Throws<StratumCorruptionException>(
            () => VersionEdit.Decode(Hex.Parse(hex), Manifest, 4096));

        Assert.Equal(Manifest, error.FileName);
        Assert.Equal(4096, error.Offset);
        Assert.Contains(reason, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RepeatedNewFileNumberIsCorruption()
    {
        byte[] record = Concat(Added(0, File(5, "a", "b")).Encode(), Added(1, File(5, "c", "d")).Encode());

        StratumCorruptionException error = Assert.Throws<StratumCorruptionException>(
            () => VersionEdit.Decode(record, Manifest, 0));
        Assert.Contains("repeated NewFile number", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void NewFileSizeAboveTheSignedRangeIsCorruption()
    {
        byte[] record = Concat(
            Hex.Parse("07 00 05 80 80 80 80 80 80 80 80 80 01"),
            Hex.Parse("09 61 01 01 00 00 00 00 00 00 09 62 01 01 00 00 00 00 00 00 01 01"));

        StratumCorruptionException error = Assert.Throws<StratumCorruptionException>(
            () => VersionEdit.Decode(record, Manifest, 0));
        Assert.Contains("NewFile size out of range", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryTruncationOfAValidRecordDecodesOrFailsAsCorruption()
    {
        byte[] record = CreateSnapshotEdit(reverse: false).Encode();
        for (int length = 0; length < record.Length; length++)
        {
            try
            {
                VersionEdit.Decode(record.AsSpan(0, length), Manifest, 0);
            }
            catch (StratumCorruptionException)
            {
            }
        }
    }

    [Fact]
    public void RandomBytesDecodeOrFailAsCorruption()
    {
        const int Seed = 20261130;
        var random = new Random(Seed);
        byte[] valid = CreateSnapshotEdit(reverse: false).Encode();
        for (int iteration = 0; iteration < 20000; iteration++)
        {
            byte[] record;
            if (iteration % 2 == 0)
            {
                record = new byte[random.Next(0, 64)];
                random.NextBytes(record);
            }
            else
            {
                record = (byte[])valid.Clone();
                record[random.Next(record.Length)] ^= (byte)(1 << random.Next(8));
            }

            try
            {
                var decoded = VersionEdit.Decode(record, Manifest, 0);
                decoded.ValidateKeyOrder(InternalKeyComparer.Bytewise, Manifest, 0);
                Assert.Equal(decoded.Encode(), VersionEdit.Decode(decoded.Encode(), Manifest, 0).Encode());
            }
            catch (StratumCorruptionException)
            {
            }
        }
    }

    [Fact]
    public void ValidateKeyOrderRejectsSmallestAboveLargest()
    {
        var edit = new VersionEdit();
        edit.AddNewFile(0, new FileMetadata(3, 10, Key("b"), Key("a"), 1, 1));
        edit.AddNewFile(0, new FileMetadata(4, 10, Key("a", 2), Key("a", 1), 1, 2));
        byte[] record = edit.Encode();
        var decoded = VersionEdit.Decode(record, Manifest, 12);

        StratumCorruptionException error = Assert.Throws<StratumCorruptionException>(
            () => decoded.ValidateKeyOrder(InternalKeyComparer.Bytewise, Manifest, 12));
        Assert.Equal(12, error.Offset);
        Assert.Contains("file 3", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ArgumentsOfDecodeAndEncodeAreChecked()
    {
        Assert.Throws<ArgumentException>(() => VersionEdit.Decode([], string.Empty, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => VersionEdit.Decode([], Manifest, -1));
        Assert.Throws<ArgumentNullException>(() => new VersionEdit().EncodeTo(null!));
        Assert.Throws<ArgumentNullException>(() => new VersionEdit().ValidateKeyOrder(null!, Manifest, 0));
    }

    [Fact]
    public void LongNamesAndKeysRoundTrip()
    {
        string name = new('n', VersionEdit.MaxNameBytes);
        byte[] longKey = new byte[InternalKey.MaxUserKeyLength + InternalKey.TrailerSize];
        longKey.AsSpan(0, InternalKey.MaxUserKeyLength).Fill(0x7a);
        InternalKey.Encode(longKey, longKey.AsSpan(0, InternalKey.MaxUserKeyLength), InternalKey.MaxSequence, EntryType.Delete);
        var edit = new VersionEdit
        {
            ComparerName = name,
            PrefixExtractorName = "ü" + new string('p', 253),
            LogNumber = FileMetadata.MaxFileNumber,
            NextFileNumber = VersionEdit.MaxNextFileNumber,
            LastSequence = InternalKey.MaxSequence,
        };
        edit.SetCompactPointer(6, longKey);
        edit.AddNewFile(6, new FileMetadata(FileMetadata.MaxFileNumber, long.MaxValue, longKey, longKey,
            InternalKey.MaxSequence, InternalKey.MaxSequence));

        var decoded = VersionEdit.Decode(edit.Encode(), Manifest, 0);

        Assert.Equal(name, decoded.ComparerName);
        Assert.Equal(edit.PrefixExtractorName, decoded.PrefixExtractorName);
        Assert.Equal(edit.Encode(), decoded.Encode());
        Assert.Equal(255, Encoding.UTF8.GetByteCount(decoded.PrefixExtractorName!));
    }

    private static VersionEdit CreateSnapshotEdit(bool reverse)
    {
        var edit = new VersionEdit
        {
            IsSnapshot = true,
            ComparerName = "stratum.bytewise",
            LogNumber = 10,
            NextFileNumber = 12,
            LastSequence = 40,
            PrefixExtractorName = string.Empty,
        };
        FileMetadata[] files = [File(7, "a", "c"), File(8, "d", "f"), File(9, "a", "z")];
        int[] levels = [1, 1, 0];
        if (reverse)
        {
            edit.SetCompactPointer(3, Key("q", 4));
            edit.SetCompactPointer(0, Key("k", 3));
            for (int index = files.Length - 1; index >= 0; index--)
            {
                edit.AddNewFile(levels[index], files[index]);
            }
        }
        else
        {
            edit.SetCompactPointer(0, Key("k", 3));
            edit.SetCompactPointer(3, Key("q", 4));
            for (int index = 0; index < files.Length; index++)
            {
                edit.AddNewFile(levels[index], files[index]);
            }
        }

        return edit;
    }

    private static VersionEdit Deleted(int level, ulong number)
    {
        var edit = new VersionEdit();
        edit.AddDeletedFile(level, number);
        return edit;
    }

    private static VersionEdit Added(int level, FileMetadata file)
    {
        var edit = new VersionEdit();
        edit.AddNewFile(level, file);
        return edit;
    }

    private static VersionEdit Pointer(int level, byte[] key)
    {
        var edit = new VersionEdit();
        edit.SetCompactPointer(level, key);
        return edit;
    }

    private static byte[] Field(VersionEdit edit) => edit.Encode();

    private static byte[] Concat(params byte[][] parts)
    {
        var output = new List<byte>();
        foreach (byte[] part in parts)
        {
            output.AddRange(part);
        }

        return [.. output];
    }
}
