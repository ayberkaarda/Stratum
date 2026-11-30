namespace Stratum.Engine.Primitives;

/// <summary>
/// The location of an allocation inside an <see cref="Arena"/>.
/// </summary>
/// <remarks>The default value is the empty allocation, which resolves to an empty span in every arena.</remarks>
internal readonly struct ArenaSlot
{
    /// <summary>Initializes a new instance.</summary>
    /// <param name="chunk">The chunk index.</param>
    /// <param name="offset">The offset inside the chunk.</param>
    /// <param name="length">The allocation length.</param>
    public ArenaSlot(int chunk, int offset, int length)
    {
        Chunk = chunk;
        Offset = offset;
        Length = length;
    }

    /// <summary>Gets the chunk index.</summary>
    public int Chunk { get; }

    /// <summary>Gets the offset inside the chunk.</summary>
    public int Offset { get; }

    /// <summary>Gets the allocation length.</summary>
    public int Length { get; }
}

/// <summary>
/// Append-only storage for immutable MemTable payloads in managed byte-array chunks (ADR 0002).
/// </summary>
/// <remarks>
/// <para>
/// Allocations are carved from chunks of <see cref="ChunkSize"/> bytes (1 MiB by default). An allocation that does not
/// fit in the rest of the current chunk opens a new chunk; one larger than a chunk receives a dedicated chunk of its
/// exact size. Nothing is freed individually: the whole arena becomes garbage when its last reference is dropped.
/// </para>
/// <para>
/// One writer allocates and fills payloads; any number of readers resolve slots concurrently. The chunk directory is
/// published with release semantics before <see cref="Allocate(int, out Span{byte})"/> returns, so a reader that
/// obtained a slot through an acquire load (such as <see cref="VolatileLinks.Load"/>) of an ID the writer stored after
/// filling the payload can always resolve it and observes the filled bytes.
/// </para>
/// </remarks>
internal sealed class Arena
{
    /// <summary>The default chunk size, 1 MiB.</summary>
    public const int DefaultChunkSize = 1 << 20;

    private const int InitialDirectoryCapacity = 4;

    private byte[][] _chunks = new byte[InitialDirectoryCapacity][];
    private int _chunkCount;
    private int _currentChunk = -1;
    private int _currentOffset;
    private long _reservedBytes;
    private long _allocatedBytes;

    /// <summary>Initializes a new instance with 1 MiB chunks.</summary>
    public Arena()
        : this(DefaultChunkSize)
    {
    }

