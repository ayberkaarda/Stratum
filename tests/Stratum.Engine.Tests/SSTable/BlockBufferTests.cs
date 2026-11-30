using Stratum.Engine.SSTable;

namespace Stratum.Engine.Tests.SSTable;

public sealed class BlockBufferTests
{
    [Fact]
    public void Rent_GivesExclusiveWritableBufferOfRequestedLength()
    {
        var buffer = BlockBuffer.Rent(10);
        Assert.Equal(10, buffer.Length);
        Assert.Equal(1, buffer.ReferenceCount);

        Span<byte> writable = buffer.GetWritableSpan();
        Assert.Equal(10, writable.Length);
        for (int index = 0; index < writable.Length; index++)
        {
            writable[index] = (byte)index;
        }

        Assert.Equal(new byte[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9 }, buffer.Span.ToArray());
        Assert.Equal(buffer.Span.ToArray(), buffer.Memory.ToArray());
        buffer.Release();
    }

    [Fact]
    public void Rent_ZeroLength_IsValid()
    {
        var buffer = BlockBuffer.Rent(0);
        Assert.Equal(0, buffer.Length);
        Assert.True(buffer.Span.IsEmpty);
        Assert.True(buffer.GetWritableSpan().IsEmpty);
        buffer.Release();
        Assert.Throws<ObjectDisposedException>(() => buffer.Span.Length);
    }

    [Fact]
    public void Rent_NegativeLength_Throws() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => BlockBuffer.Rent(-1));

    [Fact]
    public void Shrink_ReducesLengthWhileExclusive()
    {
        var buffer = BlockBuffer.Rent(8);
        "abcdefgh"u8.CopyTo(buffer.GetWritableSpan());
        buffer.Shrink(3);
        Assert.Equal(3, buffer.Length);
        Assert.Equal("abc"u8.ToArray(), buffer.Span.ToArray());
        Assert.Throws<ArgumentOutOfRangeException>(() => buffer.Shrink(4));
        Assert.Throws<ArgumentOutOfRangeException>(() => buffer.Shrink(-1));
        buffer.Shrink(0);
        Assert.Equal(0, buffer.Length);
        buffer.Release();
    }

    [Fact]
    public void SharedBuffer_IsImmutable()
    {
        var buffer = BlockBuffer.Rent(4);
        buffer.AddReference();
        Assert.Equal(2, buffer.ReferenceCount);
        Assert.Throws<InvalidOperationException>(() => buffer.GetWritableSpan());
        Assert.Throws<InvalidOperationException>(() => buffer.Shrink(1));

        buffer.Release();
        Assert.Equal(1, buffer.ReferenceCount);
        Assert.Equal(4, buffer.GetWritableSpan().Length);
        buffer.Release();
    }

    [Fact]
    public void LastRelease_InvalidatesContentsAndPreventsResurrection()
    {
        var buffer = BlockBuffer.Rent(16);
        Assert.True(buffer.TryAddReference());
        buffer.Release();
        Assert.Equal(16, buffer.Span.Length);
        buffer.Release();

        Assert.Equal(0, buffer.ReferenceCount);
        Assert.False(buffer.TryAddReference());
        Assert.Throws<ObjectDisposedException>(buffer.AddReference);
        Assert.Throws<ObjectDisposedException>(() => buffer.Span.Length);
        Assert.Throws<ObjectDisposedException>(() => buffer.Memory.Length);
        Assert.Throws<ObjectDisposedException>(() => buffer.GetWritableSpan().Length);
        Assert.Throws<ObjectDisposedException>(() => buffer.Shrink(0));
        Assert.Throws<InvalidOperationException>(buffer.Release);
        Assert.Equal(0, buffer.ReferenceCount);
    }

    [Fact]
    public void EvictionWhilePinned_KeepsContentsForTheHolder()
    {
        // A cache entry holds the creator reference; a reader pins it, the cache evicts, the reader still reads.
        var cached = BlockBuffer.Rent(5);
        "block"u8.CopyTo(cached.GetWritableSpan());
        Assert.True(cached.TryAddReference());

        cached.Release();
        Assert.Equal("block"u8.ToArray(), cached.Span.ToArray());

        cached.Release();
        Assert.Throws<ObjectDisposedException>(() => cached.Span.Length);
    }

    [Fact]
    public void ConcurrentPinAndRelease_BalancesExactly()
    {
        const int Threads = 8;
        const int Iterations = 20_000;
        var buffer = BlockBuffer.Rent(64);
        using var start = new Barrier(Threads);
        int failures = 0;
        var threads = new Thread[Threads];
        for (int index = 0; index < Threads; index++)
        {
            threads[index] = new Thread(() =>
            {
                start.SignalAndWait();
                for (int iteration = 0; iteration < Iterations; iteration++)
                {
                    if (!buffer.TryAddReference() || buffer.Span.Length != 64)
                    {
                        Interlocked.Increment(ref failures);
                    }

                    buffer.Release();
                }
            });
            threads[index].Start();
        }

        foreach (Thread thread in threads)
        {
            thread.Join();
        }

        Assert.Equal(0, failures);
        Assert.Equal(1, buffer.ReferenceCount);
        buffer.Release();
        Assert.Equal(0, buffer.ReferenceCount);
    }

    [Fact]
    public void ConcurrentFinalReleases_ReturnTheArrayExactlyOnce()
    {
        const int Holders = 8;
        for (int round = 0; round < 200; round++)
        {
            var buffer = BlockBuffer.Rent(32);
            for (int holder = 1; holder < Holders; holder++)
            {
                buffer.AddReference();
            }

            int failures = 0;
            Parallel.For(0, Holders, new ParallelOptions { MaxDegreeOfParallelism = Holders }, _ =>
            {
                try
                {
                    buffer.Release();
                }
                catch (InvalidOperationException)
                {
                    Interlocked.Increment(ref failures);
                }
            });

            Assert.Equal(0, failures);
            Assert.Equal(0, buffer.ReferenceCount);
            Assert.False(buffer.TryAddReference());
        }
    }
}
