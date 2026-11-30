using System.Diagnostics;
using Stratum.Engine.IO;

namespace Stratum.Engine.IntegrationTests.Stress;

public sealed class FlushStallTests
{
    [Theory(Timeout = 45000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Concurrent_flush_barriers_complete_after_the_stall_is_released(bool levelZero)
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        using var storage = new TableGateFileSystem(levelZero);
        StratumOptions options = IntegrationSupport.SmallOptions() with
        {
            MemTableBytes = 4096,
            MaxImmutableMemTables = 1,
            L0CompactionTrigger = 1,
            L0SlowdownTrigger = 2,
            L0StopTrigger = 3,
        };
        StratumDb database = await StratumDb.OpenAsync(IntegrationSupport.MemoryPath("flush-stall-" + levelZero),
            options, storage, ct: token);
        Task? stalled = null;
        Task[] barriers = [];
        try
        {
            storage.Close();
            if (levelZero)
            {
                await database.PutAsync(new byte[] { 1 }, new byte[] { 0 }, ct: token);
                await database.FlushAsync(token);
                await WaitUntilAsync(() => database.GetStats().L0FileCount == 0);
                for (int round = 1; round <= 3; round++)
                {
                    await database.PutAsync(new byte[] { 1 }, new byte[] { (byte)round }, ct: token);
                    await database.FlushAsync(token);
                }
            }
            else
            {
                await database.PutAsync(new byte[] { 1 }, new byte[5000], ct: token);
            }

            await storage.Blocked.WaitAsync(TimeSpan.FromSeconds(10), token);
            stalled = database.PutAsync(new byte[] { 2 }, new byte[] { 42 }, ct: token).AsTask();
            await WaitUntilAsync(() => database.GetStats().CurrentStall == StallState.Stopped);
            using Snapshot snapshot = database.AcquireSnapshot();
            byte[] retained = levelZero ? [3] : new byte[5000];
            barriers = Enumerable.Range(0, 12).Select(_ => database.FlushAsync(token).AsTask()).ToArray();
            if (levelZero)
            {
                await Task.WhenAll(barriers).WaitAsync(TimeSpan.FromSeconds(10), token);
                Assert.False(stalled.IsCompleted, "The L0 stop must still hold user writes while flush controls complete.");
            }
            else
            {
                Assert.False(stalled.IsCompleted, "The immutable limit must hold user writes until a flush frees its slot.");
                Assert.All(barriers, barrier => Assert.False(barrier.IsCompleted));
                Assert.Equal(1, database.GetStats().ImmutableCount);
            }

            storage.Open();
            await Task.WhenAll(barriers.Append(stalled)).WaitAsync(TimeSpan.FromSeconds(10), token);
            await database.CompactRangeAsync(null, null, token);
            await database.PutAsync(new byte[] { 3 }, new byte[] { 7 }, ct: token);
            Assert.Equal(new byte[] { 42 }, IntegrationSupport.Get(database, [2]));
            Assert.Equal(retained, IntegrationSupport.Get(database, [1], new ReadOptions { Snapshot = snapshot }));
            Assert.Equal(StallState.Normal, database.GetStats().CurrentStall);
            Assert.Equal(0, database.GetStats().ImmutableCount);
            Assert.False(database.GetStats().IsFaulted);
        }
        finally
        {
            storage.Open();
            if (stalled is not null) { await Task.WhenAll(barriers.Append(stalled)).WaitAsync(TimeSpan.FromSeconds(10), token); }
            await database.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10), token);
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var elapsed = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(10), "The expected stall transition did not complete.");
            await Task.Delay(1, TestContext.Current.CancellationToken);
        }
    }
}

internal sealed class TableGateFileSystem(bool gateReads) : IFileSystem, IDisposable
{
    private readonly InMemoryFileSystem _inner = new();
    private readonly ManualResetEventSlim _gate = new(true);
    private readonly TaskCompletionSource _blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal Task Blocked => _blocked.Task;
    internal void Close() => _gate.Reset();
    internal void Open() => _gate.Set();
    public void CreateDirectory(string path) => _inner.CreateDirectory(path);
    public bool FileExists(string path) => _inner.FileExists(path);
    public IRandomAccessFile CreateFile(string path) => new GatedFile(this, path, _inner.CreateFile(path));
    public IRandomAccessFile OpenFile(string path, bool writable = false, bool inspection = false) =>
        new GatedFile(this, path, _inner.OpenFile(path, writable, inspection));
    public void RenameFile(string source, string destination, bool replace = false) => _inner.RenameFile(source, destination, replace);
    public void DeleteFile(string path) => _inner.DeleteFile(path);
    public string[] ListFiles(string directory) => _inner.ListFiles(directory);
    public void SyncDirectory(string directory) => _inner.SyncDirectory(directory);
    public IDisposable AcquireLock(string directory, bool readOnly = false) => _inner.AcquireLock(directory, readOnly);
    public void Dispose() => _gate.Dispose();

    private void Pass(string path, bool read)
    {
        if (read == gateReads && path.EndsWith(".sst", StringComparison.Ordinal) && !_gate.IsSet)
        {
            _blocked.TrySetResult();
            Assert.True(_gate.Wait(TimeSpan.FromSeconds(15)), "Table operation gate was not released.");
        }
    }

    private sealed class GatedFile(TableGateFileSystem owner, string path, IRandomAccessFile file) : IRandomAccessFile
    {
        public long Length => file.Length;
        public int Read(Span<byte> destination, long offset)
        {
            owner.Pass(path, true);
            return file.Read(destination, offset);
        }

        public void Write(ReadOnlySpan<byte> source, long offset)
        {
            owner.Pass(path, false);
            file.Write(source, offset);
        }

        public void SetLength(long length) => file.SetLength(length);
        public void FlushToDisk() => file.FlushToDisk();
        public void Dispose() => file.Dispose();
    }
}
