using System.Buffers;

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
    private byte[]? _array;
    private int _length;
    private int _references;

    private BlockBuffer(byte[] array, int length)
    {
        _array = array;
        _length = length;
        _references = 1;
    }

    /// <summary>Gets the number of contents bytes.</summary>
    public int Length => _length;

    /// <summary>Gets the current number of references; zero after the last release.</summary>
    public int ReferenceCount => Volatile.Read(ref _references);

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
        _length = length;
    }

    /// <summary>Adds a reference unless the buffer has already been released.</summary>
    /// <returns><see langword="true"/> when a reference was added; <see langword="false"/> when the count was zero.</returns>
    public bool TryAddReference()
    {
        int current = Volatile.Read(ref _references);
        while (current > 0)
        {
            int observed = Interlocked.CompareExchange(ref _references, current + 1, current);
            if (observed == current)
            {
                return true;
            }

            current = observed;
        }

        return false;
    }

    /// <summary>Adds a reference on behalf of a new holder that already observes a live reference.</summary>
    /// <exception cref="ObjectDisposedException">The last reference has been released.</exception>
    public void AddReference() => ObjectDisposedException.ThrowIf(!TryAddReference(), this);

    /// <summary>Releases one reference; the last release returns the array to the pool.</summary>
    /// <exception cref="InvalidOperationException">More references were released than were held.</exception>
    public void Release()
    {
        int current = Volatile.Read(ref _references);
        while (true)
        {
            if (current <= 0)
            {
                throw new InvalidOperationException("The block buffer was released more often than it was referenced.");
            }

            int observed = Interlocked.CompareExchange(ref _references, current - 1, current);
            if (observed == current)
            {
                break;
            }

            current = observed;
        }

        if (current == 1)
        {
            byte[]? array = Interlocked.Exchange(ref _array, null);
            if (array is { Length: > 0 })
            {
                ArrayPool<byte>.Shared.Return(array);
            }
        }
    }

    /// <summary>Transfers ownership of a pooled replacement array after successful decompression.</summary>
    internal void ReplaceContents(byte[] contents, int length)
    {
        byte[] previous = GetArray();
        EnsureExclusive();
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(length, contents.Length);
        _array = contents;
        _length = length;
        if (previous.Length > 0)
        {
            ArrayPool<byte>.Shared.Return(previous);
        }
    }

    private byte[] GetArray() => Volatile.Read(ref _array) ?? throw new ObjectDisposedException(nameof(BlockBuffer));

    private void EnsureExclusive()
    {
        if (Volatile.Read(ref _references) != 1)
        {
            throw new InvalidOperationException("The block buffer is shared and its contents are immutable.");
        }
    }
}
