using System.Buffers;
using Stratum.Engine.IO;
using Stratum.Engine.Primitives;

namespace Stratum.Engine.Wal;

/// <summary>Frames logical records into single positional appends without owning the file.</summary>
internal sealed class LogWriter : IDisposable
{
    private readonly IRandomAccessFile _file;
    private readonly int _maxRecordLength;
    private readonly object _ioGate = new();
    private byte[]? _buffer;
    private long _length;
    private bool _faulted;
    private bool _disposed;

    public LogWriter(IRandomAccessFile file, long startOffset = 0, int maxRecordLength = LogFormat.WalRecordLimit)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentOutOfRangeException.ThrowIfNegative(startOffset);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxRecordLength);
        _maxRecordLength = maxRecordLength;
        _file = file;
        _length = startOffset;
    }

    public long Length => Volatile.Read(ref _length);
    public bool IsFaulted => Volatile.Read(ref _faulted);

    public void AddRecord(ReadOnlySpan<byte> record)
    {
        CheckState();
        if (record.IsEmpty || record.Length > _maxRecordLength)
        {
            throw new ArgumentException("A logical record must be non-empty and within the configured size limit.", nameof(record));
        }

        long start = Length;
        int blockPosition = (int)(start % LogFormat.BlockSize);
        int remaining = record.Length;
        int size = 0;
        do
        {
            int left = LogFormat.BlockSize - blockPosition;
            if (left < LogFormat.HeaderSize)
            {
                size = checked(size + left);
                blockPosition = 0;
                left = LogFormat.BlockSize;
            }

            int count = Math.Min(left - LogFormat.HeaderSize, remaining);
            size = checked(size + LogFormat.HeaderSize + count);
            remaining -= count;
            blockPosition = (blockPosition + LogFormat.HeaderSize + count) % LogFormat.BlockSize;
        } while (remaining > 0);

        long end = checked(start + size);
        if (_buffer is null || _buffer.Length < size)
        {
            byte[] replacement = ArrayPool<byte>.Shared.Rent(size);
            if (_buffer is not null)
            {
                ArrayPool<byte>.Shared.Return(_buffer);
            }

            _buffer = replacement;
        }

        Span<byte> output = _buffer.AsSpan(0, size);
        int position = 0;
        int consumed = 0;
        bool first = true;
        blockPosition = (int)(start % LogFormat.BlockSize);
        do
        {
            int left = LogFormat.BlockSize - blockPosition;
            if (left < LogFormat.HeaderSize)
            {
                output.Slice(position, left).Clear();
                position += left;
                blockPosition = 0;
                left = LogFormat.BlockSize;
            }

            int count = Math.Min(left - LogFormat.HeaderSize, record.Length - consumed);
            bool last = consumed + count == record.Length;
            LogFragmentType type = first
                ? (last ? LogFragmentType.Full : LogFragmentType.First)
                : (last ? LogFragmentType.Last : LogFragmentType.Middle);
            Span<byte> header = output.Slice(position, LogFormat.HeaderSize);
            ReadOnlySpan<byte> payload = record.Slice(consumed, count);
            FixedWidth.WriteUInt32(header, Checksum.Compute((byte)type, payload));
            FixedWidth.WriteUInt16(header[4..], (ushort)count);
            header[6] = (byte)type;
            payload.CopyTo(output[(position + LogFormat.HeaderSize)..]);
            position += LogFormat.HeaderSize + count;
            consumed += count;
            blockPosition = (blockPosition + LogFormat.HeaderSize + count) % LogFormat.BlockSize;
            first = false;
        } while (consumed < record.Length);

        // The file contract requires serialized writes and flushes. Framing stays outside this gate.
        lock (_ioGate)
        {
            CheckState();
            try
            {
                _file.Write(output, start);
                Volatile.Write(ref _length, end);
            }
            catch
            {
                Volatile.Write(ref _faulted, true);
                throw;
            }
        }
    }

    public void Sync()
    {
        lock (_ioGate)
        {
            CheckState();
            try
            {
                _file.FlushToDisk();
            }
            catch
            {
                Volatile.Write(ref _faulted, true);
                throw;
            }
        }
    }

    public void Dispose()
    {
        lock (_ioGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_buffer is not null)
            {
                ArrayPool<byte>.Shared.Return(_buffer);
                _buffer = null;
            }
        }
    }

    private void CheckState()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (IsFaulted)
        {
            throw new InvalidOperationException("The log writer has faulted and requires reopening.");
        }
    }
}
