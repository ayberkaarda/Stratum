using System.Buffers;
using System.Buffers.Binary;
using Stratum.Engine.Primitives;

namespace Stratum.Engine.SSTable;

internal sealed class BlockBuilder
{
    private readonly ArrayBufferWriter<byte> _bytes = new();
    private readonly List<int> _restarts = [0];
    private byte[] _lastKey = [];
    private bool _finished;
    public BlockBuilder(int restartInterval)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(restartInterval, 1);
        RestartInterval = restartInterval;
    }

    public int RestartInterval { get; }
    public int EntryCount { get; private set; }
    public bool IsEmpty => EntryCount == 0;
    public ReadOnlySpan<byte> LastKey => _lastKey;
    public long CurrentSize => _finished ? _bytes.WrittenCount : (long)_bytes.WrittenCount + 4 * _restarts.Count + 4;
    private int Shared(ReadOnlySpan<byte> key)
    {
        if (EntryCount % RestartInterval == 0)
        {
            return 0;
        }
        int length = 0;
        while (length < key.Length && length < _lastKey.Length && key[length] == _lastKey[length])
        {
            length++;
        }
        return length;
    }

    public long GetSizeWithEntry(ReadOnlySpan<byte> key, int valueLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(valueLength);
        int shared = Shared(key);
        return CurrentSize + Varint.GetLength((uint)shared) + Varint.GetLength((uint)(key.Length - shared)) + Varint.GetLength((uint)valueLength) + key.Length - shared + valueLength + (EntryCount > 0 && EntryCount % RestartInterval == 0 ? 4 : 0);
    }

    public static long GetFreshBlockSize(int keyLength, int valueLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(keyLength);
        ArgumentOutOfRangeException.ThrowIfNegative(valueLength);
        return 9L + Varint.GetLength((uint)keyLength) + Varint.GetLength((uint)valueLength) + keyLength + valueLength;
    }

    public void Add(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value)
    {
        if (_finished)
        {
            throw new InvalidOperationException("Block is finished.");
        }
        int shared = Shared(key);
        if (EntryCount > 0 && EntryCount % RestartInterval == 0)
        {
            _restarts.Add(_bytes.WrittenCount);
        }
        Varint.Write(_bytes, (uint)shared);
        Varint.Write(_bytes, (uint)(key.Length - shared));
        Varint.Write(_bytes, (uint)value.Length);
        _bytes.Write(key[shared..]);
        _bytes.Write(value);
        _lastKey = key.ToArray();
        EntryCount++;
    }

    public ReadOnlySpan<byte> Finish()
    {
        if (!_finished)
        {
            foreach (int restart in _restarts)
            {
                BinaryPrimitives.WriteInt32LittleEndian(_bytes.GetSpan(4), restart);
                _bytes.Advance(4);
            }
            BinaryPrimitives.WriteInt32LittleEndian(_bytes.GetSpan(4), _restarts.Count);
            _bytes.Advance(4);
            _finished = true;
        }
        return _bytes.WrittenSpan;
    }

    public void Reset()
    {
        _bytes.Clear();
        _restarts.Clear();
        _restarts.Add(0);
        _lastKey = [];
        EntryCount = 0;
        _finished = false;
    }
}
