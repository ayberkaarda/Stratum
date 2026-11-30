using System.Runtime.CompilerServices;
using Stratum.Engine.Primitives;
using Stratum.Engine.Primitives.Comparers;
using Stratum.Engine.Write;

namespace Stratum.Engine.MemTable;

/// <summary>
/// The in-memory write buffer: a single-writer skip list with lock-free concurrent readers (ADR 0002).
/// </summary>
/// <remarks>
/// <para>
/// Entries are unique internal keys ordered by <see cref="InternalKeyComparer"/>. Key and value bytes live in one
/// <see cref="Arena"/> allocation per entry. Nodes are integer IDs (0 is null) that address variable-length records in
/// append-only <see cref="int"/> slabs: <c>chunk, offset, keyLength, valueLength, trailerLow, trailerHigh, height</c>
/// followed by <c>height</c> forward links. A record never spans two slabs; the ID of a node is its absolute position
/// in the slab sequence, and position 0 is never used.
/// </para>
/// <para>
/// Publication: the writer fills the payload and the whole node record, including every successor link, before it
/// links level 0 with a release store (<see cref="VolatileLinks.Store"/>); higher levels are linked bottom-up the same
/// way. Slabs are published through the slab directory (<see cref="VolatileLinks.PublishDirectory{T}"/>, or a release
/// store into a free directory slot) before any ID that resolves through them. Readers use acquire loads only and
/// never mutate links. There are no back links; a predecessor is found by searching again from the head.
/// </para>
/// <para>
/// Visibility is not enforced by linking: a reader filters by its sequence ceiling, so an entry above the ceiling is
/// ignored even after it became reachable. No node is ever reclaimed, so every span handed out stays valid while the
/// table is reachable.
/// </para>
/// </remarks>
internal sealed class SkipListMemTable
{
    /// <summary>The maximum node height.</summary>
    public const int MaxHeight = 12;

    /// <summary>The number of <see cref="int"/> elements per node slab.</summary>
    internal const int SlabInts = 1 << SlabShift;

    private const int SlabShift = 15;
    private const int SlabMask = SlabInts - 1;

    // Positions stay below 2^31 - SlabInts so that the end of a record never overflows an int.
    private const int MaxSlabs = (1 << (31 - SlabShift)) - 1;

    private const int ChunkField = 0;
    private const int OffsetField = 1;
    private const int KeyLengthField = 2;
    private const int ValueLengthField = 3;
    private const int TrailerLowField = 4;
    private const int TrailerHighField = 5;
    private const int HeightField = 6;
    private const int NextField = 7;
    private const int MaxNodeInts = NextField + MaxHeight;

    private const uint DefaultSeed = 0x9E3779B9;
    private const int InitialDirectoryCapacity = 4;
    private const long FixedOverhead = 2L * MaxHeight * sizeof(int);

    private readonly Arena _arena = new();
    private readonly IKeyComparer _userComparer;
    private readonly int[] _head = new int[MaxHeight];
    private readonly int[] _splice = new int[MaxHeight];

    private int[][] _slabs = new int[InitialDirectoryCapacity][];
    private int _slabCount;
    private int _nextPosition = 1;
    private int _height = 1;
    private uint _random;
    private long _entryCount;
    private long _usedBytes;
    private long _slabBytes;
    private long _directoryBytes;

    // Writer-only payload region carved out by Reserve and consumed by Add.
    private int _regionChunk;
    private int _regionOffset;
    private int _regionRemaining;

    /// <summary>Initializes a new, empty table.</summary>
    /// <param name="comparer">The internal key order.</param>
    /// <param name="seed">The initial xorshift32 state for node heights; 0 is replaced by a fixed nonzero
    /// constant.</param>
    /// <exception cref="ArgumentNullException"><paramref name="comparer"/> is <see langword="null"/>.</exception>
    public SkipListMemTable(InternalKeyComparer comparer, uint seed)
    {
        ArgumentNullException.ThrowIfNull(comparer);
        Comparer = comparer;
        _userComparer = comparer.UserComparer;
        _random = seed == 0 ? DefaultSeed : seed;
        _directoryBytes = (long)InitialDirectoryCapacity * IntPtr.Size;
        EnsureSlabCount(1);
    }

