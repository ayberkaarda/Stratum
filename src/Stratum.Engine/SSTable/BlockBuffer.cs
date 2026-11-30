using System.Buffers;
using Stratum.Engine.Cache;

namespace Stratum.Engine.SSTable;

/// <summary>
/// Reference-counted, pooled storage for the uncompressed contents of one table block.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Rent"/> returns a buffer with one reference owned by the caller. While that is the only reference, the
/// creator fills it through <see cref="GetWritableSpan"/> and may <see cref="Shrink"/> it; after it has been shared
/// (another reference was added) its contents are immutable. Every holder, such as a block cache entry, a cache pin
/// or a table iterator positioned on the block, owns one reference and calls <see cref="Release"/> exactly once.
/// The pooled array returns to <see cref="ArrayPool{T}.Shared"/> when the last reference is released, so removing a
/// buffer from a cache never invalidates a holder that is still using it.
/// </para>
/// <para>
/// Reference operations are thread-safe. A count that reached zero is never resurrected. Reading the contents is
/// safe from any number of threads while the reader holds a reference.
/// </para>
/// </remarks>
internal sealed class BlockBuffer
{
    private const int ReferenceMask = 0x0FFFFFFF;
    private const int MappedFlag = 1 << 28;
    private const int TrackedFlag = 1 << 29;

    // Either the pooled byte[] or, once pin tracking started, a Tracked holder of that array and its cache.
    // Keeping both in one field keeps an untracked buffer at 32 bytes.
    private object? _slot;
    private int _length;

    // Low 28 bits: total references. MappedFlag: one of them is a cache mapping. TrackedFlag: _slot is a Tracked.
    private int _state;

    private BlockBuffer(byte[] array, int length)
    {
        _slot = array;
        _length = length;
        _state = 1;
    }

    private sealed class Tracked(byte[] array, BlockCache cache)
    {
        public byte[] Array { get; set; } = array;

        public BlockCache Cache { get; } = cache;
    }

    /// <summary>Gets the number of contents bytes.</summary>
    public int Length => _length;

    /// <summary>Gets the current number of references; zero after the last release.</summary>
    public int ReferenceCount => Volatile.Read(ref _state) & ReferenceMask;

    /// <summary>Gets the contents.</summary>
    /// <exception cref="ObjectDisposedException">The last reference has been released.</exception>
    public ReadOnlySpan<byte> Span => new(GetArray(), 0, _length);

    /// <summary>Gets the contents as memory.</summary>
    /// <exception cref="ObjectDisposedException">The last reference has been released.</exception>
    public ReadOnlyMemory<byte> Memory => new(GetArray(), 0, _length);

    /// <summary>Rents a buffer of <paramref name="length"/> bytes with one reference owned by the caller.</summary>
    /// <param name="length">The contents length; zero is allowed.</param>
    /// <returns>The buffer. Its contents are unspecified until the creator writes them.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="length"/> is negative.</exception>
    public static BlockBuffer Rent(int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        return new BlockBuffer(length == 0 ? [] : ArrayPool<byte>.Shared.Rent(length), length);
    }

    /// <summary>Gets the writable contents while the caller holds the only reference.</summary>
    /// <returns>A span of <see cref="Length"/> bytes.</returns>
    /// <exception cref="ObjectDisposedException">The last reference has been released.</exception>
    /// <exception cref="InvalidOperationException">The buffer has been shared.</exception>
    public Span<byte> GetWritableSpan()
    {
        byte[] array = GetArray();
        EnsureExclusive();
        return new Span<byte>(array, 0, _length);
    }

    /// <summary>Reduces <see cref="Length"/> while the caller holds the only reference.</summary>
    /// <param name="length">The new length, from 0 to the current length.</param>
    /// <exception cref="ObjectDisposedException">The last reference has been released.</exception>
    /// <exception cref="InvalidOperationException">The buffer has been shared.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="length"/> is negative or greater than the
    /// current length.</exception>
    public void Shrink(int length)
    {
        _ = GetArray();
        EnsureExclusive();
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(length, _length);
        SetLength(length);
    }

    /// <summary>Adds a reference unless the buffer has already been released.</summary>
    /// <returns><see langword="true"/> when a reference was added; <see langword="false"/> when the count was zero.</returns>
    public bool TryAddReference() => TryAdd(mapping: false);

    /// <summary>Adds the reference that backs a cache mapping.</summary>
    /// <returns><see langword="false"/> when the buffer was released or is already mapped.</returns>
    internal bool TryAddMappingReference() => TryAdd(mapping: true);

