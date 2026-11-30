using System.Diagnostics.CodeAnalysis;
using Stratum.Engine.SSTable;

namespace Stratum.Engine.Cache;

/// <summary>
/// Sharded, byte-bounded LRU cache of uncompressed table blocks keyed by (file number, block offset).
/// </summary>
/// <remarks>
/// <para>
/// One instance serves one open database, so the key carries no database identity. Each shard owns a lock, a
/// dictionary and an intrusive recency list; a hit allocates nothing. A cache entry holds one reference of its
/// <see cref="BlockBuffer"/> and every <see cref="TryGet"/> result is one more reference owned by the caller, so
/// eviction only drops the cache reference and a block in use is never invalidated. Pinned blocks therefore may
/// keep memory alive above the configured capacity until they are released.
/// </para>
/// <para>The class is fully thread-safe.</para>
/// </remarks>
internal sealed class BlockCache : IDisposable
{
    /// <summary>The fixed per-entry charge added to the block length.</summary>
    public const int EntryOverheadBytes = 96;

    private readonly Shard[] _shards;
    private readonly int _shardMask;
    private readonly long _shardCapacity;
    private long _hits;
    private long _misses;
    private long _pinnedBytes;

    /// <summary>Creates a cache.</summary>
    /// <param name="capacityBytes">The aggregate capacity in charged bytes; zero disables insertion.</param>
    /// <param name="shardCount">The number of shards, a power of two of at least one.</param>
    /// <exception cref="ArgumentOutOfRangeException">An argument is out of range or not a power of two.</exception>
    public BlockCache(long capacityBytes, int shardCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(capacityBytes);
        ArgumentOutOfRangeException.ThrowIfLessThan(shardCount, 1);
        if ((shardCount & (shardCount - 1)) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(shardCount), shardCount, "The shard count must be a power of two.");
        }