    /// <summary>Gets the internal key order of this table.</summary>
    public InternalKeyComparer Comparer { get; }

    /// <summary>Gets an estimate of the memory used by the linked entries: their key and value bytes and their node
    /// records (headers, trailers and links), plus the head links. Capacity that is reserved but not yet used (the
    /// rest of an arena chunk, a <see cref="Reserve"/> region, empty slab space) is not counted, so a small write
    /// buffer budget holds as many entries as their size allows. Thread-safe, lock-free and monotonic.</summary>
    public long ApproximateMemoryUsage => Volatile.Read(ref _usedBytes) + FixedOverhead;

    /// <summary>Gets the memory reserved by this table: every arena chunk, node slab and directory, used or not.
    /// Thread-safe and monotonic.</summary>
    internal long ReservedMemory =>
        _arena.ReservedBytes + Volatile.Read(ref _slabBytes) + Volatile.Read(ref _directoryBytes) + FixedOverhead;

    /// <summary>Gets the number of linked entries. Thread-safe.</summary>
    public long EntryCount => Volatile.Read(ref _entryCount);

    /// <summary>Pre-grows node slabs and payload storage so that the following <see cref="Add"/> calls, totalling at
    /// most <paramref name="entryCount"/> entries and <paramref name="payloadBytes"/> key and value bytes, allocate no
    /// managed memory. Only the writer calls it.</summary>
    /// <param name="entryCount">The number of entries to prepare for.</param>
    /// <param name="payloadBytes">An upper bound of the summed key and value lengths of those entries.</param>
    /// <exception cref="ArgumentOutOfRangeException">An argument is negative, or <paramref name="payloadBytes"/>
    /// exceeds the largest array length.</exception>
    /// <exception cref="OutOfMemoryException">Memory is exhausted; the table is unchanged.</exception>
    /// <exception cref="InvalidOperationException">The node capacity is exhausted; the table is unchanged.</exception>
    public void Reserve(int entryCount, long payloadBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(entryCount);
        ArgumentOutOfRangeException.ThrowIfNegative(payloadBytes);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(payloadBytes, Array.MaxLength);

        if (entryCount > 0)
        {
            // A slab is closed only when the next record does not fit, so every closed slab holds more than
            // SlabInts - MaxNodeInts ints and the current one at least its free space minus MaxNodeInts.
            long needed = (long)entryCount * MaxNodeInts;
            int currentSlab = _nextPosition >> SlabShift;
            long guaranteed = Math.Max(0, SlabInts - (_nextPosition & SlabMask) - MaxNodeInts);
            long deficit = needed - guaranteed;
            long perSlab = SlabInts - MaxNodeInts;
            long required = currentSlab + 1L + (deficit > 0 ? (deficit + perSlab - 1) / perSlab : 0);
            EnsureSlabCount(required);
        }

        if (payloadBytes > _regionRemaining)
        {
            ArenaSlot slot = _arena.Allocate((int)payloadBytes, out _);
            _regionChunk = slot.Chunk;
            _regionOffset = slot.Offset;
            _regionRemaining = slot.Length;
        }
    }

