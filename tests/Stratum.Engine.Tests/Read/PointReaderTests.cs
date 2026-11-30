using System.Buffers;
using Stratum.Engine.MemTable;
using Stratum.Engine.Read;
using Stratum.Engine.Version;

namespace Stratum.Engine.Tests.Read;

[Collection(AllocationTestGroup.Name)]
public sealed class PointReaderTests
{
    [Fact]
    public void MultipleImmutablesAreSearchedNewestFirst()
    {
        using var fixture = new ReadFixture();
        fixture.Table(0, 1, new ReadFixture.Entry("k", 1, "table"));
        var older = new MemTableSegment(new SkipListMemTable(Stratum.Engine.Primitives.Comparers.InternalKeyComparer.Bytewise, 3), 998);
        older.Table.Add(2, EntryType.Put, "k"u8, "older"u8);
        fixture.Immutable.Table.Add(3, EntryType.Delete, "k"u8, []);
        fixture.Active.Table.Add(4, EntryType.Put, "k"u8, "active"u8);
        ReadView original = fixture.View();
        var view = new ReadView(fixture.Active, [fixture.Immutable, older], original.Version, 4);
        original.Release();
        var reader = new PointReader(fixture.Tables, null);
        var destination = new ArrayBufferWriter<byte>();
        try
        {
            Assert.True(reader.TryGet(view, 2, "k"u8, destination, true));
            Assert.Equal("older"u8.ToArray(), destination.WrittenSpan.ToArray());
            destination.Clear();
            Assert.False(reader.TryGet(view, 3, "k"u8, destination, true));
            Assert.Equal(0, destination.WrittenCount);
            Assert.True(reader.TryGet(view, 4, "k"u8, destination, true));
            Assert.Equal("active"u8.ToArray(), destination.WrittenSpan.ToArray());
        }
        finally
        {
            view.Release();
        }
    }

    [Fact]
    public void SourceOrderCeilingsTombstonesAndEmptyValues()
    {
        using var fixture = new ReadFixture();
        fixture.Table(6, 1, new ReadFixture.Entry("k", 1, "deep"));
        fixture.Table(1, 2, new ReadFixture.Entry("k", 2, "level-one"));
        fixture.Table(0, 3, new ReadFixture.Entry("k", 3, "older-zero"));
        fixture.Table(0, 4, new ReadFixture.Entry("k", 4, "newer-zero"), new ReadFixture.Entry("z", 5, ""));
        fixture.Immutable.Table.Add(6, EntryType.Put, "k"u8, "immutable"u8);
        fixture.Active.Table.Add(7, EntryType.Put, "k"u8, "active"u8);
        fixture.Active.Table.Add(8, EntryType.Delete, "k"u8, []);
        ReadView view = fixture.View(7);
        var reader = new PointReader(fixture.Tables, null);
        var destination = new ArrayBufferWriter<byte>();
        try
        {
            string[] expected = ["deep", "level-one", "older-zero", "newer-zero", "newer-zero", "immutable", "active"];
            for (ulong sequence = 1; sequence <= 7; sequence++)
            {
                destination.Clear();
                Assert.True(reader.TryGet(view, sequence, "k"u8, destination, true));
                Assert.Equal(expected[sequence - 1], System.Text.Encoding.UTF8.GetString(destination.WrittenSpan));
            }

            destination.Clear();
            Assert.True(reader.TryGet(view, 99, "k"u8, destination, true));
            Assert.Equal("active"u8.ToArray(), destination.WrittenSpan.ToArray());
            view.PublishCeiling(8);
            destination.Clear();
            Assert.False(reader.TryGet(view, 8, "k"u8, destination, true));
            Assert.Equal(0, destination.WrittenCount);
            Assert.True(reader.TryGet(view, 8, "z"u8, destination, false));
            Assert.Equal(0, destination.WrittenCount);
            Assert.False(reader.TryGet(view, 0, "k"u8, destination, true));
            Assert.False(reader.TryGet(view, 8, "missing"u8, destination, true));
        }
        finally
        {
            view.Release();
        }
    }

