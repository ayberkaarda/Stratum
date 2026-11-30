using Stratum.Engine.Cache;
using Stratum.Engine.IO;
using Stratum.Engine.Primitives;
using Stratum.Engine.Primitives.Comparers;
using Stratum.Engine.SSTable;

namespace Stratum.Engine.Tests.Cache;

public sealed class TableCacheTests
{
    private const string Directory = "db";

    private static InMemoryFileSystem NewFileSystemWithTables(params long[] numbers)
    {
        var fileSystem = new InMemoryFileSystem();
        fileSystem.CreateDirectory(Directory);
        foreach (long number in numbers)
        {
            WriteTable(fileSystem, number);
        }

        return fileSystem;
    }

    private static void WriteTable(InMemoryFileSystem fileSystem, long number)
    {
        var options = new TableBuilderOptions(
            InternalKeyComparer.Bytewise, 4096, 10, null, 0, BlockCompression.None, 1, DateTimeOffset.UnixEpoch);
        using IRandomAccessFile file = fileSystem.CreateFile(Path.Combine(Directory, DatabaseFileNames.Table(number)));
        using var builder = new TableBuilder(file, DatabaseFileNames.Table(number), options);
        byte[] key = new byte[InternalKey.GetEncodedLength(8)];
        for (int index = 0; index < 50; index++)
        {
            InternalKey.Encode(key, BitConverter.GetBytes((ulong)index), (ulong)(index + 1), EntryType.Put);
            builder.Add(key, [(byte)index, (byte)number]);
        }

        builder.Finish();
    }

    // A real lookup that reads through the file: fails if the reader or its file was closed while leased.
    private static void AssertLookup(TableReader reader, long number)
    {
        var destination = new System.Buffers.ArrayBufferWriter<byte>();
        TableLookupResult result = reader.Get(BitConverter.GetBytes(7UL), InternalKey.MaxSequence, destination, fillCache: false);
        if (result != TableLookupResult.Found || destination.WrittenSpan.Length != 2
            || destination.WrittenSpan[0] != 7 || destination.WrittenSpan[1] != (byte)number)
        {
            throw new InvalidOperationException("The leased reader returned an unexpected lookup result.");
        }
    }

    private static TableCache NewCache(IFileSystem fileSystem, int capacity, BlockCache? blockCache = null) =>
        new(fileSystem, Directory, capacity, InternalKeyComparer.Bytewise, null, blockCache);

