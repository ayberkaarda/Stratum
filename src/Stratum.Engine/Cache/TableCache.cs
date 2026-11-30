using Stratum.Engine.IO;
using Stratum.Engine.Primitives.Comparers;
using Stratum.Engine.SSTable;

namespace Stratum.Engine.Cache;

/// <summary>Bounds the number of open <see cref="TableReader"/> instances; least recently borrowed readers go first.</summary>
/// <remarks>
/// A reader that is unmapped (evicted, erased or the cache is disposed) is disposed only when its last lease has been
/// released, so a reader is never closed while borrowed. Borrowed readers that were unmapped may keep the number of
/// open readers above <see cref="Capacity"/> until they are released. The class is fully thread-safe.
/// </remarks>
internal sealed class TableCache : IDisposable
{
    private readonly IFileSystem _fileSystem;
    private readonly string _databaseDirectory;
    private readonly InternalKeyComparer _comparer;
    private readonly IPrefixExtractor? _prefixExtractor;
    private readonly BlockCache? _blockCache;
    private readonly Dictionary<ulong, Slot> _map = [];
    private readonly Lock _gate = new();
    private Slot? _head;
    private Slot? _tail;
    private long _metadataBytes;
    private bool _disposed;

    /// <summary>Creates a table cache.</summary>
    /// <param name="fileSystem">The file system that opens table files.</param>
    /// <param name="databaseDirectory">The database directory.</param>
    /// <param name="capacity">The maximum number of retained readers; zero retains none.</param>
    /// <param name="comparer">The database comparer.</param>
    /// <param name="prefixExtractor">The configured prefix extractor, if any.</param>
    /// <param name="blockCache">The shared block cache, if any.</param>
    public TableCache(IFileSystem fileSystem, string databaseDirectory, int capacity, InternalKeyComparer comparer,
        IPrefixExtractor? prefixExtractor, BlockCache? blockCache)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        ArgumentException.ThrowIfNullOrEmpty(databaseDirectory);
        ArgumentOutOfRangeException.ThrowIfNegative(capacity);
        ArgumentNullException.ThrowIfNull(comparer);
        _fileSystem = fileSystem;
        _databaseDirectory = databaseDirectory;
        Capacity = capacity;
        _comparer = comparer;
        _prefixExtractor = prefixExtractor;
        _blockCache = blockCache;
    }

    /// <summary>Gets the maximum number of retained readers.</summary>
    public int Capacity { get; }

    /// <summary>Gets the number of mapped readers.</summary>
    public int EntryCount
    {
        get
        {
            lock (_gate)
            {
                return _map.Count;
            }
        }
    }

    /// <summary>Gets the resident metadata bytes of all mapped readers.</summary>
    public long MetadataBytes
    {
        get
        {
            lock (_gate)
            {
                return _metadataBytes;
            }
        }
    }

    /// <summary>Returns the reader of a table, opening it on a miss.</summary>
    /// <param name="fileNumber">The table file number.</param>
    /// <returns>A lease that the caller disposes exactly once.</returns>
    /// <exception cref="ObjectDisposedException">The cache has been disposed.</exception>
    public TableCacheLease Borrow(ulong fileNumber)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_map.TryGetValue(fileNumber, out Slot? hit))
            {
                hit.Leases++;
                MoveToFront(hit);
                return new TableCacheLease(this, hit);
            }
        }

        TableReader reader = OpenReader(fileNumber);
        Slot? chosen = null;
        List<Slot>? evicted = null;
        try
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_map.TryGetValue(fileNumber, out chosen))
                {
                    chosen.Leases++;
                    MoveToFront(chosen);
                }
                else
                {
                    chosen = new Slot(fileNumber, reader, reader.ResidentMetadataBytes) { Leases = 1 };
                    if (Capacity > 0)
                    {
                        _map.Add(fileNumber, chosen);
                        PushFront(chosen);
                        _metadataBytes += chosen.MetadataBytes;
                        while (_map.Count > Capacity)
                        {
                            Unmap(_tail!, ref evicted);
                        }
                    }
                    else
                    {
                        chosen.Mapped = false;
                    }
                }
            }
        }
        catch
        {
            reader.Dispose();
            throw;
        }

        if (!ReferenceEquals(chosen.Reader, reader))
        {
            reader.Dispose();
        }

        Close(evicted);
        return new TableCacheLease(this, chosen);
    }

    /// <summary>Unmaps a reader and its cached blocks; the reader closes after its last lease.</summary>
    /// <param name="fileNumber">The table file number.</param>
    public void Evict(ulong fileNumber)
    {
        List<Slot>? closable = null;
        lock (_gate)
        {
            if (_map.TryGetValue(fileNumber, out Slot? slot))
            {
                Unmap(slot, ref closable);
            }
        }

        _blockCache?.EraseFile(fileNumber);
        Close(closable);
    }

    /// <summary>Unmaps all readers; outstanding leases stay usable until released.</summary>
    public void Dispose()
    {
        List<Slot>? closable = null;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            while (_tail is not null)
            {
                Unmap(_tail, ref closable);
            }
        }

        Close(closable);
    }

    internal void Release(Slot slot)
    {
        bool close;
        lock (_gate)
        {
            if (slot.Leases <= 0)
            {
                throw new InvalidOperationException("The table lease was released more often than it was borrowed.");
            }

            slot.Leases--;
            close = slot.Leases == 0 && !slot.Mapped;
        }

        if (close)
        {
            slot.Reader.Dispose();
        }
    }

    private static void Close(List<Slot>? slots)
    {
        if (slots is null)
        {
            return;
        }

        foreach (Slot slot in slots)
        {
            slot.Reader.Dispose();
        }
    }

    private TableReader OpenReader(ulong fileNumber)
    {
        string name = DatabaseFileNames.Table((long)fileNumber);
        IRandomAccessFile file = _fileSystem.OpenFile(Path.Combine(_databaseDirectory, name));
        try
        {
            return TableReader.Open(file, name, fileNumber, _comparer, _prefixExtractor, _blockCache);
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    // Must hold the lock. A slot without leases is queued for closing by the caller; a leased slot closes on release.
    private void Unmap(Slot slot, ref List<Slot>? closable)
    {
        Unlink(slot);
        _map.Remove(slot.FileNumber);
        _metadataBytes -= slot.MetadataBytes;
        slot.Mapped = false;
        if (slot.Leases == 0)
        {
            closable ??= [];
            closable.Add(slot);
        }
    }

    private void PushFront(Slot slot)
    {
        slot.Prev = null;
        slot.Next = _head;
        if (_head is not null)
        {
            _head.Prev = slot;
        }

        _head = slot;
        _tail ??= slot;
    }

    private void MoveToFront(Slot slot)
    {
        if (_head == slot)
        {
            return;
        }

        Unlink(slot);
        PushFront(slot);
    }

    private void Unlink(Slot slot)
    {
        if (slot.Prev is not null)
        {
            slot.Prev.Next = slot.Next;
        }
        else
        {
            _head = slot.Next;
        }

        if (slot.Next is not null)
        {
            slot.Next.Prev = slot.Prev;
        }
        else
        {
            _tail = slot.Prev;
        }

        slot.Prev = null;
        slot.Next = null;
    }

    internal sealed class Slot(ulong fileNumber, TableReader reader, long metadataBytes)
    {
        public ulong FileNumber { get; } = fileNumber;

        public TableReader Reader { get; } = reader;

        public long MetadataBytes { get; } = metadataBytes;

        public int Leases { get; set; }

        public bool Mapped { get; set; } = true;

        public Slot? Prev { get; set; }

        public Slot? Next { get; set; }
    }
}

/// <summary>A borrow pin on a cached <see cref="TableReader"/>.</summary>
/// <remarks>Dispose exactly once; copies must not be disposed again.</remarks>
internal readonly struct TableCacheLease : IDisposable
{
    private readonly TableCache? _cache;
    private readonly TableCache.Slot? _slot;

    internal TableCacheLease(TableCache cache, TableCache.Slot slot)
    {
        _cache = cache;
        _slot = slot;
    }

    /// <summary>Gets the borrowed reader.</summary>
    /// <exception cref="InvalidOperationException">The lease is the default value.</exception>
    public TableReader Reader => _slot?.Reader ?? throw new InvalidOperationException("The lease is empty.");

    /// <summary>Releases the borrow; the last release of an unmapped reader closes it.</summary>
    public void Dispose()
    {
        if (_cache is not null && _slot is not null)
        {
            _cache.Release(_slot);
        }
    }
}
