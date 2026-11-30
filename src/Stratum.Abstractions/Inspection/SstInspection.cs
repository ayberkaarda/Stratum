namespace Stratum;

/// <summary>
/// A read-only view of one table file.
/// </summary>
/// <remarks>
/// <para>
/// Instances are created only by the engine. The file is opened read-only with a handle that shares read, write and
/// delete access, its length is captured at open, and it is never written, truncated or flushed. The footer,
/// metaindex, properties and index are decoded at open; damage there is a <see cref="StratumCorruptionException"/>.
/// Damage in other blocks is reported through <see cref="Blocks"/>, <see cref="ReadBlockAsync"/> and
/// <see cref="VerifyAsync"/>.
/// </para>
/// <para>
/// Descriptions are immutable and can be read concurrently. After <see cref="DisposeAsync"/> every member throws
/// <see cref="ObjectDisposedException"/>.
/// </para>
/// </remarks>
public abstract class SstInspection : IAsyncDisposable
{
    /// <summary>Initializes a new instance. Only the engine derives from this type.</summary>
    private protected SstInspection()
    {
    }

    /// <summary>Gets the decoded footer.</summary>
    /// <exception cref="ObjectDisposedException">The inspection has been disposed.</exception>
    public abstract SstFooter Footer { get; }

    /// <summary>Gets the decoded properties.</summary>
    /// <exception cref="ObjectDisposedException">The inspection has been disposed.</exception>
    public abstract SstProperties Properties { get; }

    /// <summary>Gets the index entries in key order.</summary>
    /// <exception cref="ObjectDisposedException">The inspection has been disposed.</exception>
    public abstract IReadOnlyList<IndexEntry> Index { get; }

    /// <summary>Gets every recognized block in file order, with its trailer checked.</summary>
    /// <exception cref="ObjectDisposedException">The inspection has been disposed.</exception>
    public abstract IReadOnlyList<BlockDescription> Blocks { get; }

    /// <summary>Gets the description of the bloom filters.</summary>
    /// <exception cref="ObjectDisposedException">The inspection has been disposed.</exception>
    public abstract BloomDescription Bloom { get; }

    /// <summary>
    /// Enumerates the entries of one data, index, metaindex or properties block. Only one block is held in memory and
    /// it is released when the enumeration ends or is disposed.
    /// </summary>
    /// <param name="block">A handle listed in <see cref="Blocks"/>.</param>
    /// <param name="ct">A token observed between entries.</param>
    /// <returns>The entries as owned copies.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="block"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="block"/> is not listed in <see cref="Blocks"/> or is a
    /// filter block.</exception>
    /// <exception cref="ObjectDisposedException">The inspection has been disposed.</exception>
    /// <remarks>A damaged block surfaces as a <see cref="StratumCorruptionException"/> during enumeration.</remarks>
    public abstract IAsyncEnumerable<InspectedEntry> ReadBlockAsync(BlockHandle block, CancellationToken ct = default);

    /// <summary>
    /// Checks every block, the key order, the index separators, the properties and the filters, continuing past
    /// damaged data blocks.
    /// </summary>
    /// <param name="ct">A token observed between blocks; cancellation yields an incomplete report.</param>
    /// <returns>The verification report.</returns>
    /// <exception cref="ObjectDisposedException">The inspection has been disposed.</exception>
    public abstract ValueTask<VerifyReport> VerifyAsync(CancellationToken ct = default);

    /// <summary>Closes the file. Calling it more than once has no effect.</summary>
    /// <returns>A task that completes when the file is closed.</returns>
    public abstract ValueTask DisposeAsync();
}
