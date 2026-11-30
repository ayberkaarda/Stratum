using System.Buffers;
using Stratum.Engine.IO;
using Stratum.Engine.Primitives;

namespace Stratum.Engine.Wal;

internal enum LogReadResult
{
    Record,
    EndOfFile,
    Defect,
}

/// <summary>Validates physical fragments and assembles complete records without owning the file.</summary>
internal sealed class LogReader : IDisposable
{
    private readonly int _maxRecordLength;
    private readonly IRandomAccessFile _file;
    private readonly string _fileName;
    private byte[]? _block;
    private byte[]? _record;
    private long _blockOffset;
    private long _partialOffset;
    private int _blockLength;
    private int _position;
    private int _recordLength;
    private bool _pending;
    private bool _resynchronizing;
    private bool _loaded;
    private bool _endOfFile;
    private bool _disposed;

    public LogReader(IRandomAccessFile file, string fileName, int maxRecordLength = LogFormat.WalRecordLimit)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(fileName);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxRecordLength);
        _maxRecordLength = maxRecordLength;
        _file = file;
        _fileName = fileName;
        _block = ArrayPool<byte>.Shared.Rent(LogFormat.BlockSize);
    }

    public long RecordOffset { get; private set; }
    public long DefectOffset { get; private set; }
    public string? DefectReason { get; private set; }

    public LogReadResult ReadRecord(out ReadOnlySpan<byte> record)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        record = default;
        while (!_endOfFile)
        {
            if (!_loaded || _position == _blockLength)
            {
                if (_loaded && _blockLength < LogFormat.BlockSize)
                {
                    return Finish();
                }

                if (_loaded)
                {
                    _blockOffset += LogFormat.BlockSize;
                }

                _blockLength = 0;
                _position = 0;
                _loaded = true;
                while (_blockLength < LogFormat.BlockSize)
                {
                    int read = _file.Read(_block.AsSpan(_blockLength, LogFormat.BlockSize - _blockLength), _blockOffset + _blockLength);
                    if (read == 0)
                    {
                        break;
                    }

                    _blockLength += read;
                }

                if (_blockLength == 0)
                {
                    return Finish();
                }
            }

            int left = LogFormat.BlockSize - _position;
            if (left < LogFormat.HeaderSize)
            {
                _position = _blockLength;
                continue;
            }

            long offset = _blockOffset + _position;
            if (_blockLength - _position < LogFormat.HeaderSize)
            {
                return HeaderDefect(offset, "Truncated fragment header");
            }

            ReadOnlySpan<byte> header = _block.AsSpan(_position, LogFormat.HeaderSize);
            int length = FixedWidth.ReadUInt16(header[4..]);
            byte type = header[6];
            if (type is < (byte)LogFragmentType.Full or > (byte)LogFragmentType.Last)
            {
                return HeaderDefect(offset, "Invalid fragment type");
            }

            if (LogFormat.HeaderSize + length > left)
            {
                return HeaderDefect(offset, "Fragment crosses a block boundary");
            }

            if (LogFormat.HeaderSize + length > _blockLength - _position)
            {
                return HeaderDefect(offset, "Truncated fragment payload");
            }

            ReadOnlySpan<byte> payload = _block.AsSpan(_position + LogFormat.HeaderSize, length);
            if (FixedWidth.ReadUInt32(header) != Checksum.Compute(type, payload))
            {
                return HeaderDefect(offset, "Fragment checksum mismatch");
            }

            if (type is (byte)LogFragmentType.Full or (byte)LogFragmentType.First)
            {
                if (_pending)
                {
                    // Leave the validated fragment in place so continuation can begin with it.
                    return ReportDefect(_partialOffset, "Interrupted partial record");
                }

                _resynchronizing = false;
                _recordLength = 0;
                _partialOffset = offset;
            }
            else if (!_pending)
            {
                _position += LogFormat.HeaderSize + length;
                if (_resynchronizing)
                {
                    continue;
                }

                return ReportDefect(offset, "Continuation fragment without a partial record");
            }

            _position += LogFormat.HeaderSize + length;
            if (length > _maxRecordLength - _recordLength)
            {
                return ReportDefect(_partialOffset, "Logical record exceeds the size limit");
            }

            Append(payload);
            if (type is (byte)LogFragmentType.Full or (byte)LogFragmentType.Last)
            {
                _pending = false;
                if (_recordLength == 0)
                {
                    return ReportDefect(_partialOffset, "Empty logical record");
                }

                RecordOffset = _partialOffset;
                record = _record.AsSpan(0, _recordLength);
                return LogReadResult.Record;
            }

            _pending = true;
        }

        return LogReadResult.EndOfFile;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_block is not null)
        {
            ArrayPool<byte>.Shared.Return(_block);
            _block = null;
        }

        if (_record is not null)
        {
            ArrayPool<byte>.Shared.Return(_record);
            _record = null;
        }
    }

    private void Append(ReadOnlySpan<byte> payload)
    {
        int size = _recordLength + payload.Length;
        if (_record is null || size > _record.Length)
        {
            byte[] replacement = ArrayPool<byte>.Shared.Rent(size);
            if (_record is not null)
            {
                _record.AsSpan(0, _recordLength).CopyTo(replacement);
                ArrayPool<byte>.Shared.Return(_record);
            }

            _record = replacement;
        }

        payload.CopyTo(_record.AsSpan(_recordLength));
        _recordLength = size;
    }

    private LogReadResult HeaderDefect(long offset, string reason)
    {
        _position = _blockLength;
        return ReportDefect(_pending ? _partialOffset : offset, reason);
    }

    private LogReadResult ReportDefect(long offset, string reason)
    {
        DefectOffset = offset;
        DefectReason = $"{_fileName}: {reason}.";
        _pending = false;
        _recordLength = 0;
        _resynchronizing = true;
        return LogReadResult.Defect;
    }

    private LogReadResult Finish()
    {
        _endOfFile = true;
        return _pending ? ReportDefect(_partialOffset, "End of file within a partial record") : LogReadResult.EndOfFile;
    }
}
