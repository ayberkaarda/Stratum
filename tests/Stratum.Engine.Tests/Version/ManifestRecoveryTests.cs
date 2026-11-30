using Stratum.Engine.IO;
using Stratum.Engine.Version;
using Stratum.Engine.Wal;

namespace Stratum.Engine.Tests.Version;

public sealed class ManifestRecoveryTests
{
    [Theory]
    [InlineData(10)]
    [InlineData(40000)]
    public void RecordLimitCheckUsesValidatedFragmentLengths(int length)
    {
        var fs = new InMemoryFileSystem(); fs.CreateDirectory(VersionSetTests.DirectoryName);
        using IRandomAccessFile file = fs.CreateFile(ManifestPath);
        using var writer = new LogWriter(file, maxRecordLength: 100000);
        writer.AddRecord(new byte[length]); writer.Sync();
        Assert.True(ManifestTail.ExceedsRecordLimit(file, 0, length - 1));
        Assert.False(ManifestTail.ExceedsRecordLimit(file, 0, length));
        file.SetLength(file.Length - 1);
        Assert.False(ManifestTail.ExceedsRecordLimit(file, 0, length - 1));
    }

    private static VersionEdit Snapshot() => new()
    {
        IsSnapshot = true,
        ComparerName = "stratum.bytewise",
        PrefixExtractorName = "",
        LogNumber = 1,
        NextFileNumber = 100,
        LastSequence = 10,
    };

    private static InMemoryFileSystem Write(params VersionEdit[] edits)
    {
        var fs = new InMemoryFileSystem(); fs.CreateDirectory(VersionSetTests.DirectoryName);
        using (IRandomAccessFile file = fs.CreateFile(ManifestPath))
        {
            using var writer = new LogWriter(file, maxRecordLength: 1024 * 1024 * 1024);
            foreach (VersionEdit edit in edits) { writer.AddRecord(edit.Encode()); }
            writer.Sync();
        }
        fs.SyncDirectory(VersionSetTests.DirectoryName);
        CurrentFile.Replace(fs, VersionSetTests.DirectoryName, 2, 3);
        return fs;
    }

    private static string ManifestPath => Path.Combine(VersionSetTests.DirectoryName, DatabaseFileNames.Manifest(2));
    private static VersionSet Recover(InMemoryFileSystem fs, StratumOptions? options = null) =>
        VersionSet.Recover(fs, VersionSetTests.DirectoryName, options ?? new StratumOptions());

