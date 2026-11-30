using System.Buffers;
using Stratum.Engine.Cache;
using Stratum.Engine.Diagnostics;
using Stratum.Engine.MemTable;
using Stratum.Engine.SSTable;
using Stratum.Engine.Version;

namespace Stratum.Engine.Read;

/// <summary>Searches pinned sources in newest-first order without allocating on cached lookups.</summary>
internal sealed class PointReader(TableCache tableCache, EngineMetrics? metrics)
{
    public bool TryGet(ReadView view, ulong sequence, ReadOnlySpan<byte> userKey, IBufferWriter<byte> destination,
        bool fillCache)
    {
        long start = EngineMetrics.GetTimestamp();
        int probes = 0;
        sequence = Math.Min(sequence, view.Ceiling);
        try
        {
            MemTableLookupResult memory = ReadMemory(view.Active, sequence, userKey, destination);
            if (memory != MemTableLookupResult.NotFound)
            {
                return memory == MemTableLookupResult.Found;
            }

            foreach (MemTableSegment segment in view.Immutables)
            {
                memory = ReadMemory(segment, sequence, userKey, destination);
                if (memory != MemTableLookupResult.NotFound)
                {
                    return memory == MemTableLookupResult.Found;
                }
            }

            LsmVersion version = view.Version;
            ReadOnlySpan<FileMetadata> files = version.GetFiles(0);
            for (int index = files.Length - 1; index >= 0; index--)
            {
                FileMetadata file = files[index];
                if (file.ContainsUserKey(version.Comparer.UserComparer, userKey))
                {
                    TableLookupResult result = ReadTable(file, sequence, userKey, destination, fillCache, ref probes);
                    if (result != TableLookupResult.NotFound)
                    {
                        return result == TableLookupResult.Found;
                    }
                }
            }

            for (int level = 1; level < LsmVersion.LevelCount; level++)
            {
                if (version.TryGetFileForKey(level, userKey, out FileMetadata? file))
                {
                    TableLookupResult result = ReadTable(file!, sequence, userKey, destination, fillCache, ref probes);
                    if (result != TableLookupResult.NotFound)
                    {
                        return result == TableLookupResult.Found;
                    }
                }
            }

            return false;
        }
        finally
        {
            metrics?.RecordRead(EngineMetrics.ElapsedSeconds(start), probes);
        }
    }

    private static MemTableLookupResult ReadMemory(MemTableSegment segment, ulong sequence,
        ReadOnlySpan<byte> key, IBufferWriter<byte> destination)
    {
        MemTableLookupResult result = segment.Table.Get(key, sequence, out ReadOnlySpan<byte> value);
        if (result == MemTableLookupResult.Found && !value.IsEmpty)
        {
            destination.Write(value);
        }

        return result;
    }

    private TableLookupResult ReadTable(FileMetadata file, ulong sequence, ReadOnlySpan<byte> key,
        IBufferWriter<byte> destination, bool fillCache, ref int probes)
    {
        using TableCacheLease lease = ReadTableAccess.Borrow(tableCache, file);
        TableLookupResult result = lease.Reader.Get(key, sequence, destination, fillCache, out TableLookupTrace trace);
        if ((trace & TableLookupTrace.FilterChecked) != 0)
        {
            metrics?.RecordBloomCheck(BloomFilterKind.Key, (trace & TableLookupTrace.FilterRejected) != 0);
        }

        if ((trace & TableLookupTrace.DataBlockRead) != 0)
        {
            probes++;
        }

        return result;
    }
}
