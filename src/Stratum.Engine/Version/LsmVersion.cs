using System.Diagnostics.CodeAnalysis;
using Stratum.Engine.Primitives;
using Stratum.Engine.Primitives.Comparers;

namespace Stratum.Engine.Version;

/// <summary>
/// An immutable, reference-counted set of table files across the seven levels, plus the compact pointers that
/// belong to it (ARCHITECTURE.md 7).
/// </summary>
/// <remarks>
/// <para>
/// Level 0 is ordered by file number ascending; its files may overlap, and a higher number is newer. Levels 1 to 6
/// are ordered by smallest internal key and are disjoint in user-key space: for adjacent files
/// <c>LargestUserKey(left) &lt; SmallestUserKey(right)</c>. The constructor sorts its input into that order and
/// rejects violations, so every instance satisfies these invariants.
/// </para>
/// <para>
/// A new instance holds one reference owned by its creator. <see cref="TryAcquire"/> succeeds only while the count is
/// nonzero, so a released version is never resurrected. The release that brings the count to zero invokes the
/// callback passed to the constructor exactly once, on the releasing thread; that callback must not block or perform
/// I/O. All members are thread-safe; query members never allocate.
/// </para>
/// </remarks>
internal sealed class LsmVersion
{
    /// <summary>The number of levels.</summary>
    public const int LevelCount = 7;

    /// <summary>The deepest level.</summary>
    public const int MaxLevel = LevelCount - 1;

    private readonly FileMetadata[][] _levels;
    private readonly long[] _levelBytes;
    private readonly byte[]?[] _compactPointers;
    private readonly Action<LsmVersion>? _released;
    private int _references = 1;

    /// <summary>Initializes a new version.</summary>
    /// <param name="id">The version identifier; the coordinator assigns increasing values.</param>
    /// <param name="comparer">The database internal key comparer.</param>
    /// <param name="levels">Exactly <see cref="LevelCount"/> file lists in any order; copied and sorted.</param>
    /// <param name="compactPointers">Exactly <see cref="LevelCount"/> entries, each a valid internal key or
    /// <see langword="null"/>; the arrays are shared and must never be mutated.</param>
    /// <param name="released">Invoked once when the reference count reaches zero.</param>
    /// <exception cref="ArgumentNullException">An argument or list element is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">The array lengths are wrong, a compact pointer is not a valid internal
    /// key, a file number appears twice, a file has
    /// <c>smallest &gt; largest</c>, or files at a level of 1 to 6 overlap in user-key space.</exception>
    public LsmVersion(
        ulong id,
        InternalKeyComparer comparer,
        IReadOnlyList<FileMetadata>[] levels,
        byte[]?[] compactPointers,
        Action<LsmVersion>? released = null)
    {
        ArgumentNullException.ThrowIfNull(comparer);
        ArgumentNullException.ThrowIfNull(levels);
        ArgumentNullException.ThrowIfNull(compactPointers);
        if (levels.Length != LevelCount || compactPointers.Length != LevelCount)
        {
            throw new ArgumentException($"Exactly {LevelCount} levels and compact pointers are required.", nameof(levels));
        }

        Id = id;
        Comparer = comparer;
        _released = released;
        _levels = new FileMetadata[LevelCount][];
        _levelBytes = new long[LevelCount];
        _compactPointers = (byte[]?[])compactPointers.Clone();
        foreach (byte[]? pointer in _compactPointers)
        {
            if (pointer is not null && InternalKey.TryParse(pointer, out _, out _, out _) != InternalKeyStatus.Valid)
            {
                throw new ArgumentException("A compact pointer is not a valid internal key.", nameof(compactPointers));
            }
        }

        var numbers = new HashSet<ulong>();
        for (int level = 0; level < LevelCount; level++)
        {
            IReadOnlyList<FileMetadata> source = levels[level] ?? throw new ArgumentNullException(nameof(levels));
            var files = new FileMetadata[source.Count];
            long bytes = 0;
            for (int index = 0; index < files.Length; index++)
            {
                FileMetadata file = source[index] ?? throw new ArgumentNullException(nameof(levels));
                if (!numbers.Add(file.Number))
                {
                    throw new ArgumentException($"File {file.Number} appears more than once.", nameof(levels));
                }

                if (comparer.Compare(file.Smallest, file.Largest) > 0)
                {
                    throw new ArgumentException($"File {file.Number} has smallest > largest.", nameof(levels));
                }

                files[index] = file;
                bytes = checked(bytes + file.Size);
            }

            if (level == 0)
            {
                Array.Sort(files, static (left, right) => left.Number.CompareTo(right.Number));
            }
            else
            {
                Array.Sort(files, (left, right) =>
                {
                    int order = comparer.Compare(left.Smallest, right.Smallest);
                    return order != 0 ? order : left.Number.CompareTo(right.Number);
                });
                for (int index = 1; index < files.Length; index++)
                {
                    if (comparer.UserComparer.Compare(files[index - 1].LargestUserKey, files[index].SmallestUserKey) >= 0)
                    {
                        throw new ArgumentException(
                            $"Files {files[index - 1].Number} and {files[index].Number} overlap at level {level}.",
                            nameof(levels));
                    }
                }
            }

            _levels[level] = files;
            _levelBytes[level] = bytes;
            TotalBytes = checked(TotalBytes + bytes);
            TotalFileCount += files.Length;
        }
    }