        CapacityBytes = capacityBytes;
        ShardCount = shardCount;
        _shardMask = shardCount - 1;
        _shardCapacity = (capacityBytes / shardCount) + (capacityBytes % shardCount == 0 ? 0 : 1);
        _shards = new Shard[shardCount];
        for (int index = 0; index < _shards.Length; index++)
        {
            _shards[index] = new Shard();
        }
    }

    /// <summary>Gets the aggregate capacity in charged bytes.</summary>
    public long CapacityBytes { get; }

    /// <summary>Gets the number of shards.</summary>
    public int ShardCount { get; }

    /// <summary>Gets the sum of the charges of all mapped entries.</summary>
    public long ResidentBytes
    {
        get
        {
            long total = 0;
            foreach (Shard shard in _shards)
            {
                lock (shard)
                {
                    total += shard.ResidentBytes;
                }
            }

            return total;
        }
    }

    /// <summary>Gets the number of mapped entries.</summary>
    public long EntryCount
    {
        get
        {
            long total = 0;
            foreach (Shard shard in _shards)
            {
                lock (shard)
                {
                    total += shard.Map.Count;
                }
            }

            return total;
        }
    }

    /// <summary>Gets the number of lookups that found a block.</summary>
    public long Hits => Volatile.Read(ref _hits);

    /// <summary>Gets the number of lookups that found nothing.</summary>
    public long Misses => Volatile.Read(ref _misses);

    /// <summary>
    /// Gets the summed length of distinct tracked blocks that currently have at least one holder other than a cache
    /// mapping (cache pins, transient reads and iterator positions).
    /// </summary>
    public long PinnedBytes => Volatile.Read(ref _pinnedBytes);

    /// <summary>Gets the number of lookups.</summary>
    public long Requests => Hits + Misses;

    internal void TrackPinnedBlock(BlockBuffer block) => block.TrackPins(this);

    internal void AddPinnedBytes(long delta) => Interlocked.Add(ref _pinnedBytes, delta);

    /// <summary>Looks up a block and pins it.</summary>
    /// <param name="fileNumber">The table file number.</param>
    /// <param name="blockOffset">The block offset in the file.</param>
    /// <param name="block">On a hit, the block with one added reference that the caller releases.</param>
    /// <returns><see langword="true"/> on a hit.</returns>
    public bool TryGet(ulong fileNumber, ulong blockOffset, [NotNullWhen(true)] out BlockBuffer? block)
    {
        var key = new CacheKey(fileNumber, blockOffset);
        Shard shard = _shards[ShardIndex(key)];
        lock (shard)
        {
            if (shard.Map.TryGetValue(key, out Entry? entry) && entry.Buffer.TryAddReference())
            {
                shard.MoveToFront(entry);
                block = entry.Buffer;
                Interlocked.Increment(ref _hits);
                return true;
            }
        }

        block = null;
        Interlocked.Increment(ref _misses);
        return false;
    }

    /// <summary>Maps a block, taking a reference of its own, and evicts least recently used entries of the shard.</summary>
    /// <param name="fileNumber">The table file number.</param>
    /// <param name="blockOffset">The block offset in the file.</param>
    /// <param name="block">The block; the caller keeps its own reference.</param>
    /// <returns><see langword="false"/> without taking a reference when the key is mapped, the charge exceeds the
    /// shard capacity, the capacity is zero or the cache is disposed.</returns>
    public bool TryInsert(ulong fileNumber, ulong blockOffset, BlockBuffer block)
    {
        ArgumentNullException.ThrowIfNull(block);
        long charge = (long)block.Length + EntryOverheadBytes;
        if (_shardCapacity == 0 || charge > _shardCapacity)
        {
            return false;
        }

        var key = new CacheKey(fileNumber, blockOffset);
        Shard shard = _shards[ShardIndex(key)];
        lock (shard)
        {
            if (shard.Disposed || shard.Map.ContainsKey(key))
            {
                return false;
            }

            block.TrackPins(this);
            if (!block.TryAddMappingReference())
            {
                return false;
            }

            while (shard.ResidentBytes + charge > _shardCapacity)
            {
                shard.Remove(shard.Tail!);
            }

            var entry = new Entry(key, block, charge);
            shard.Map.Add(key, entry);
            shard.PushFront(entry);
            shard.ResidentBytes += charge;
            return true;
        }
    }

    /// <summary>Drops every mapping of a file; pins stay valid.</summary>
    /// <param name="fileNumber">The table file number.</param>
    public void EraseFile(ulong fileNumber)
    {
        foreach (Shard shard in _shards)
        {
            lock (shard)
            {
                Entry? entry = shard.Head;
                while (entry is not null)
                {
                    Entry? next = entry.Next;
                    if (entry.Key.FileNumber == fileNumber)
                    {
                        shard.Remove(entry);
                    }

                    entry = next;
                }
            }
        }
    }

    /// <summary>Drops all mappings and refuses further inserts; pins stay valid.</summary>
    public void Dispose()
    {
        foreach (Shard shard in _shards)
        {
            lock (shard)
            {
                shard.Disposed = true;
                while (shard.Tail is not null)
                {
                    shard.Remove(shard.Tail);
                }
            }
        }
    }

    private int ShardIndex(CacheKey key)
    {
        ulong hash = (key.FileNumber * 0x9E3779B97F4A7C15UL) ^ (key.BlockOffset + 0xBF58476D1CE4E5B9UL);
        hash ^= hash >> 32;
        hash *= 0xD6E8FEB86659FD93UL;
        hash ^= hash >> 32;
        return (int)(hash & (ulong)_shardMask);
    }

    private readonly record struct CacheKey(ulong FileNumber, ulong BlockOffset);

    private sealed class Entry(CacheKey key, BlockBuffer buffer, long charge)
    {
        public CacheKey Key { get; } = key;

        public BlockBuffer Buffer { get; } = buffer;

        public long Charge { get; } = charge;

        public Entry? Prev { get; set; }

        public Entry? Next { get; set; }
    }

    private sealed class Shard
    {
        public Dictionary<CacheKey, Entry> Map { get; } = [];

        public Entry? Head { get; private set; }

        public Entry? Tail { get; private set; }

        public long ResidentBytes { get; set; }

        public bool Disposed { get; set; }

        public void PushFront(Entry entry)
        {
            entry.Prev = null;
            entry.Next = Head;
            if (Head is not null)
            {
                Head.Prev = entry;
            }

            Head = entry;
            Tail ??= entry;
        }

        public void MoveToFront(Entry entry)
        {
            if (Head == entry)
            {
                return;
            }

            Unlink(entry);
            PushFront(entry);
        }

        public void Remove(Entry entry)
        {
            Unlink(entry);
            Map.Remove(entry.Key);
            ResidentBytes -= entry.Charge;
            entry.Buffer.ReleaseMapping();
        }

        private void Unlink(Entry entry)
        {
            if (entry.Prev is not null)
            {
                entry.Prev.Next = entry.Next;
            }
            else
            {
                Head = entry.Next;
            }

            if (entry.Next is not null)
            {
                entry.Next.Prev = entry.Prev;
            }
            else
            {
                Tail = entry.Prev;
            }

            entry.Prev = null;
            entry.Next = null;
        }
    }
}