    [Fact]
    public void TornFinalEditAtEveryByteLeavesPriorStateAndBytesUntouched()
    {
        VersionEdit snapshot = Snapshot();
        var edit = new VersionEdit { LastSequence = 20 };
        edit.AddNewFile(0, VersionTestKeys.File(4, "apple", "pear"));
        int start = snapshot.Encode().Length + LogFormat.HeaderSize;
        int end = start + edit.Encode().Length + LogFormat.HeaderSize;
        for (int length = start; length < end; length++)
        {
            InMemoryFileSystem fs = Write(snapshot, edit);
            using (IRandomAccessFile file = fs.OpenFile(ManifestPath, writable: true)) { file.SetLength(length); file.FlushToDisk(); }
            fs.ClearBoundaries();
            using VersionSet recovered = Recover(fs);
            Assert.Equal(10UL, recovered.LastSequence); Assert.Equal(0, recovered.CurrentVersion.TotalFileCount);
            using IRandomAccessFile unchanged = fs.OpenFile(ManifestPath); Assert.Equal(length, unchanged.Length);
            Assert.DoesNotContain(fs.Boundaries, b => b.Operation is FileSystemOperation.Write or FileSystemOperation.Truncate);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DamagedMultifragmentTailIgnoresContinuationsButRejectsLaterCompleteRecord(bool laterRecord)
    {
        var large = new VersionEdit { LastSequence = 20 };
        for (ulong number = 4; number < 2004; number++) { large.AddNewFile(0, VersionTestKeys.File(number, "apple", "pear")); }
        large.NextFileNumber = 3000;
        VersionEdit snapshot = Snapshot();
        InMemoryFileSystem fs = laterRecord ? Write(snapshot, large, new VersionEdit { LastSequence = 21 }) : Write(snapshot, large);
        long offset = snapshot.Encode().Length + LogFormat.HeaderSize;
        using (IRandomAccessFile file = fs.OpenFile(ManifestPath, writable: true)) { file.Write(new byte[] { 0 }, offset + 10); file.FlushToDisk(); }
        if (laterRecord)
        {
            StratumCorruptionException error = Assert.Throws<StratumCorruptionException>(() => Recover(fs));
            Assert.Equal(offset, error.Offset); Assert.Equal("MANIFEST-000002", error.FileName);
        }
        else { using VersionSet recovered = Recover(fs); Assert.Equal(10UL, recovered.LastSequence); }
    }

    [Fact]
    public void CompleteRecordInSameDamagedBlockIsCorruption()
    {
        VersionEdit snapshot = Snapshot();
        InMemoryFileSystem fs = Write(snapshot, new VersionEdit { LastSequence = 11 }, new VersionEdit { LastSequence = 12 });
        long offset = snapshot.Encode().Length + LogFormat.HeaderSize;
        using (IRandomAccessFile file = fs.OpenFile(ManifestPath, writable: true)) { file.Write(new byte[] { 0 }, offset); file.FlushToDisk(); }
        Assert.Equal(offset, Assert.Throws<StratumCorruptionException>(() => Recover(fs)).Offset);
    }

    [Fact]
    public void CompleteMultifragmentRecordAfterDamageIsCorruption()
    {
        VersionEdit snapshot = Snapshot();
        var large = new VersionEdit { NextFileNumber = 3000 };
        for (ulong number = 4; number < 2004; number++) { large.AddNewFile(0, VersionTestKeys.File(number, "apple", "pear")); }
        InMemoryFileSystem fs = Write(snapshot, new VersionEdit { LastSequence = 11 }, large);
        long offset = snapshot.Encode().Length + LogFormat.HeaderSize;
        using (IRandomAccessFile file = fs.OpenFile(ManifestPath, writable: true)) { file.Write(new byte[] { 0 }, offset); file.FlushToDisk(); }
        Assert.Equal(offset, Assert.Throws<StratumCorruptionException>(() => Recover(fs)).Offset);
    }

    [Fact]
    public void CorruptStateMatrixIsRejected()
    {
        var absent = new VersionEdit(); absent.AddDeletedFile(0, 4);
        var duplicate = new VersionEdit(); duplicate.AddNewFile(0, VersionTestKeys.File(4, "a", "b"));
        VersionEdit initial = Snapshot(); initial.AddNewFile(0, VersionTestKeys.File(4, "a", "b"));
        var badBounds = new VersionEdit(); badBounds.AddNewFile(0, VersionTestKeys.File(5, "z", "a"));
        var overlap = new VersionEdit();
        overlap.AddNewFile(1, VersionTestKeys.File(5, "a", "m")); overlap.AddNewFile(1, VersionTestKeys.File(6, "m", "z"));
        var tooLarge = new VersionEdit(); tooLarge.AddNewFile(0, VersionTestKeys.File(100, "a", "z"));
        VersionEdit[] bad = [new() { LastSequence = 9 }, new() { NextFileNumber = 99 }, new() { LogNumber = 0 + 1, NextFileNumber = 1 },
            absent, badBounds, overlap, tooLarge, Snapshot()];
        foreach (VersionEdit edit in bad) { Assert.Throws<StratumCorruptionException>(() => Recover(Write(Snapshot(), edit))); }
        Assert.Throws<StratumCorruptionException>(() => Recover(Write(initial, duplicate)));
        Assert.Throws<StratumCorruptionException>(() => Recover(Write(new VersionEdit { LastSequence = 1 })));
        Assert.Throws<StratumCorruptionException>(() => Recover(Write()));
        VersionEdit logSnapshot = Snapshot(); logSnapshot.LogNumber = 10;
        Assert.Throws<StratumCorruptionException>(() => Recover(Write(logSnapshot, new VersionEdit { LogNumber = 9 })));
        VersionEdit invalidManifest = Snapshot(); invalidManifest.NextFileNumber = 2;
        Assert.Throws<StratumCorruptionException>(() => Recover(Write(invalidManifest)));
    }

    [Fact]
    public void IdentityChecksAndExtractorStickiness()
    {
        VersionEdit mismatch = Snapshot(); mismatch.ComparerName = "different";
        Assert.Equal(StratumErrorCode.IdentityMismatch, Assert.Throws<StratumException>(() => Recover(Write(mismatch))).Code);
        VersionEdit snapshot = Snapshot(); snapshot.PrefixExtractorName = "recorded";
        InMemoryFileSystem fs = Write(snapshot, new VersionEdit { PrefixExtractorName = "" });
        using (VersionSet versions = Recover(fs))
        {
            Assert.Equal("recorded", versions.RecordedPrefixExtractorName);
            versions.WriteSnapshotManifest();
        }
        using VersionSet reopened = Recover(fs); Assert.Equal("recorded", reopened.RecordedPrefixExtractorName);
        Assert.Equal(StratumErrorCode.IdentityMismatch, Assert.Throws<StratumException>(() =>
            Recover(fs, new StratumOptions { PrefixExtractor = new NamedExtractor("different") })).Code);
    }

    private sealed class NamedExtractor(string name) : IPrefixExtractor
    {
        public string Name => name;
        public bool InDomain(ReadOnlySpan<byte> key) => !key.IsEmpty;
        public ReadOnlySpan<byte> ExtractPrefix(ReadOnlySpan<byte> key) => key[..1];
        public PrefixBounds GetBounds(ReadOnlySpan<byte> prefix) => new(prefix.ToArray(), ReadOnlyMemory<byte>.Empty);
    }
}