    /// <summary>Gets the version identifier.</summary>
    public ulong Id { get; }

    /// <summary>Gets the database internal key comparer.</summary>
    public InternalKeyComparer Comparer { get; }

    /// <summary>Gets the number of files across all levels.</summary>
    public int TotalFileCount { get; }

    /// <summary>Gets the total size of all files in bytes.</summary>
    public long TotalBytes { get; }

    /// <summary>Gets the current reference count.</summary>
    public int ReferenceCount => Volatile.Read(ref _references);

    /// <summary>Gets the files of a level in level order.</summary>
    /// <param name="level">The level, 0 to 6.</param>
    /// <returns>Level 0 by file number ascending; deeper levels by key range.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="level"/> is out of range.</exception>
    public ReadOnlySpan<FileMetadata> GetFiles(int level) => _levels[CheckLevel(level)];

    /// <summary>Gets the number of files at a level.</summary>
    /// <param name="level">The level, 0 to 6.</param>
    /// <returns>The file count.</returns>
    public int GetFileCount(int level) => _levels[CheckLevel(level)].Length;

    /// <summary>Gets the total file size at a level.</summary>
    /// <param name="level">The level, 0 to 6.</param>
    /// <returns>The sum of <see cref="FileMetadata.Size"/>.</returns>
    public long GetLevelBytes(int level) => _levelBytes[CheckLevel(level)];

    /// <summary>Gets the compact pointer of a level.</summary>
    /// <param name="level">The level, 0 to 6.</param>
    /// <param name="internalKey">The largest internal key of the last compaction input at the level, or empty.</param>
    /// <returns><see langword="true"/> when the level has a pointer.</returns>
    public bool TryGetCompactPointer(int level, out ReadOnlySpan<byte> internalKey)
    {
        byte[]? pointer = _compactPointers[CheckLevel(level)];
        internalKey = pointer;
        return pointer is not null;
    }

