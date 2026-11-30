namespace Stratum.Engine.SSTable.Filters;

/// <summary>
/// Collects the keys of one bloom filter block and encodes it (FORMAT.md 8.8). Stores one 64-bit hash per added key
/// and skips a key equal to the previously added one. Single-threaded.
/// </summary>
internal sealed class BloomFilterBuilder
{
    private const int InitialCapacity = 64;

    private ulong[] _hashes = new ulong[InitialCapacity];
    private byte[] _lastKey = [];
    private int _lastKeyLength;
    private long _keyCount;

    /// <summary>Initializes a new instance of the <see cref="BloomFilterBuilder"/> class.</summary>
    /// <param name="bitsPerKey">The bits per key, from 1 to 32.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="bitsPerKey"/> is out of range.</exception>
    public BloomFilterBuilder(int bitsPerKey)
    {
        ProbeCount = BloomFilterPolicy.GetProbeCount(bitsPerKey);
        BitsPerKey = bitsPerKey;
    }

    /// <summary>Gets the bits per key.</summary>
    public int BitsPerKey { get; }

    /// <summary>Gets the number of keys added, after consecutive duplicates were skipped.</summary>
    public long KeyCount => _keyCount;

    /// <summary>Gets the probe count written into the block.</summary>
    internal int ProbeCount { get; }

    /// <summary>Adds a key, unless it equals the previously added key.</summary>
    /// <param name="key">The user key or extracted prefix.</param>
    public void Add(ReadOnlySpan<byte> key)
    {
        if (_keyCount > 0 && key.SequenceEqual(_lastKey.AsSpan(0, _lastKeyLength)))
        {
            return;
        }

        if (_keyCount == _hashes.Length)
        {
            Array.Resize(ref _hashes, checked(_hashes.Length * 2));
        }

        _hashes[_keyCount] = BloomFilterPolicy.GetHash(key);
        _keyCount++;

        if (_lastKey.Length < key.Length)
        {
            _lastKey = new byte[Math.Max(key.Length, _lastKey.Length * 2)];
        }

        key.CopyTo(_lastKey);
        _lastKeyLength = key.Length;
    }

    /// <summary>Gets the encoded block length: the bit array plus the probe-count byte.</summary>
    /// <returns>The block contents length in bytes.</returns>
    public long GetEncodedLength() => BloomFilterPolicy.GetBitArrayBytes(_keyCount, BitsPerKey) + 1;

    /// <summary>Encodes the filter block contents.</summary>
    /// <param name="destination">A span of exactly <see cref="GetEncodedLength"/> bytes.</param>
    /// <exception cref="ArgumentException"><paramref name="destination"/> has a different length.</exception>
    public void WriteTo(Span<byte> destination)
    {
        if (destination.Length != GetEncodedLength())
        {
            throw new ArgumentException("The destination length must equal the encoded filter length.", nameof(destination));
        }

        Span<byte> bits = destination[..^1];
        bits.Clear();
        ReadOnlySpan<ulong> hashes = _hashes.AsSpan(0, (int)_keyCount);
        for (int index = 0; index < hashes.Length; index++)
        {
            BloomFilterPolicy.SetBits(bits, hashes[index], ProbeCount);
        }

        destination[^1] = (byte)ProbeCount;
    }
}