    [Fact]
    public void TombstoneInImmutableOrTableStopsTheSearch()
    {
        using var fixture = new ReadFixture();
        fixture.Table(2, 1, new ReadFixture.Entry("k", 1, "deep"), new ReadFixture.Entry("m", 2, "deep"));
        fixture.Table(0, 2, new ReadFixture.Entry("m", 3, null));
        fixture.Immutable.Table.Add(4, EntryType.Delete, "k"u8, []);
        ReadView view = fixture.View();
        try
        {
            var reader = new PointReader(fixture.Tables, null);
            var destination = new ArrayBufferWriter<byte>();
            Assert.False(reader.TryGet(view, 4, "k"u8, destination, true));
            Assert.False(reader.TryGet(view, 4, "m"u8, destination, true));
            Assert.Equal(0, destination.WrittenCount);
        }
        finally
        {
            view.Release();
        }
    }

    [Fact]
    public void DeeperLevelOpensOnlyItsBinarySearchCandidate()
    {
        using var fixture = new ReadFixture();
        for (int level = 1; level <= 6; level++)
        {
            fixture.Table(level, (ulong)(level * 10), new ReadFixture.Entry("a", 1, "a"));
            fixture.Table(level, (ulong)(level * 10 + 1), new ReadFixture.Entry("m", 2, "m"), new ReadFixture.Entry("z", 3, "z"));
            fixture.FileSystem.DeleteFile(Path.Combine("db", DatabaseName((ulong)(level * 10))));
        }

        ReadView view = fixture.View();
        try
        {
            var reader = new PointReader(fixture.Tables, null);
            var destination = new ArrayBufferWriter<byte>();
            Assert.False(reader.TryGet(view, 100, "n"u8, destination, true));
            Assert.Equal(6, fixture.Tables.EntryCount);
            Assert.True(reader.TryGet(view, 100, "m"u8, destination, true));
        }
        finally
        {
            view.Release();
        }
    }

    [Fact]
    public void MissingReferencedFileIsCorruption()
    {
        using var fixture = new ReadFixture();
        FileMetadata file = fixture.Table(0, 1, new ReadFixture.Entry("k", 1, "v"));
        fixture.FileSystem.DeleteFile(Path.Combine("db", file.FileName));
        ReadView view = fixture.View();
        try
        {
            var reader = new PointReader(fixture.Tables, null);
            StratumCorruptionException error = Assert.Throws<StratumCorruptionException>(() =>
                reader.TryGet(view, 1, "k"u8, new ArrayBufferWriter<byte>(), true));
            Assert.Equal(file.FileName, error.FileName);
        }
        finally
        {
            view.Release();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CachedGetsAllocateZeroBytes(bool table)
    {
        using var fixture = new ReadFixture();
        if (table)
        {
            fixture.Table(0, 1, new ReadFixture.Entry("k", 1, "value"));
        }
        else
        {
            fixture.Active.Table.Add(1, EntryType.Put, "k"u8, "value"u8);
        }

        ReadView view = fixture.View();
        try
        {
            var reader = new PointReader(fixture.Tables, null);
            var destination = new ArrayBufferWriter<byte>(100);
            long allocated = AllocationMeter.MeasureSteadyState(_ =>
            {
                destination.Clear();
                if (!reader.TryGet(view, 1, "k"u8, destination, true) || destination.WrittenCount != 5)
                {
                    throw new InvalidOperationException("Lookup returned an incorrect value.");
                }
            }, 10000);
            Assert.Equal(0, allocated);
        }
        finally
        {
            view.Release();
        }
    }

    private static string DatabaseName(ulong number) => Stratum.Engine.IO.DatabaseFileNames.Table((long)number);
}
