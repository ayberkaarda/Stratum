using System.Numerics;

namespace Stratum.Engine.Diagnostics;

/// <summary>A monotonic 64-bit total that many threads add to without sharing one cache line.</summary>
/// <remarks>Each processor adds to its own padded cell; <see cref="Sum"/> adds the cells with acquire loads, so a
/// concurrent read observes every completed addition of the reading thread and a recent total of the others.</remarks>
internal sealed class StripedCounter
{
    private const int CellStride = 8;
    private readonly long[] _cells;
    private readonly int _mask;

    /// <summary>Initializes a new counter with one cell per processor, up to 64.</summary>
    public StripedCounter()
    {
        int stripes = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Clamp(Environment.ProcessorCount, 1, 64));
        _cells = new long[stripes * CellStride];
        _mask = stripes - 1;
    }

    /// <summary>Gets the total.</summary>
    public long Sum
    {
        get
        {
            long sum = 0;
            for (int index = 0; index < _cells.Length; index += CellStride)
            {
                sum += Volatile.Read(ref _cells[index]);
            }

            return sum;
        }
    }

    /// <summary>Adds <paramref name="value"/>.</summary>
    /// <param name="value">The amount.</param>
    public void Add(long value) =>
        Interlocked.Add(ref _cells[(Thread.GetCurrentProcessorId() & _mask) * CellStride], value);
}
