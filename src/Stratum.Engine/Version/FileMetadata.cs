using Stratum.Engine.Primitives;

namespace Stratum.Engine.Version;

/// <summary>
/// The immutable description of one table file: the NewFile body of a version edit without its level
/// (FORMAT.md 7.2).
/// </summary>
/// <remarks>
/// <para>
/// Instances are immutable and thread-safe. The key arrays are owned by the instance and never mutated; the user-key
/// views returned by the range helpers alias them. Key order (smallest at or before largest under the database
/// comparer) is not checked here because it needs the comparer; <see cref="LsmVersion"/> and
/// <see cref="VersionEdit.ValidateKeyOrder"/> check it.
/// </para>
/// <para>
/// User-key range helpers treat the file as the closed interval <c>[SmallestUserKey, LargestUserKey]</c>.
/// </para>
/// </remarks>
internal sealed class FileMetadata
{
    /// <summary>The largest file number (FORMAT.md 3).</summary>
    public const ulong MaxFileNumber = long.MaxValue;

    private readonly byte[] _smallest;
    private readonly byte[] _largest;

    /// <summary>Initializes a new instance and takes ownership of the key arrays.</summary>
    /// <param name="number">The file number, 1 to <see cref="MaxFileNumber"/>.</param>
    /// <param name="size">The total size of the table file in bytes; not negative.</param>
    /// <param name="smallest">The smallest internal key in the file; the caller must not mutate it afterwards.</param>
    /// <param name="largest">The largest internal key in the file; the caller must not mutate it afterwards.</param>
    /// <param name="smallestSequence">The smallest sequence number in the file.</param>
    /// <param name="largestSequence">The largest sequence number in the file.</param>
    /// <exception cref="ArgumentNullException">A key is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">A key is not a valid internal key.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The number, size or a sequence is out of range, or
    /// <paramref name="smallestSequence"/> exceeds <paramref name="largestSequence"/>.</exception>
    public FileMetadata(
        ulong number,
        long size,
        byte[] smallest,
        byte[] largest,
        ulong smallestSequence,
        ulong largestSequence)
    {
        ArgumentNullException.ThrowIfNull(smallest);
        ArgumentNullException.ThrowIfNull(largest);
        if (number is 0 or > MaxFileNumber)
        {
            throw new ArgumentOutOfRangeException(nameof(number), number, "A file number must be 1 to 2^63 - 1.");
        }

        ArgumentOutOfRangeException.ThrowIfNegative(size);
        ValidateKey(smallest, nameof(smallest));
        ValidateKey(largest, nameof(largest));
        if (!InternalKey.IsValidSequence(smallestSequence))
        {
            throw new ArgumentOutOfRangeException(nameof(smallestSequence), smallestSequence, "Invalid sequence number.");
        }

        if (!InternalKey.IsValidSequence(largestSequence) || largestSequence < smallestSequence)
        {
            throw new ArgumentOutOfRangeException(
                nameof(largestSequence), largestSequence, "The largest sequence must be valid and not below the smallest.");
        }

        Number = number;
        Size = size;
        _smallest = smallest;
        _largest = largest;
        SmallestSequence = smallestSequence;
        LargestSequence = largestSequence;
    }

    /// <summary>Gets the file number.</summary>
    public ulong Number { get; }

    /// <summary>Gets the total file size in bytes.</summary>
    public long Size { get; }

    /// <summary>Gets the smallest internal key.</summary>
    public ReadOnlySpan<byte> Smallest => _smallest;

    /// <summary>Gets the largest internal key.</summary>
    public ReadOnlySpan<byte> Largest => _largest;

    /// <summary>Gets the smallest internal key as read-only memory over the owned array.</summary>
    public ReadOnlyMemory<byte> SmallestMemory => _smallest;

    /// <summary>Gets the largest internal key as read-only memory over the owned array.</summary>
    public ReadOnlyMemory<byte> LargestMemory => _largest;