    /// <summary>Determines whether a level holds a file number.</summary>
    /// <param name="level">The level, 0 to 6.</param>
    /// <param name="number">The file number.</param>
    /// <returns><see langword="true"/> when the file is at that level.</returns>
    public bool ContainsFile(int level, ulong number)
    {
        foreach (FileMetadata file in _levels[CheckLevel(level)])
        {
            if (file.Number == number)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Finds, at a level of 1 to 6, the index of the first file whose largest user key is at or after
    /// <paramref name="userKey"/> (binary search).</summary>
    /// <param name="level">The level, 1 to 6.</param>
    /// <param name="userKey">A user key.</param>
    /// <returns>The index, or the file count when every file orders before the key.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="level"/> is not 1 to 6.</exception>
    public int FindFile(int level, ReadOnlySpan<byte> userKey)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(level, 1);
        FileMetadata[] files = _levels[CheckLevel(level)];
        IKeyComparer comparer = Comparer.UserComparer;
        int low = 0;
        int high = files.Length;
        while (low < high)
        {
            int middle = (low + high) >>> 1;
            if (comparer.Compare(files[middle].LargestUserKey, userKey) < 0)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return low;
    }

    /// <summary>Finds, at a level of 1 to 6, the only file whose user-key range can contain
    /// <paramref name="userKey"/>.</summary>
    /// <param name="level">The level, 1 to 6.</param>
    /// <param name="userKey">A user key.</param>
    /// <param name="file">The file, or <see langword="null"/>.</param>
    /// <returns><see langword="true"/> when a file's range contains the key.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="level"/> is not 1 to 6.</exception>
    public bool TryGetFileForKey(int level, ReadOnlySpan<byte> userKey, [NotNullWhen(true)] out FileMetadata? file)
    {
        int index = FindFile(level, userKey);
        FileMetadata[] files = _levels[level];
        if (index < files.Length && !files[index].IsAfter(Comparer.UserComparer, userKey))
        {
            file = files[index];
            return true;
        }

        file = null;
        return false;
    }

    /// <summary>Determines whether any file of a level has a user-key range containing <paramref name="userKey"/>.
    /// </summary>
    /// <param name="level">The level, 0 to 6.</param>
    /// <param name="userKey">A user key.</param>
    /// <returns><see langword="true"/> when the level may contain the key.</returns>
    public bool LevelMayContainKey(int level, ReadOnlySpan<byte> userKey)
    {
        if (CheckLevel(level) > 0)
        {
            return TryGetFileForKey(level, userKey, out _);
        }

        foreach (FileMetadata file in _levels[0])
        {
            if (file.ContainsUserKey(Comparer.UserComparer, userKey))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Appends the files of a level that overlap the closed user-key range
    /// <c>[smallestUserKey, largestUserKey]</c>, in level order. Level 0 is not expanded to its overlap closure.
    /// </summary>
    /// <param name="level">The level, 0 to 6.</param>
    /// <param name="smallestUserKey">The inclusive lower end; empty means unbounded below.</param>
    /// <param name="largestUserKey">The inclusive upper end; empty means unbounded above.</param>
    /// <param name="destination">Receives the files; not cleared.</param>
    /// <exception cref="ArgumentNullException"><paramref name="destination"/> is <see langword="null"/>.</exception>
    public void GetOverlappingFiles(
        int level,
        ReadOnlySpan<byte> smallestUserKey,
        ReadOnlySpan<byte> largestUserKey,
        List<FileMetadata> destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        FileMetadata[] files = _levels[CheckLevel(level)];
        IKeyComparer comparer = Comparer.UserComparer;
        int start = level > 0 && !smallestUserKey.IsEmpty ? FindFile(level, smallestUserKey) : 0;
        for (int index = start; index < files.Length; index++)
        {
            FileMetadata file = files[index];
            if (file.OverlapsUserRange(comparer, smallestUserKey, largestUserKey))
            {
                destination.Add(file);
            }
            else if (level > 0 && !largestUserKey.IsEmpty && file.IsAfter(comparer, largestUserKey))
            {
                break;
            }
        }
    }

    /// <summary>Adds every file number of this version to <paramref name="destination"/>.</summary>
    /// <param name="destination">The set that receives the numbers.</param>
    /// <exception cref="ArgumentNullException"><paramref name="destination"/> is <see langword="null"/>.</exception>
    public void AddFileNumbersTo(ISet<ulong> destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        foreach (FileMetadata[] files in _levels)
        {
            foreach (FileMetadata file in files)
            {
                destination.Add(file.Number);
            }
        }
    }

    /// <summary>Adds a reference while the count is nonzero.</summary>
    /// <returns><see langword="false"/> once the version has been released.</returns>
    public bool TryAcquire()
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

    /// <summary>Adds a reference.</summary>
    /// <exception cref="ObjectDisposedException">The version has been released.</exception>
    public void Acquire() => ObjectDisposedException.ThrowIf(!TryAcquire(), this);

    /// <summary>Releases one reference; the last release invokes the release callback.</summary>
    /// <exception cref="InvalidOperationException">More references were released than acquired.</exception>
    public void Release()
    {
        int remaining = Interlocked.Decrement(ref _references);
        if (remaining < 0)
        {
            Interlocked.Increment(ref _references);
            throw new InvalidOperationException("The version was released more often than acquired.");
        }

        if (remaining == 0)
        {
            _released?.Invoke(this);
        }
    }

    private static int CheckLevel(int level)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(level);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(level, MaxLevel);
        return level;
    }
}
