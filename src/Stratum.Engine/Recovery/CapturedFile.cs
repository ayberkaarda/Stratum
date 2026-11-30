using Stratum.Engine.IO;

namespace Stratum.Engine.Recovery;

/// <summary>
/// A read-only view of a file that ends at a captured length: bytes appended later are never read, so a log can be
/// traversed through a synced boundary while its writer keeps appending. Owns the wrapped handle.
/// </summary>
internal sealed class CapturedFile : IRandomAccessFile
{
    private readonly IRandomAccessFile _inner;

    /// <summary>Initializes a view of <paramref name="inner"/> that ends at <paramref name="length"/>.</summary>
    /// <param name="inner">The open file; owned by the view.</param>
    /// <param name="length">The captured length; not negative.</param>
    public CapturedFile(IRandomAccessFile inner, long length)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        _inner = inner;
        Length = length;
    }

    /// <summary>Gets the captured length.</summary>
    public long Length { get; }

    /// <summary>Gets a value indicating whether a read ended before the captured length because the file became
    /// shorter.</summary>
    public bool Shortened { get; private set; }

    /// <summary>Gets the end of the furthest byte range actually read, which is the number of bytes a front-to-back
    /// traversal inspected.</summary>
    public long BytesRead { get; private set; }

    /// <summary>Gets the offset of the most recent read request, which is where an interrupted traversal stopped.</summary>
    public long LastReadOffset { get; private set; }

    /// <summary>Gets the current length of the underlying file.</summary>
    public long CurrentLength => _inner.Length;

    /// <inheritdoc/>
    public int Read(Span<byte> destination, long offset)
    {
        if (offset >= Length || destination.IsEmpty)
        {
            return 0;
        }

        LastReadOffset = offset;

        long available = Length - offset;
        if (destination.Length > available)
        {
            destination = destination[..(int)available];
        }

        int read = _inner.Read(destination, offset);
        Shortened |= read == 0;
        BytesRead = Math.Max(BytesRead, offset + read);
        return read;
    }

    /// <inheritdoc/>
    public void Write(ReadOnlySpan<byte> source, long offset) => throw ReadOnly();

    /// <inheritdoc/>
    public void SetLength(long length) => throw ReadOnly();

    /// <inheritdoc/>
    public void FlushToDisk() => throw ReadOnly();

    /// <inheritdoc/>
    public void Dispose() => _inner.Dispose();

    private static InvalidOperationException ReadOnly() => new("A captured file is read-only.");
}