    /// <summary>Gets the user key of <see cref="Smallest"/>.</summary>
    public ReadOnlySpan<byte> SmallestUserKey => InternalKey.ExtractUserKey(_smallest);

    /// <summary>Gets the user key of <see cref="Largest"/>.</summary>
    public ReadOnlySpan<byte> LargestUserKey => InternalKey.ExtractUserKey(_largest);

    /// <summary>Gets the smallest sequence number.</summary>
    public ulong SmallestSequence { get; }

    /// <summary>Gets the largest sequence number.</summary>
    public ulong LargestSequence { get; }

    /// <summary>Gets the relative table file name, <c>NNNNNN.sst</c>.</summary>
    public string FileName => IO.DatabaseFileNames.Table((long)Number);

    /// <summary>Determines whether every key of the file orders before <paramref name="userKey"/>.</summary>
    /// <param name="comparer">The database comparer.</param>
    /// <param name="userKey">A user key.</param>
    /// <returns><see langword="true"/> when <c>LargestUserKey &lt; userKey</c>.</returns>
    public bool IsBefore(IKeyComparer comparer, ReadOnlySpan<byte> userKey) =>
        comparer.Compare(LargestUserKey, userKey) < 0;

    /// <summary>Determines whether every key of the file orders after <paramref name="userKey"/>.</summary>
    /// <param name="comparer">The database comparer.</param>
    /// <param name="userKey">A user key.</param>
    /// <returns><see langword="true"/> when <c>SmallestUserKey &gt; userKey</c>.</returns>
    public bool IsAfter(IKeyComparer comparer, ReadOnlySpan<byte> userKey) =>
        comparer.Compare(SmallestUserKey, userKey) > 0;

    /// <summary>Determines whether the user-key range of the file contains <paramref name="userKey"/>.</summary>
    /// <param name="comparer">The database comparer.</param>
    /// <param name="userKey">A user key.</param>
    /// <returns><see langword="true"/> when <c>SmallestUserKey &lt;= userKey &lt;= LargestUserKey</c>.</returns>
    public bool ContainsUserKey(IKeyComparer comparer, ReadOnlySpan<byte> userKey) =>
        !IsBefore(comparer, userKey) && !IsAfter(comparer, userKey);

    /// <summary>Determines whether the file overlaps the closed user-key range
    /// <c>[smallestUserKey, largestUserKey]</c>.</summary>
    /// <param name="comparer">The database comparer.</param>
    /// <param name="smallestUserKey">The inclusive lower end; empty means unbounded below (user keys are never
    /// empty).</param>
    /// <param name="largestUserKey">The inclusive upper end; empty means unbounded above.</param>
    /// <returns><see langword="true"/> when the ranges share at least one user key.</returns>
    public bool OverlapsUserRange(IKeyComparer comparer, ReadOnlySpan<byte> smallestUserKey, ReadOnlySpan<byte> largestUserKey) =>
        (smallestUserKey.IsEmpty || !IsBefore(comparer, smallestUserKey))
        && (largestUserKey.IsEmpty || !IsAfter(comparer, largestUserKey));

    /// <summary>Creates the public description of the file at <paramref name="level"/>.</summary>
    /// <param name="level">The level of the file, 0 to 6.</param>
    /// <returns>A description whose keys are the smallest and largest <em>user</em> keys, sharing the owned
    /// immutable arrays.</returns>
    public FileDescription Describe(int level)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(level);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(level, LsmVersion.MaxLevel);
        return new FileDescription(
            Number,
            level,
            Size,
            _smallest.AsMemory(0, _smallest.Length - InternalKey.TrailerSize),
            _largest.AsMemory(0, _largest.Length - InternalKey.TrailerSize),
            SmallestSequence,
            LargestSequence);
    }

    private static void ValidateKey(byte[] key, string parameterName)
    {
        InternalKeyStatus status = InternalKey.TryParse(key, out _, out _, out _);
        if (status != InternalKeyStatus.Valid)
        {
            throw new ArgumentException($"Invalid internal key: {InternalKey.Describe(status)}.", parameterName);
        }
    }
}