    [Fact]
    public void Constructor_RejectsInvalidArguments()
    {
        var fileSystem = new InMemoryFileSystem();
        Assert.Throws<ArgumentNullException>(() => new TableCache(null!, Directory, 1, InternalKeyComparer.Bytewise, null, null));
        Assert.Throws<ArgumentException>(() => new TableCache(fileSystem, string.Empty, 1, InternalKeyComparer.Bytewise, null, null));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TableCache(fileSystem, Directory, -1, InternalKeyComparer.Bytewise, null, null));
        Assert.Throws<ArgumentNullException>(() => new TableCache(fileSystem, Directory, 1, null!, null, null));
    }

    [Fact]
    public void Borrow_SharesOneReaderAndCountsMetadata()
    {
        var fileSystem = new CountingFileSystem(NewFileSystemWithTables(1));
        using TableCache cache = NewCache(fileSystem, 4);

        using TableCacheLease first = cache.Borrow(1);
        using TableCacheLease second = cache.Borrow(1);

        Assert.Same(first.Reader, second.Reader);
        Assert.Equal(1, fileSystem.Opened);
        Assert.Equal(1, cache.EntryCount);
        Assert.Equal(first.Reader.ResidentMetadataBytes, cache.MetadataBytes);
        Assert.Equal(1UL, first.Reader.FileNumber);
        AssertLookup(first.Reader, 1);
    }

    [Fact]
    public void DefaultLease_HasNoReaderAndDisposesQuietly()
    {
        TableCacheLease lease = default;
        Assert.Throws<InvalidOperationException>(() => lease.Reader);
        lease.Dispose();
    }

    [Fact]
    public void CapacityBound_EvictsLeastRecentlyBorrowedAndClosesIt()
    {
        var fileSystem = new CountingFileSystem(NewFileSystemWithTables(1, 2, 3));
        using TableCache cache = NewCache(fileSystem, 2);

        cache.Borrow(1).Dispose();
        cache.Borrow(2).Dispose();
        cache.Borrow(1).Dispose();
        cache.Borrow(3).Dispose();

        Assert.Equal(2, cache.EntryCount);
        Assert.Equal(3, fileSystem.Opened);
        Assert.Equal(1, fileSystem.Closed);

        // File 1 and 3 remain mapped, file 2 was the least recently borrowed.
        cache.Borrow(1).Dispose();
        cache.Borrow(3).Dispose();
        Assert.Equal(3, fileSystem.Opened);
        cache.Borrow(2).Dispose();
        Assert.Equal(4, fileSystem.Opened);
        Assert.Equal(2, fileSystem.Closed);
    }

    [Fact]
    public void LeaseKeepsAnEvictedReaderOpenUntilReleased()
    {
        var fileSystem = new CountingFileSystem(NewFileSystemWithTables(1, 2));
        using TableCache cache = NewCache(fileSystem, 1);

        TableCacheLease lease = cache.Borrow(1);
        cache.Borrow(2).Dispose();

        Assert.Equal(1, cache.EntryCount);
        Assert.Equal(0, fileSystem.Closed);
        AssertLookup(lease.Reader, 1);
        lease.Dispose();
        Assert.Equal(1, fileSystem.Closed);
    }

    [Fact]
    public void Evict_ClosesOnLastRelease()
    {
        var fileSystem = new CountingFileSystem(NewFileSystemWithTables(1));
        using TableCache cache = NewCache(fileSystem, 4);

        TableCacheLease first = cache.Borrow(1);
        TableCacheLease second = cache.Borrow(1);
        cache.Evict(1);
        Assert.Equal(0, cache.EntryCount);
        Assert.Equal(0, cache.MetadataBytes);
        first.Dispose();
        Assert.Equal(0, fileSystem.Closed);
        second.Dispose();
        Assert.Equal(1, fileSystem.Closed);

        cache.Evict(1);
        cache.Evict(99);
        cache.Borrow(1).Dispose();
        Assert.Equal(2, fileSystem.Opened);
        cache.Evict(1);
        Assert.Equal(2, fileSystem.Closed);
    }

    [Fact]
    public void Evict_ErasesTheBlockCacheOfThatFile()
    {
        var fileSystem = new CountingFileSystem(NewFileSystemWithTables(1));
        using var blockCache = new BlockCache(1 << 20, 2);
        using TableCache cache = NewCache(fileSystem, 4, blockCache);
        var block = BlockBuffer.Rent(10);
        Assert.True(blockCache.TryInsert(1, 0, block));
        var other = BlockBuffer.Rent(10);
        Assert.True(blockCache.TryInsert(2, 0, other));

        cache.Evict(1);

        Assert.False(blockCache.TryGet(1, 0, out _));
        Assert.True(blockCache.TryGet(2, 0, out BlockBuffer? pin));
        pin.Release();
    }

    [Fact]
    public void ZeroCapacity_RetainsNothingAndClosesOnRelease()
    {
        var fileSystem = new CountingFileSystem(NewFileSystemWithTables(1));
        using TableCache cache = NewCache(fileSystem, 0);

        TableCacheLease lease = cache.Borrow(1);
        Assert.Equal(0, cache.EntryCount);
        Assert.Equal(0, fileSystem.Closed);
        lease.Dispose();
        Assert.Equal(1, fileSystem.Closed);
    }

    [Fact]
    public void OpenFailure_IsNotCachedAndPropagates()
    {
        var fileSystem = new CountingFileSystem(NewFileSystemWithTables(1));
        using TableCache cache = NewCache(fileSystem, 4);

        Assert.ThrowsAny<IOException>(() => cache.Borrow(7));
        Assert.Equal(0, cache.EntryCount);

        // A file that is not a table closes its handle and is not cached.
        using (IRandomAccessFile junk = fileSystem.CreateFile(Path.Combine(Directory, DatabaseFileNames.Table(8))))
        {
            junk.Write(new byte[100], 0);
        }

        Assert.Throws<StratumCorruptionException>(() => cache.Borrow(8));
        Assert.Equal(0, cache.EntryCount);
        fileSystem.AssertDisposals(stillOpen: 0);

        WriteTable((InMemoryFileSystem)fileSystem.Inner, 7);
        cache.Borrow(7).Dispose();
        Assert.Equal(1, cache.EntryCount);
    }

    [Fact]
    public void Dispose_UnmapsAllAndLeavesLeasesUsable()
    {
        var fileSystem = new CountingFileSystem(NewFileSystemWithTables(1, 2));
        TableCache cache = NewCache(fileSystem, 4);
        TableCacheLease leased = cache.Borrow(1);
        cache.Borrow(2).Dispose();

        cache.Dispose();
        cache.Dispose();

        Assert.Equal(0, cache.EntryCount);
        Assert.Equal(1, fileSystem.Closed);
        AssertLookup(leased.Reader, 1);
        Assert.Throws<ObjectDisposedException>(() => cache.Borrow(1));
        leased.Dispose();
        Assert.Equal(2, fileSystem.Closed);
    }

    [Fact]
    public void ConcurrentBorrowsOfOneFile_ShareOneReader()
    {
        var fileSystem = new CountingFileSystem(NewFileSystemWithTables(1));
        using TableCache cache = NewCache(fileSystem, 4);
        const int ThreadCount = 8;
        var leases = new TableCacheLease[ThreadCount];
        using var start = new Barrier(ThreadCount);
        var threads = new Thread[ThreadCount];
        for (int index = 0; index < ThreadCount; index++)
        {
            int slot = index;
            threads[index] = new Thread(() =>
            {
                start.SignalAndWait();
                leases[slot] = cache.Borrow(1);
            });
            threads[index].Start();
        }

        foreach (Thread thread in threads)
        {
            Assert.True(thread.Join(TimeSpan.FromSeconds(30)));
        }

        foreach (TableCacheLease lease in leases)
        {
            Assert.Same(leases[0].Reader, lease.Reader);
        }

        Assert.Equal(1, cache.EntryCount);
        // Redundant opens are allowed but every loser must have been closed again.
        fileSystem.AssertDisposals(stillOpen: 1);
        foreach (TableCacheLease lease in leases)
        {
            lease.Dispose();
        }

        fileSystem.AssertDisposals(stillOpen: 1);
    }

    [Fact]
    public void ConcurrentBorrowEvictStress_ClosesEveryReaderExactlyOnce()
    {
        var fileSystem = new CountingFileSystem(NewFileSystemWithTables(1, 2, 3, 4, 5, 6));
        TableCache cache = NewCache(fileSystem, 2);
        const int ThreadCount = 6;
        using var start = new Barrier(ThreadCount);
        Exception? failure = null;
        var threads = new Thread[ThreadCount];
        for (int index = 0; index < ThreadCount; index++)
        {
            int seed = 50 + index;
            threads[index] = new Thread(() =>
            {
                try
                {
                    var random = new Random(seed);
                    start.SignalAndWait();
                    for (int step = 0; step < 400; step++)
                    {
                        ulong number = (ulong)random.Next(1, 7);
                        if (random.Next(5) == 0)
                        {
                            cache.Evict(number);
                            continue;
                        }

                        using TableCacheLease lease = cache.Borrow(number);
                        AssertLookup(lease.Reader, (long)number);
                    }
                }
                catch (Exception exception)
                {
                    Interlocked.CompareExchange(ref failure, exception, null);
                    start.RemoveParticipant();
                }
            });
            threads[index].Start();
        }

        foreach (Thread thread in threads)
        {
            Assert.True(thread.Join(TimeSpan.FromSeconds(60)));
        }

        Assert.Null(failure);
        Assert.True(cache.EntryCount <= 2);
        cache.Dispose();
        fileSystem.AssertDisposals(stillOpen: 0);
    }

    private sealed class CountingFileSystem(IFileSystem inner) : IFileSystem
    {
        private int _opened;
        private int _closed;
        private readonly List<CountedFile> _handles = [];

        public IFileSystem Inner => inner;

        public int Opened => Volatile.Read(ref _opened);

        public int Closed => Volatile.Read(ref _closed);

        /// <summary>Asserts that no handle was disposed twice and exactly <paramref name="stillOpen"/> are undisposed.</summary>
        public void AssertDisposals(int stillOpen)
        {
            lock (_handles)
            {
                Assert.Equal(Opened, _handles.Count);
                Assert.All(_handles, handle => Assert.InRange(handle.Disposals, 0, 1));
                Assert.Equal(stillOpen, _handles.Count(handle => handle.Disposals == 0));
            }
        }

        public void CreateDirectory(string path) => inner.CreateDirectory(path);

        public bool FileExists(string path) => inner.FileExists(path);

        public IRandomAccessFile CreateFile(string path) => inner.CreateFile(path);

        public IRandomAccessFile OpenFile(string path, bool writable = false, bool inspection = false)
        {
            IRandomAccessFile file = inner.OpenFile(path, writable, inspection);
            Interlocked.Increment(ref _opened);
            var counted = new CountedFile(file, () => Interlocked.Increment(ref _closed));
            lock (_handles)
            {
                _handles.Add(counted);
            }

            return counted;
        }

        public void RenameFile(string source, string destination, bool replace = false) =>
            inner.RenameFile(source, destination, replace);

        public void DeleteFile(string path) => inner.DeleteFile(path);

        public string[] ListFiles(string directory) => inner.ListFiles(directory);

        public void SyncDirectory(string directory) => inner.SyncDirectory(directory);

        public IDisposable AcquireLock(string directory, bool readOnly = false) => inner.AcquireLock(directory, readOnly);
    }

    private sealed class CountedFile(IRandomAccessFile inner, Action onClose) : IRandomAccessFile
    {
        private int _disposals;

        public int Disposals => Volatile.Read(ref _disposals);

        public long Length => inner.Length;

        public int Read(Span<byte> destination, long offset) => inner.Read(destination, offset);

        public void Write(ReadOnlySpan<byte> source, long offset) => inner.Write(source, offset);

        public void SetLength(long length) => inner.SetLength(length);

        public void FlushToDisk() => inner.FlushToDisk();

        public void Dispose()
        {
            Interlocked.Increment(ref _disposals);
            onClose();
            inner.Dispose();
        }
    }
}