    /// <summary>Inserts one entry. Only the single writer calls it; concurrent readers stay safe.</summary>
    /// <param name="sequence">The sequence number, 1 to <see cref="InternalKey.MaxSequence"/>.</param>
    /// <param name="type">The value type.</param>
    /// <param name="userKey">The user key, 1 to 4096 bytes.</param>
    /// <param name="value">The value, at most 4 MiB; empty for a deletion.</param>
    /// <exception cref="ArgumentOutOfRangeException">The sequence, type, key length or value length is out of
    /// range.</exception>
    /// <exception cref="ArgumentException"><paramref name="type"/> is <see cref="EntryType.Delete"/> and
    /// <paramref name="value"/> is not empty.</exception>
    /// <exception cref="InvalidOperationException">An entry with the same user key, sequence and type already
    /// exists, or the node capacity is exhausted.</exception>
    /// <exception cref="OutOfMemoryException">Memory is exhausted.</exception>
    /// <remarks>In every error case the table is unchanged.</remarks>
    public void Add(ulong sequence, EntryType type, ReadOnlySpan<byte> userKey, ReadOnlySpan<byte> value)
    {
        if (!InternalKey.IsValidSequence(sequence))
        {
            throw new ArgumentOutOfRangeException(nameof(sequence), sequence, "The sequence number must be 1 to 2^56 - 1.");
        }

        if (!InternalKey.IsValidType(type))
        {
            throw new ArgumentOutOfRangeException(nameof(type), type, "The value type is undefined.");
        }

        if (userKey.Length is < InternalKey.MinUserKeyLength or > InternalKey.MaxUserKeyLength)
        {
            throw new ArgumentOutOfRangeException(
                nameof(userKey),
                userKey.Length,
                "A user key must contain 1 to 4096 bytes.");
        }

        if (value.Length > WriteBatchFormat.MaxValueLength)
        {
            throw new ArgumentOutOfRangeException(nameof(value), value.Length, "A value must not exceed 4194304 bytes.");
        }

        if (type == EntryType.Delete && !value.IsEmpty)
        {
            throw new ArgumentException("A deletion carries no value.", nameof(value));
        }

        ulong trailer = InternalKey.PackTrailer(sequence, type);
        int[] splice = _splice;
        for (int level = _height; level < MaxHeight; level++)
        {
            splice[level] = VolatileLinks.Null;
        }

        int successor = FindGreaterOrEqual(userKey, trailer, splice);
        if (successor != VolatileLinks.Null && CompareNode(successor, userKey, trailer) == 0)
        {
            throw new InvalidOperationException("An entry with the same user key, sequence and type already exists.");
        }

        uint random = _random;
        int height = NextHeight(ref random);
        int recordInts = NextField + height;
        int node = PlaceNode(recordInts);

        int payloadLength = userKey.Length + value.Length;
        int chunk;
        int offset;
        Span<byte> payload;
        if (payloadLength <= _regionRemaining)
        {
            chunk = _regionChunk;
            offset = _regionOffset;
            payload = _arena.GetWritable(chunk, offset, payloadLength);
            _regionOffset += payloadLength;
            _regionRemaining -= payloadLength;
        }
        else
        {
            ArenaSlot slot = _arena.Allocate(payloadLength, out payload);
            chunk = slot.Chunk;
            offset = slot.Offset;
        }

        userKey.CopyTo(payload);
        value.CopyTo(payload[userKey.Length..]);

        int[] slab = _slabs[node >> SlabShift];
        int at = node & SlabMask;
        slab[at + ChunkField] = chunk;
        slab[at + OffsetField] = offset;
        slab[at + KeyLengthField] = userKey.Length;
        slab[at + ValueLengthField] = value.Length;
        slab[at + TrailerLowField] = (int)(uint)trailer;
        slab[at + TrailerHighField] = (int)(uint)(trailer >> 32);
        slab[at + HeightField] = height;
        for (int level = 0; level < height; level++)
        {
            slab[at + NextField + level] = GetNext(splice[level], level);
        }

        _nextPosition = node + recordInts;
        _random = random;
        if (height > _height)
        {
            Volatile.Write(ref _height, height);
        }

        for (int level = 0; level < height; level++)
        {
            int predecessor = splice[level];
            if (predecessor == VolatileLinks.Null)
            {
                VolatileLinks.Store(_head, level, node);
            }
            else
            {
                VolatileLinks.Store(_slabs[predecessor >> SlabShift], (predecessor & SlabMask) + NextField + level, node);
            }
        }

        Volatile.Write(ref _usedBytes, _usedBytes + payloadLength + ((long)recordInts * sizeof(int)));
        Volatile.Write(ref _entryCount, _entryCount + 1);
    }

