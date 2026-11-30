using Stratum.Engine.Primitives;
using Stratum.Engine.Write;

namespace Stratum;

/// <summary>
/// An ordered list of puts and deletes that the database applies atomically with one contiguous sequence range.
/// </summary>
/// <remarks>
/// <para>
/// The batch stores the FORMAT.md 6.4 representation: a 12-byte header whose sequence is 0 until the database assigns
/// one, followed by the encoded entries. Operations copy their arguments, preserve insertion order and may repeat a key;
/// the later operation on a key wins. A batch with no operations succeeds without consuming a sequence.
/// </para>
/// <para>
/// A batch holds at most 64 MiB of encoded representation. Keys contain 1 to 4096 bytes and values 0 to 4194304
/// bytes. The database may impose lower limits on the size and operation count of a batch it accepts.
/// </para>
/// <para>
/// A batch is not safe for concurrent mutation. It must not be mutated or disposed while a write that received it is
/// in progress; once that write completes, the batch may be cleared and reused.
/// </para>
/// </remarks>
public sealed class WriteBatch : IDisposable
{
    private readonly Lock _gate = new();
    private byte[] _representation;
    private int _length;
    private int _count;
    private bool _disposed;

    /// <summary>Initializes an empty batch.</summary>
    /// <param name="initialCapacity">The initial representation capacity in bytes, header included. Values below the
    /// 12-byte header are raised to it.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="initialCapacity"/> is negative or exceeds the
    /// 64 MiB representation limit.</exception>
    public WriteBatch(int initialCapacity = 4096)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(initialCapacity);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(initialCapacity, WriteBatchFormat.MaxRepresentationLength);
        _representation = new byte[Math.Max(initialCapacity, WriteBatchFormat.HeaderLength)];
        _length = WriteBatchFormat.HeaderLength;
    }

    /// <summary>Gets the number of operations in the batch.</summary>
    /// <exception cref="ObjectDisposedException">The batch has been disposed.</exception>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                ThrowIfDisposed();
                return _count;
            }
        }
    }

    /// <summary>Gets the size of the encoded representation in bytes, including the 12-byte header.</summary>
    /// <exception cref="ObjectDisposedException">The batch has been disposed.</exception>
    public long EncodedSize
    {
        get
        {
            lock (_gate)
            {
                ThrowIfDisposed();
                return _length;
            }
        }
    }

    /// <summary>Appends an operation that stores <paramref name="value"/> under <paramref name="key"/>.</summary>
    /// <param name="key">The user key; 1 to 4096 bytes.</param>
    /// <param name="value">The value; 0 to 4194304 bytes. An empty value is distinct from a deletion.</param>
    /// <returns>This batch.</returns>
    /// <exception cref="ArgumentException">The key or value length is out of range, or the operation would make the
    /// representation exceed 64 MiB. The batch is unchanged.</exception>
    /// <exception cref="ObjectDisposedException">The batch has been disposed.</exception>
    public WriteBatch Put(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value)
    {
        ValidateKey(key);
        if (value.Length > WriteBatchFormat.MaxValueLength)
        {
            throw new ArgumentException(
                $"The value length must not exceed {WriteBatchFormat.MaxValueLength} bytes.", nameof(value));
        }

        int entryLength = WriteBatchFormat.GetEntryLength(EntryType.Put, key.Length, value.Length);
        lock (_gate)
        {
            Span<byte> entry = Append(entryLength, nameof(value));
            entry[0] = (byte)EntryType.Put;
            int offset = 1 + Varint.WriteSlice(entry[1..], key);
            Varint.WriteSlice(entry[offset..], value);
            Commit(entryLength);
        }

        return this;
    }

    /// <summary>Appends an operation that deletes <paramref name="key"/>.</summary>
    /// <param name="key">The user key; 1 to 4096 bytes.</param>
    /// <returns>This batch.</returns>
    /// <exception cref="ArgumentException">The key length is out of range, or the operation would make the
    /// representation exceed 64 MiB. The batch is unchanged.</exception>
    /// <exception cref="ObjectDisposedException">The batch has been disposed.</exception>
    public WriteBatch Delete(ReadOnlySpan<byte> key)
    {
        ValidateKey(key);
        int entryLength = WriteBatchFormat.GetEntryLength(EntryType.Delete, key.Length, 0);
        lock (_gate)
        {
            Span<byte> entry = Append(entryLength, nameof(key));
            entry[0] = (byte)EntryType.Delete;
            Varint.WriteSlice(entry[1..], key);
            Commit(entryLength);
        }

        return this;
    }

    /// <summary>Removes every operation, keeping the allocated capacity for reuse.</summary>
    /// <exception cref="ObjectDisposedException">The batch has been disposed.</exception>
    public void Clear()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            _length = WriteBatchFormat.HeaderLength;
            _count = 0;
            WriteBatchFormat.WriteHeader(_representation, 0, 0);
        }
    }

    /// <summary>Releases the storage of the batch. Calling it more than once has no effect.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _representation = [];
            _length = 0;
            _count = 0;
        }
    }

    /// <summary>Reads the operation count and representation length as one consistent pair.</summary>
    /// <param name="count">The number of operations.</param>
    /// <param name="encodedSize">The representation length, header included.</param>
    /// <exception cref="ObjectDisposedException">The batch has been disposed.</exception>
    internal void GetShape(out int count, out int encodedSize)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            count = _count;
            encodedSize = _length;
        }
    }

    /// <summary>
    /// Copies the representation, with a zero first sequence, while holding the batch lock.
    /// </summary>
    /// <param name="destination">The buffer that receives the representation.</param>
    /// <param name="bytesWritten">The representation length, or 0 when <paramref name="destination"/> is too
    /// short.</param>
    /// <param name="count">The operation count of the copied representation, or 0 when nothing was copied.</param>
    /// <returns><see langword="false"/> when <paramref name="destination"/> is shorter than the representation, which
    /// can happen only if the batch was mutated after its size was read.</returns>
    /// <exception cref="ObjectDisposedException">The batch has been disposed.</exception>
    internal bool TryCopyTo(Span<byte> destination, out int bytesWritten, out int count)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            if (destination.Length < _length)
            {
                bytesWritten = 0;
                count = 0;
                return false;
            }

            _representation.AsSpan(0, _length).CopyTo(destination);
            bytesWritten = _length;
            count = _count;
            return true;
        }
    }

    private static void ValidateKey(ReadOnlySpan<byte> key)
    {
        if (key.Length is < InternalKey.MinUserKeyLength or > InternalKey.MaxUserKeyLength)
        {
            throw new ArgumentException(
                $"The key length must be between {InternalKey.MinUserKeyLength} and {InternalKey.MaxUserKeyLength} bytes.",
                nameof(key));
        }
    }

    private Span<byte> Append(int entryLength, string parameterName)
    {
        ThrowIfDisposed();
        long required = (long)_length + entryLength;
        if (required > WriteBatchFormat.MaxRepresentationLength)
        {
            throw new ArgumentException(
                $"The operation would make the batch exceed {WriteBatchFormat.MaxRepresentationLength} bytes.",
                parameterName);
        }

        if (required > _representation.Length)
        {
            long doubled = Math.Max(2L * _representation.Length, required);
            byte[] grown = new byte[(int)Math.Min(doubled, WriteBatchFormat.MaxRepresentationLength)];
            _representation.AsSpan(0, _length).CopyTo(grown);
            _representation = grown;
        }

        return _representation.AsSpan(_length, entryLength);
    }

    private void Commit(int entryLength)
    {
        _length += entryLength;
        _count++;
        WriteBatchFormat.WriteHeader(_representation, 0, (uint)_count);
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
}
