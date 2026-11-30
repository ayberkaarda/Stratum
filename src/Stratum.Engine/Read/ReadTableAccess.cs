using Stratum.Engine.Cache;
using Stratum.Engine.Diagnostics;
using Stratum.Engine.Version;

namespace Stratum.Engine.Read;

/// <summary>Shared checked table borrowing and prefix-filter accounting.</summary>
internal static class ReadTableAccess
{
    public static TableCacheLease Borrow(TableCache cache, FileMetadata file)
    {
        try
        {
            return cache.Borrow(file.Number);
        }
        catch (FileNotFoundException)
        {
            throw new StratumCorruptionException("A referenced table is missing.", file.FileName);
        }
    }

    public static TableInternalIterator? Open(TableCache cache, FileMetadata file, IteratorSettings settings,
        EngineMetrics? metrics)
    {
        TableCacheLease lease = Borrow(cache, file);
        bool transferred = false;
        try
        {
            if (settings.Prefix is { } prefix && lease.Reader.PrefixFilter is not null)
            {
                bool rejected = !lease.Reader.PrefixMayMatch(prefix);
                metrics?.RecordBloomCheck(BloomFilterKind.Prefix, rejected);
                if (rejected)
                {
                    return null;
                }
            }

            // The adapter takes the lease even if its constructor fails.
            transferred = true;
            return new TableInternalIterator(lease, settings.FillCache);
        }
        finally
        {
            if (!transferred)
            {
                lease.Dispose();
            }
        }
    }
}