    /// <summary>Finds the newest version of <paramref name="userKey"/> visible at
    /// <paramref name="snapshotSequence"/>. Lock-free and allocation-free.</summary>
    /// <param name="userKey">The user key.</param>
    /// <param name="snapshotSequence">The sequence ceiling; entries with a greater sequence are ignored.</param>
    /// <param name="value">The value for <see cref="MemTableLookupResult.Found"/> (aliases the arena); otherwise
    /// empty.</param>
    /// <returns>The lookup outcome.</returns>
    public MemTableLookupResult Get(ReadOnlySpan<byte> userKey, ulong snapshotSequence, out ReadOnlySpan<byte> value)
    {
        ulong seekTrailer = InternalKey.SeekTrailer(Math.Min(snapshotSequence, InternalKey.MaxSequence));
        int node = FindGreaterOrEqual(userKey, seekTrailer, null);
        if (node != VolatileLinks.Null)
        {
            int[] slab = SlabOf(node);
            int at = node & SlabMask;
            int chunk = slab[at + ChunkField];
            int offset = slab[at + OffsetField];
            int keyLength = slab[at + KeyLengthField];
            if (_userComparer.Compare(_arena.Read(chunk, offset, keyLength), userKey) == 0)
            {
                if ((EntryType)(byte)slab[at + TrailerLowField] == EntryType.Put)
                {
                    value = _arena.Read(chunk, offset + keyLength, slab[at + ValueLengthField]);
                    return MemTableLookupResult.Found;
                }

                value = default;
                return MemTableLookupResult.Deleted;
            }
        }

        value = default;
        return MemTableLookupResult.NotFound;
    }

    /// <summary>Creates an internal-key cursor over this table.</summary>
    /// <returns>An unpositioned cursor.</returns>
    public MemTableIterator CreateIterator() => new(this);

    /// <summary>Gets the user key of a node.</summary>
    /// <param name="node">A non-null node ID obtained from this table.</param>
    /// <returns>The user key, aliasing the arena.</returns>
    internal ReadOnlySpan<byte> GetUserKey(int node)
    {
        int[] slab = SlabOf(node);
        int at = node & SlabMask;
        return _arena.Read(slab[at + ChunkField], slab[at + OffsetField], slab[at + KeyLengthField]);
    }

    /// <summary>Gets the value of a node.</summary>
    /// <param name="node">A non-null node ID obtained from this table.</param>
    /// <returns>The value, aliasing the arena; empty for a deletion.</returns>
    internal ReadOnlySpan<byte> GetValue(int node)
    {
        int[] slab = SlabOf(node);
        int at = node & SlabMask;
        return _arena.Read(
            slab[at + ChunkField],
            slab[at + OffsetField] + slab[at + KeyLengthField],
            slab[at + ValueLengthField]);
    }

    /// <summary>Gets the trailer of a node.</summary>
    /// <param name="node">A non-null node ID obtained from this table.</param>
    /// <returns><c>(sequence &lt;&lt; 8) | type</c>.</returns>
    internal ulong GetTrailer(int node)
    {
        int[] slab = SlabOf(node);
        int at = node & SlabMask;
        return (uint)slab[at + TrailerLowField] | ((ulong)(uint)slab[at + TrailerHighField] << 32);
    }

    /// <summary>Loads a forward link with acquire semantics.</summary>
    /// <param name="node">The node ID, or <see cref="VolatileLinks.Null"/> for the head.</param>
    /// <param name="level">The level, below the node height.</param>
    /// <returns>The successor ID, or <see cref="VolatileLinks.Null"/>.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int GetNext(int node, int level) =>
        node == VolatileLinks.Null
            ? VolatileLinks.Load(_head, level)
            : VolatileLinks.Load(SlabOf(node), (node & SlabMask) + NextField + level);

    /// <summary>Finds the first node at or after an internal key.</summary>
    /// <param name="userKey">The user key of the target.</param>
    /// <param name="trailer">The trailer of the target.</param>
    /// <param name="splice">When not <see langword="null"/>, receives the last node before the target on every
    /// searched level (writer only).</param>
    /// <returns>The node ID, or <see cref="VolatileLinks.Null"/> when every node orders before the target.</returns>
    internal int FindGreaterOrEqual(ReadOnlySpan<byte> userKey, ulong trailer, int[]? splice)
    {
        int current = VolatileLinks.Null;
        int level = Volatile.Read(ref _height) - 1;
        while (true)
        {
            int next = GetNext(current, level);
            if (next != VolatileLinks.Null && CompareNode(next, userKey, trailer) < 0)
            {
                current = next;
                continue;
            }

            if (splice is not null)
            {
                splice[level] = current;
            }

            if (level == 0)
            {
                return next;
            }

            level--;
        }
    }

