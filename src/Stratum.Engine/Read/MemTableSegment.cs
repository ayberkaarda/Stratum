using Stratum.Engine.MemTable;

namespace Stratum.Engine.Read;

/// <summary>A MemTable together with the one WAL segment that owns its records (ARCHITECTURE.md 4).</summary>
/// <remarks>Immutable and thread-safe; the table itself follows the single-writer rules of
/// <see cref="SkipListMemTable"/>.</remarks>
internal sealed class MemTableSegment
{
    /// <summary>Initializes a new instance.</summary>
    /// <param name="table">The MemTable.</param>
    /// <param name="walNumber">The file number of the WAL segment that holds the table's records.</param>
    /// <exception cref="ArgumentNullException"><paramref name="table"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="walNumber"/> is 0 or above 2^63 - 1.</exception>
    public MemTableSegment(SkipListMemTable table, ulong walNumber)
    {
        ArgumentNullException.ThrowIfNull(table);
        if (walNumber is 0 or > long.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(walNumber), walNumber, "A file number must be 1 to 2^63 - 1.");
        }

        Table = table;
        WalNumber = walNumber;
    }

    /// <summary>Gets the MemTable.</summary>
    public SkipListMemTable Table { get; }

    /// <summary>Gets the WAL segment number.</summary>
    public ulong WalNumber { get; }
}
