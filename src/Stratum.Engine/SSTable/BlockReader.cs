using System.Buffers;
using System.Buffers.Binary;
using Stratum.Engine.Primitives;
using Stratum.Engine.Primitives.Comparers;

namespace Stratum.Engine.SSTable;

internal readonly struct BlockReader
{
    [ThreadStatic] private static BlockIterator? _validationIterator;

    private BlockReader(ReadOnlyMemory<byte> contents, string fileName, long blockOffset, int count, int region, bool internalKeysValidated = false)
    {
        Contents = contents;
        FileName = fileName;
        BlockOffset = blockOffset;
        RestartCount = count;
        EntryRegionLength = region;
        InternalKeysValidated = internalKeysValidated;
    }

    internal bool InternalKeysValidated { get; }
    internal BlockReader WithValidatedInternalKeys() => new(Contents, FileName, BlockOffset, RestartCount, EntryRegionLength, true);

    public ReadOnlyMemory<byte> Contents { get; }
    public int RestartCount { get; }
    public int EntryRegionLength { get; }
    public string FileName { get; }
    public long BlockOffset { get; }
    internal StratumCorruptionException Corrupt(int offset) => new($"Invalid block contents at in-block offset {offset}.", FileName, BlockOffset);
    internal int Restart(int index) => BinaryPrimitives.ReadInt32LittleEndian(Contents.Span[(EntryRegionLength + 4 * index)..]);
    public static BlockReader Open(ReadOnlyMemory<byte> contents, string fileName, long blockOffset)
    {
        StratumCorruptionException Error() => new("Invalid restart array.", fileName, blockOffset);
        if (contents.Length < 8)
        {
            throw Error();
        }
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(contents.Span[^4..]);
        if (count < 1 || 4L * (count + 1L) >= contents.Length)
        {
            throw Error();
        }
        int region = contents.Length - 4 * ((int)count + 1);
        var result = new BlockReader(contents, fileName, blockOffset, (int)count, region);
        int previous = -1;
        for (int i = 0; i < result.RestartCount; i++)
        {
            int restart = result.Restart(i);
            if (restart < 0 || restart >= region || (i == 0 && restart != 0) || restart <= previous)
            {
                throw Error();
            }
            previous = restart;
        }
        return result;
    }

    public void Validate(InternalKeyComparer? comparer) => Validate(comparer, false);

    internal void Validate(InternalKeyComparer? comparer, bool isData)
    {
        BlockIterator iterator = _validationIterator ??= new(null);
        iterator.SetComparer(comparer);
        iterator.Reset(this);
        byte[] previous = ArrayPool<byte>.Shared.Rent(InternalKey.MaxUserKeyLength + 8);
        try
        {
            int length = 0;
            int restart = 0;
            bool hasPrevious = false;
            for (iterator.SeekToFirst(); iterator.IsValid; iterator.Next())
            {
                if (restart < RestartCount && Restart(restart) < iterator.EntryOffset)
                {
                    throw Corrupt(Restart(restart));
                }
                if (restart < RestartCount && Restart(restart) == iterator.EntryOffset)
                {
                    restart++;
                }
                if (isData && (iterator.Value.Length > 4194304 ||
                    InternalKey.TryParse(iterator.Key, out _, out _, out EntryType entryType) != InternalKeyStatus.Valid ||
                    (entryType == EntryType.Delete && !iterator.Value.IsEmpty)))
                {
                    throw Corrupt(iterator.EntryOffset);
                }
                if (hasPrevious && iterator.Compare(previous.AsSpan(0, length), iterator.Key) >= 0)
                {
                    throw Corrupt(iterator.EntryOffset);
                }
                iterator.Key.CopyTo(previous);
                length = iterator.Key.Length;
                hasPrevious = true;
            }
            if (restart != RestartCount)
            {
                throw Corrupt(EntryRegionLength);
            }
        }
        finally
        {
            iterator.Clear();
            iterator.SetComparer(null);
            ArrayPool<byte>.Shared.Return(previous);
        }
    }

    public int CountEntries()
    {
        var iterator = new BlockIterator(null);
        iterator.Reset(this);
        int count = 0;
        for (iterator.SeekToFirst(); iterator.IsValid; iterator.Next())
        {
            count++;
        }
        return count;
    }
}

internal sealed class BlockIterator
{
    private InternalKeyComparer? _comparer;
    private int _nextRestart;
    internal void SetComparer(InternalKeyComparer? comparer) => _comparer = comparer;
    private BlockReader _block;
    private readonly byte[] _key = new byte[InternalKey.MaxUserKeyLength + 8];
    private int _keyLength;
    private int _next;
    private int _valueOffset;
    internal int ValueOffset => _valueOffset;
    private int _valueLength;
    public BlockIterator(InternalKeyComparer? comparer)
    {
        _comparer = comparer;
    }

