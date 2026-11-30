namespace Stratum;

/// <summary>
/// Per-write options.
/// </summary>
public sealed record WriteOptions
{
    /// <summary>
    /// Gets the durability mode for this write, or <see langword="null"/> to use <see cref="StratumOptions.SyncMode"/>.
    /// </summary>
    public SyncMode? SyncMode { get; init; }
}
