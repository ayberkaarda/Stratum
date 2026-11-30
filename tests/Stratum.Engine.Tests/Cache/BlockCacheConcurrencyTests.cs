using Stratum.Engine.Cache;
using Stratum.Engine.SSTable;

namespace Stratum.Engine.Tests.Cache;

public sealed class BlockCacheConcurrencyTests
{
    private const int KeyCount = 64;
    private const int ThreadCount = 8;
    private const int OperationsPerThread = 30_000;
    private const int Length = 200;

    [Fact]
    public void ReadersInsertersAndEvictors_NeverSeeReleasedBlocksAndCountsAreExact()
    {
        // The capacity holds about eight of the 64 blocks over four shards, so insertions evict constantly.
        var cache = new BlockCache(8L * (Length + BlockCache.EntryOverheadBytes), 4);
        var buffers = new BlockBuffer[KeyCount];
        for (int index = 0; index < KeyCount; index++)
        {
            buffers[index] = BlockBuffer.Rent(Length);
            buffers[index].GetWritableSpan().Fill((byte)(index + 1));
        }

        using var start = new Barrier(ThreadCount);
        Exception? failure = null;
        var threads = new Thread[ThreadCount];
        for (int thread = 0; thread < ThreadCount; thread++)
        {
            int seed = 1000 + thread;
            int role = thread % 4;
            threads[thread] = new Thread(() =>
            {
                try
                {
                    Run(cache, buffers, start, seed, role);
                }
                catch (Exception exception)
                {
                    Interlocked.CompareExchange(ref failure, exception, null);
                    start.RemoveParticipant();
                }
            })
            {
                IsBackground = true,
            };
            threads[thread].Start();
        }

        foreach (Thread thread in threads)
        {
            Assert.True(thread.Join(TimeSpan.FromSeconds(60)), "A worker did not finish in time.");
        }

        Assert.Null(failure);

        long mappedCount = 0;
        for (int key = 0; key < KeyCount; key++)
        {
            bool mapped = cache.TryGet((ulong)(key % 4), (ulong)key * 4096, out BlockBuffer? pin);
            if (mapped)
            {
                pin!.Release();
                mappedCount++;
            }

            Assert.Equal(mapped ? 2 : 1, buffers[key].ReferenceCount);
        }

        Assert.Equal(mappedCount, cache.EntryCount);
        Assert.Equal(mappedCount * (Length + BlockCache.EntryOverheadBytes), cache.ResidentBytes);
        Assert.True(cache.ResidentBytes <= cache.CapacityBytes);

        cache.Dispose();
        foreach (BlockBuffer buffer in buffers)
        {
            Assert.Equal(1, buffer.ReferenceCount);
            buffer.Release();
            Assert.Equal(0, buffer.ReferenceCount);
        }
    }

    // Role 0 only reads; roles 1 and 2 read and insert; role 3 also erases whole files.
    private static void Run(BlockCache cache, BlockBuffer[] buffers, Barrier start, int seed, int role)
    {
        var random = new Random(seed);
        start.SignalAndWait();
        for (int step = 0; step < OperationsPerThread; step++)
        {
            int key = random.Next(KeyCount);
            ulong file = (ulong)(key % 4);
            ulong offset = (ulong)key * 4096;
            int action = role == 0 ? 0 : random.Next(role == 3 ? 12 : 4);
            if (action <= 1)
            {
                if (cache.TryGet(file, offset, out BlockBuffer? pin))
                {
                    // Keep the pin while other threads evict, then verify the contents.
                    if ((step & 15) == 0)
                    {
                        Thread.Yield();
                    }

                    ReadOnlySpan<byte> span = pin.Span;
                    byte expected = (byte)(key + 1);
                    if (span.Length != Length || span[0] != expected || span[Length - 1] != expected)
                    {
                        throw new InvalidOperationException("Pinned block contents changed.");
                    }

                    pin.Release();
                }
            }
            else if (action == 11)
            {
                cache.EraseFile(file);
            }
            else
            {
                _ = cache.TryInsert(file, offset, buffers[key]);
            }
        }
    }

    [Fact]
    public void EvictionRacingPinAcquisition_WithoutCreatorReference_FreesExactlyOnce()
    {
        // One block per cache. After the creator reference is released only the cache and acquired pins keep a
        // buffer alive, so the evicting insert races the pin acquisition for the last reference.
        const int Rounds = 20_000;
        const int Getters = 3;
        const int Size = 64;
        var cache = new BlockCache(Size + BlockCache.EntryOverheadBytes, 1);
        using var begin = new Barrier(Getters + 1);
        using var end = new Barrier(Getters + 1);
        BlockBuffer? current = null;
        BlockBuffer? next = null;
        Exception? failure = null;

        void Guard(Action action)
        {
            try
            {
                action();
            }
            catch (Exception exception)
            {
                Interlocked.CompareExchange(ref failure, exception, null);
            }
        }

        var threads = new Thread[Getters];
        for (int index = 0; index < Getters; index++)
        {
            threads[index] = new Thread(() =>
            {
                for (int round = 0; round < Rounds; round++)
                {
                    begin.SignalAndWait();
                    Guard(() =>
                    {
                        if (cache.TryGet(1, (ulong)round, out BlockBuffer? pin))
                        {
                            if (pin.Span.Length != Size || pin.Span[0] != (byte)round)
                            {
                                throw new InvalidOperationException("A pinned block was invalid.");
                            }

                            pin.Release();
                        }
                    });
                    end.SignalAndWait();
                }
            })
            {
                IsBackground = true,
            };
            threads[index].Start();
        }

        for (int round = 0; round < Rounds; round++)
        {
            // The mapped block of this round was inserted in the previous round, creator reference already gone.
            if (round == 0)
            {
                current = Create(round);
                Assert.True(cache.TryInsert(1, 0, current));
                current.Release();
            }

            next = Create(round + 1);
            BlockBuffer evicted = current!;
            begin.SignalAndWait(TestContext.Current.CancellationToken);
            Guard(() => Assert.True(cache.TryInsert(1, (ulong)(round + 1), next)));
            end.SignalAndWait(TestContext.Current.CancellationToken);

            next.Release();
            Assert.Equal(0, evicted.ReferenceCount);
            current = next;
        }

        foreach (Thread thread in threads)
        {
            Assert.True(thread.Join(TimeSpan.FromSeconds(60)));
        }

        Assert.Null(failure);
        Assert.Equal(1, current!.ReferenceCount);
        cache.Dispose();
        Assert.Equal(0, current.ReferenceCount);

        static BlockBuffer Create(int round)
        {
            var buffer = BlockBuffer.Rent(Size);
            buffer.GetWritableSpan().Fill((byte)round);
            return buffer;
        }
    }
}
