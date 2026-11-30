namespace Stratum;

/// <summary>
/// Per-read options for point lookups and iterators.
/// </summary>
/// <remarks>
/// Bounds and prefix apply to iterators only; a point lookup rejects them instead of ignoring them.
/// Memory supplied here is copied when the read is created. Checksums cannot be disabled through read options.
/// </remarks>
public sealed record ReadOptions
{
    /// <summary>Gets the retained sequence to read, or null for the current published sequence.</summary>
    public Snapshot? Snapshot { get; init; }

    /// <summary>Gets the inclusive lower bound of an iterator, or <see langword="null"/> for no lower bound.</summary>
    public ReadOnlyMemory<byte>? LowerBound { get; init; }

    /// <summary>Gets the exclusive upper bound of an iterator, or <see langword="null"/> for no upper bound.</summary>
    public ReadOnlyMemory<byte>? UpperBound { get; init; }

    /// <summary>Gets the prefix that restricts an iterator to matching keys, or <see langword="null"/> for no prefix mode.</summary>
    public ReadOnlyMemory<byte>? Prefix { get; init; }

    /// <summary>Gets a value indicating whether blocks read by this operation are inserted into the block cache.</summary>
    public bool FillCache { get; init; } = true;
}