    public bool IsValid { get; private set; }
    public ReadOnlySpan<byte> Key
    {
        get
        {
            RequireValid();
            return _key.AsSpan(0, _keyLength);
        }
    }

    public ReadOnlySpan<byte> Value
    {
        get
        {
            RequireValid();
            return _block.Contents.Span.Slice(_valueOffset, _valueLength);
        }
    }

    public int EntryOffset { get; private set; }
    internal int Compare(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right) => _comparer == null ? left.SequenceCompareTo(right) : _comparer.Compare(left, right);
    private void RequireValid()
    {
        if (!IsValid)
        {
            throw new InvalidOperationException("Cursor is invalid.");
        }
    }

    public void Reset(BlockReader block)
    {
        _block = block;
        IsValid = false;
        _keyLength = 0;
    }

    public void Clear()
    {
        _block = default;
        IsValid = false;
        _keyLength = 0;
    }

    private uint Number(ref int offset)
    {
        if (offset >= _block.EntryRegionLength || Varint.TryRead(_block.Contents.Span.Slice(offset, _block.EntryRegionLength - offset), out uint value, out int consumed) != VarintStatus.Success)
        {
            throw _block.Corrupt(offset);
        }
        offset += consumed;
        return value;
    }

    private void Read(int offset, bool restart)
    {
        IsValid = false;
        if (offset == _block.EntryRegionLength)
        {
            return;
        }
        int start = offset;
        uint shared = Number(ref offset), added = Number(ref offset), value = Number(ref offset);
        if (shared > _keyLength || shared + (ulong)added > (ulong)_key.Length || (restart && shared != 0) || added + (ulong)value > (ulong)(_block.EntryRegionLength - offset))
        {
            throw _block.Corrupt(start);
        }
        if (restart)
        {
            int low = 0, high = _block.RestartCount;
            while (low < high)
            {
                int middle = (low + high) / 2;
                if (_block.Restart(middle) < start)
                {
                    low = middle + 1;
                }
                else
                {
                    high = middle;
                }
            }
            _nextRestart = low;
        }
        if (_nextRestart < _block.RestartCount && _block.Restart(_nextRestart) == start)
        {
            if (shared != 0)
            {
                throw _block.Corrupt(start);
            }
            _nextRestart++;
        }
        _block.Contents.Span.Slice(offset, (int)added).CopyTo(_key.AsSpan((int)shared));
        _keyLength = (int)(shared + added);
        if (!_block.InternalKeysValidated && _comparer != null && InternalKey.TryParse(_key.AsSpan(0, _keyLength), out _, out _, out _) != InternalKeyStatus.Valid)
        {
            throw _block.Corrupt(start);
        }
        _valueOffset = offset + (int)added;
        _valueLength = (int)value;
        _next = _valueOffset + _valueLength;
        EntryOffset = start;
        IsValid = true;
    }

    public void SeekToFirst()
    {
        _keyLength = 0;
        Read(0, true);
    }

    public void SeekToLast()
    {
        _keyLength = 0;
        Read(_block.Restart(_block.RestartCount - 1), true);
        while (IsValid && _next < _block.EntryRegionLength)
        {
            Next();
        }
    }

    public void Seek(ReadOnlySpan<byte> target)
    {
        int low = 0, high = _block.RestartCount - 1;
        while (low < high)
        {
            int middle = (low + high + 1) / 2;
            _keyLength = 0;
            Read(_block.Restart(middle), true);
            if (Compare(Key, target) < 0)
            {
                low = middle;
            }
            else
            {
                high = middle - 1;
            }
        }
        _keyLength = 0;
        Read(_block.Restart(low), true);
        while (IsValid && Compare(Key, target) < 0)
        {
            Next();
        }
    }

    public void SeekForPrev(ReadOnlySpan<byte> target)
    {
        Seek(target);
        if (!IsValid)
        {
            SeekToLast();
        }
        else if (Compare(Key, target) > 0)
        {
            Prev();
        }
    }

    public void Next()
    {
        RequireValid();
        Read(_next, false);
    }

    public void Prev()
    {
        RequireValid();
        int original = EntryOffset;
        if (original == 0)
        {
            IsValid = false;
            return;
        }
        int restart = 0, high = _block.RestartCount - 1;
        while (restart < high)
        {
            int middle = (restart + high + 1) / 2;
            if (_block.Restart(middle) < original)
            {
                restart = middle;
            }
            else
            {
                high = middle - 1;
            }
        }
        _keyLength = 0;
        Read(_block.Restart(restart), true);
        while (_next < original)
        {
            Next();
        }
    }
}