    /// <summary>Initializes a new instance.</summary>
    /// <param name="chunkSize">The size of a regular chunk.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="chunkSize"/> is not positive.</exception>
    public Arena(int chunkSize)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(chunkSize);
        ChunkSize = chunkSize;
    }

    /// <summary>Gets the size of a regular chunk.</summary>
    public int ChunkSize { get; }

    /// <summary>Gets the number of chunks, regular and dedicated. Only the writer reads it.</summary>
    public int ChunkCount => _chunkCount;

    /// <summary>Gets the total size of all chunks: the memory charged to this arena, including unused chunk
    /// tails. Safe to read from any thread.</summary>
    public long ReservedBytes => Volatile.Read(ref _reservedBytes);

    /// <summary>Gets the total length of all allocations. Safe to read from any thread.</summary>
    public long AllocatedBytes => Volatile.Read(ref _allocatedBytes);

    /// <summary>Allocates <paramref name="length"/> bytes; only the writer calls it.</summary>
    /// <param name="length">The allocation length; 0 yields the empty slot.</param>
    /// <param name="destination">The zero-initialized bytes to fill before the slot is published.</param>
    /// <returns>The slot that locates the allocation.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="length"/> is negative.</exception>
    public ArenaSlot Allocate(int length, out Span<byte> destination)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        if (length == 0)
        {
            destination = default;
            return default;
        }

        ArenaSlot slot;
        if (length > ChunkSize)
        {
            slot = new ArenaSlot(AddChunk(length), 0, length);
        }
        else
        {
            if (_currentChunk < 0 || ChunkSize - _currentOffset < length)
            {
                _currentChunk = AddChunk(ChunkSize);
                _currentOffset = 0;
            }

            slot = new ArenaSlot(_currentChunk, _currentOffset, length);
            _currentOffset += length;
        }

        Volatile.Write(ref _allocatedBytes, _allocatedBytes + length);
        destination = _chunks[slot.Chunk].AsSpan(slot.Offset, length);
        return slot;
    }

    /// <summary>Allocates a copy of <paramref name="source"/>; only the writer calls it.</summary>
    /// <param name="source">The bytes to copy.</param>
    /// <returns>The slot that locates the copy.</returns>
    public ArenaSlot Allocate(ReadOnlySpan<byte> source)
    {
        ArenaSlot slot = Allocate(source.Length, out Span<byte> destination);
        source.CopyTo(destination);
        return slot;
    }

    /// <summary>
    /// Resolves writable bytes of an earlier allocation that the writer has not yet published; only the writer calls
    /// it.
    /// </summary>
    /// <remarks>Used to fill a region obtained by <see cref="Allocate(int, out Span{byte})"/> in several steps, for
    /// example a reservation consumed by later inserts. The bytes must be filled before any ID that resolves to them is
    /// published to readers.</remarks>
    /// <param name="chunk">The chunk index.</param>
    /// <param name="offset">The offset inside the chunk.</param>
    /// <param name="length">The number of bytes.</param>
    /// <returns>The writable bytes.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The location does not lie inside this arena.</exception>
    public Span<byte> GetWritable(int chunk, int offset, int length)
    {
        if ((uint)chunk >= (uint)_chunkCount)
        {
            throw new ArgumentOutOfRangeException(nameof(chunk), chunk, "The chunk index does not exist in this arena.");
        }

        return new Span<byte>(_chunks[chunk], offset, length);
    }

    /// <summary>Resolves a slot; safe to call from any thread for a slot obtained as described on
    /// <see cref="Arena"/>.</summary>
    /// <param name="slot">A slot returned by this arena.</param>
    /// <returns>The allocated bytes.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The slot does not lie inside this arena.</exception>
    public ReadOnlySpan<byte> Read(ArenaSlot slot) => Read(slot.Chunk, slot.Offset, slot.Length);

    /// <summary>Resolves an allocation given by its components; safe to call from any thread.</summary>
    /// <param name="chunk">The chunk index.</param>
    /// <param name="offset">The offset inside the chunk.</param>
    /// <param name="length">The allocation length.</param>
    /// <returns>The allocated bytes.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The location does not lie inside this arena.</exception>
    public ReadOnlySpan<byte> Read(int chunk, int offset, int length)
    {
        if (length == 0)
        {
            return [];
        }

        byte[][] chunks = VolatileLinks.LoadDirectory(ref _chunks);
        byte[]? bytes = (uint)chunk < (uint)chunks.Length ? Volatile.Read(ref chunks[chunk]) : null;
        if (bytes is null)
        {
            throw new ArgumentOutOfRangeException(nameof(chunk), chunk, "The chunk index does not exist in this arena.");
        }

        return new ReadOnlySpan<byte>(bytes, offset, length);
    }

    private int AddChunk(int size)
    {
        byte[] chunk = new byte[size];
        byte[][] chunks = _chunks;
        int index = _chunkCount;
        if (index == chunks.Length)
        {
            byte[][] grown = new byte[chunks.Length * 2][];
            Array.Copy(chunks, grown, chunks.Length);
            grown[index] = chunk;
            VolatileLinks.PublishDirectory(ref _chunks, grown);
        }
        else
        {
            Volatile.Write(ref chunks[index], chunk);
        }

        _chunkCount = index + 1;
        Volatile.Write(ref _reservedBytes, _reservedBytes + size);
        return index;
    }
}
