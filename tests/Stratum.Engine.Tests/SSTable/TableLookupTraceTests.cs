using System.Buffers;
using System.Text;
using Stratum.Engine.SSTable;

namespace Stratum.Engine.Tests.SSTable;

public sealed class TableLookupTraceTests
{
    [Fact]
    public void ReportsFilterRejectionsAndDataBlockProbes()
    {
        using TableReader reader = TableTestSupport.Open(Build(bits: 10));
        var destination = new ArrayBufferWriter<byte>();

        Assert.Equal(TableLookupResult.Found, reader.Get("k010"u8, 100, destination, true, out TableLookupTrace found));
        Assert.Equal(TableLookupTrace.FilterChecked | TableLookupTrace.DataBlockRead, found);

        bool sawRejection = false;
        for (int candidate = 0; candidate < 1000 && !sawRejection; candidate++)
        {
            byte[] absent = Encoding.ASCII.GetBytes($"absent{candidate}");
            TableLookupResult result = reader.Get(absent, 100, destination, true, out TableLookupTrace trace);
            Assert.Equal(TableLookupResult.NotFound, result);
            Assert.True(trace.HasFlag(TableLookupTrace.FilterChecked));
            sawRejection = trace == (TableLookupTrace.FilterChecked | TableLookupTrace.FilterRejected);
        }

        Assert.True(sawRejection);
    }

    [Fact]
    public void WithoutAFilterOnlyProbesAreReported()
    {
        using TableReader reader = TableTestSupport.Open(Build(bits: 0));
        var destination = new ArrayBufferWriter<byte>();

        Assert.Equal(TableLookupResult.NotFound, reader.Get("k0105"u8, 100, destination, true, out TableLookupTrace inside));
        Assert.Equal(TableLookupTrace.DataBlockRead, inside);
        Assert.Equal(TableLookupResult.NotFound, reader.Get("zzz"u8, 100, destination, true, out TableLookupTrace beyond));
        Assert.Equal(TableLookupTrace.None, beyond);
        Assert.Equal(TableLookupResult.Found, reader.Get("k000"u8, 100, destination));
    }

    private static byte[] Build(int bits)
    {
        var entries = new List<KeyValuePair<byte[], byte[]>>();
        for (int index = 0; index < 40; index++)
        {
            entries.Add(new(TableTestSupport.Key($"k{index:D3}", (ulong)index + 1), Encoding.ASCII.GetBytes($"v{index}")));
        }

        return TableTestSupport.Build(entries, TableTestSupport.Options(target: 128, bits: bits));
    }
}