    /// <summary>Finds the last node before, or at or before, an internal key.</summary>
    /// <param name="userKey">The user key of the target.</param>
    /// <param name="trailer">The trailer of the target.</param>
    /// <param name="orEqual">Whether a node equal to the target qualifies.</param>
    /// <returns>The node ID, or <see cref="VolatileLinks.Null"/> when no node qualifies.</returns>
    internal int FindLess(ReadOnlySpan<byte> userKey, ulong trailer, bool orEqual)
    {
        int current = VolatileLinks.Null;
        int level = Volatile.Read(ref _height) - 1;
        while (true)
        {
            int next = GetNext(current, level);
            if (next != VolatileLinks.Null)
            {
                int comparison = CompareNode(next, userKey, trailer);
                if (comparison < 0 || (orEqual && comparison == 0))
                {
                    current = next;
                    continue;
                }
            }

            if (level == 0)
            {
                return current;
            }

            level--;
        }
    }

    /// <summary>Finds the last node.</summary>
    /// <returns>The node ID, or <see cref="VolatileLinks.Null"/> for an empty table.</returns>
    internal int FindLast()
    {
        int current = VolatileLinks.Null;
        int level = Volatile.Read(ref _height) - 1;
        while (true)
        {
            int next = GetNext(current, level);
            if (next != VolatileLinks.Null)
            {
                current = next;
                continue;
            }

            if (level == 0)
            {
                return current;
            }

            level--;
        }
    }

    private static int NextHeight(ref uint state)
    {
        int height = 1;
        while (height < MaxHeight)
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            if ((state & 3) != 0)
            {
                break;
            }

            height++;
        }

        return height;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int[] SlabOf(int node) => VolatileLinks.LoadDirectory(ref _slabs)[node >> SlabShift];

    private int CompareNode(int node, ReadOnlySpan<byte> userKey, ulong trailer)
    {
        int[] slab = SlabOf(node);
        int at = node & SlabMask;
        ReadOnlySpan<byte> nodeKey = _arena.Read(slab[at + ChunkField], slab[at + OffsetField], slab[at + KeyLengthField]);
        int result = _userComparer.Compare(nodeKey, userKey);
        if (result != 0)
        {
            return result;
        }

        ulong nodeTrailer = (uint)slab[at + TrailerLowField] | ((ulong)(uint)slab[at + TrailerHighField] << 32);
        return InternalKey.CompareTrailers(nodeTrailer, trailer);
    }

    // Chooses the position of a record without committing it; grows slabs when the record must open a new one.
    private int PlaceNode(int recordInts)
    {
        int position = _nextPosition;
        if ((position & SlabMask) + recordInts > SlabInts)
        {
            int nextSlab = (position >> SlabShift) + 1;
            if (nextSlab >= MaxSlabs)
            {
                throw new InvalidOperationException("The MemTable node capacity of 2^31 slab elements is exhausted.");
            }

            position = nextSlab << SlabShift;
        }

        EnsureSlabCount((position >> SlabShift) + 1L);
        return position;
    }

    private void EnsureSlabCount(long count)
    {
        if (count <= _slabCount)
        {
            return;
        }

        if (count > MaxSlabs)
        {
            throw new InvalidOperationException("The MemTable node capacity of 2^31 slab elements is exhausted.");
        }

        while (_slabCount < count)
        {
            int[] slab = new int[SlabInts];
            int[][] directory = _slabs;
            if (_slabCount == directory.Length)
            {
                int[][] grown = new int[(int)Math.Min(MaxSlabs, Math.Max(count, directory.Length * 2L))][];
                Array.Copy(directory, grown, _slabCount);
                grown[_slabCount] = slab;
                VolatileLinks.PublishDirectory(ref _slabs, grown);
                Volatile.Write(ref _directoryBytes, (long)grown.Length * IntPtr.Size);
            }
            else
            {
                Volatile.Write(ref directory[_slabCount], slab);
            }

            _slabCount++;
            Volatile.Write(ref _slabBytes, (long)_slabCount * SlabInts * sizeof(int));
        }
    }
}