    /// <summary>Starts counting this buffer in the pinned bytes of <paramref name="cache"/>.</summary>
    /// <remarks>The first tracker wins; the call is idempotent. A buffer that currently has a holder other than a
    /// cache mapping is counted immediately.</remarks>
    internal void TrackPins(BlockCache cache)
    {
        while (true)
        {
            object? slot = Volatile.Read(ref _slot);
            if (slot is not byte[] array)
            {
                break;
            }

            if (ReferenceEquals(Interlocked.CompareExchange(ref _slot, new Tracked(array, cache), array), array))
            {
                break;
            }
        }

        if (Volatile.Read(ref _slot) is not Tracked tracked || !ReferenceEquals(tracked.Cache, cache))
        {
            return;
        }

        int current = Volatile.Read(ref _state);
        while ((current & TrackedFlag) == 0 && (current & ReferenceMask) > 0)
        {
            int observed = Interlocked.CompareExchange(ref _state, current | TrackedFlag, current);
            if (observed == current)
            {
                if (Pins(current) > 0)
                {
                    cache.AddPinnedBytes(_length);
                }

                return;
            }

            current = observed;
        }
    }

    /// <summary>Adds a reference on behalf of a new holder that already observes a live reference.</summary>
    /// <exception cref="ObjectDisposedException">The last reference has been released.</exception>
    public void AddReference() => ObjectDisposedException.ThrowIf(!TryAddReference(), this);

    /// <summary>Releases one reference; the last release returns the array to the pool.</summary>
    /// <exception cref="InvalidOperationException">More references were released than were held.</exception>
    public void Release() => Drop(mapping: false);

    /// <summary>Releases the reference that backs a cache mapping.</summary>
    internal void ReleaseMapping() => Drop(mapping: true);

    /// <summary>Transfers ownership of a pooled replacement array after successful decompression.</summary>
    internal void ReplaceContents(byte[] contents, int length)
    {
        byte[] previous = GetArray();
        EnsureExclusive();
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(length, contents.Length);
        if (Volatile.Read(ref _slot) is Tracked tracked)
        {
            tracked.Array = contents;
        }
        else
        {
            Volatile.Write(ref _slot, contents);
        }

        SetLength(length);
        if (previous.Length > 0)
        {
            ArrayPool<byte>.Shared.Return(previous);
        }
    }

    // The caller holds the only reference, so a tracked buffer is charged exactly once and the charge follows the length.
    private void SetLength(int length)
    {
        int delta = length - _length;
        _length = length;
        if (delta != 0 && (Volatile.Read(ref _state) & TrackedFlag) != 0 && Volatile.Read(ref _slot) is Tracked tracked)
        {
            tracked.Cache.AddPinnedBytes(delta);
        }
    }

    private static int Pins(int state) => (state & ReferenceMask) - ((state & MappedFlag) != 0 ? 1 : 0);

    private BlockCache? TrackerOf(int state) =>
        (state & TrackedFlag) != 0 ? (Volatile.Read(ref _slot) as Tracked)?.Cache : null;

    private bool TryAdd(bool mapping)
    {
        int current = Volatile.Read(ref _state);
        while ((current & ReferenceMask) > 0)
        {
            if ((mapping && (current & MappedFlag) != 0) || (current & ReferenceMask) == ReferenceMask)
            {
                return false;
            }

            BlockCache? tracker = TrackerOf(current);
            int next = mapping ? (current + 1) | MappedFlag : current + 1;
            int observed = Interlocked.CompareExchange(ref _state, next, current);
            if (observed == current)
            {
                if (!mapping && tracker is not null && Pins(current) == 0)
                {
                    tracker.AddPinnedBytes(_length);
                }

                return true;
            }

            current = observed;
        }

        return false;
    }

    private void Drop(bool mapping)
    {
        int current = Volatile.Read(ref _state);
        BlockCache? tracker;
        while (true)
        {
            if ((current & ReferenceMask) <= 0 || (mapping ? (current & MappedFlag) == 0 : Pins(current) <= 0))
            {
                throw new InvalidOperationException("The block buffer was released more often than it was referenced.");
            }

            tracker = TrackerOf(current);
            int next = mapping ? (current - 1) & ~MappedFlag : current - 1;
            int observed = Interlocked.CompareExchange(ref _state, next, current);
            if (observed == current)
            {
                break;
            }

            current = observed;
        }

        if (!mapping && tracker is not null && Pins(current) == 1)
        {
            tracker.AddPinnedBytes(-_length);
        }

        if ((current & ReferenceMask) == 1)
        {
            object? slot = Interlocked.Exchange(ref _slot, null);
            byte[]? array = slot as byte[] ?? (slot as Tracked)?.Array;
            if (array is { Length: > 0 })
            {
                ArrayPool<byte>.Shared.Return(array);
            }
        }
    }

    private byte[] GetArray()
    {
        object? slot = Volatile.Read(ref _slot);
        return slot as byte[] ?? (slot as Tracked)?.Array ?? throw new ObjectDisposedException(nameof(BlockBuffer));
    }

    private void EnsureExclusive()
    {
        if ((Volatile.Read(ref _state) & ~TrackedFlag) != 1)
        {
            throw new InvalidOperationException("The block buffer is shared and its contents are immutable.");
        }
    }
}
