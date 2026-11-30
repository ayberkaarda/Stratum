namespace Stratum;

/// <summary>
/// Options for standalone file inspection.
/// </summary>
/// <remarks>
/// The comparer must have the identity recorded in the inspected file. The prefix extractor is optional; when it is
/// supplied and the file records a different non-empty extractor identity, opening fails with
/// <see cref="StratumErrorCode.IdentityMismatch"/>.
/// </remarks>
public sealed record InspectionOptions
{
    /// <summary>Gets the user key comparer. The default is <see cref="BytewiseKeyComparer.Instance"/>.</summary>
    public IKeyComparer Comparer { get; init; } = BytewiseKeyComparer.Instance;

    /// <summary>Gets the prefix extractor, or <see langword="null"/> when prefix filters are not probed.</summary>
    public IPrefixExtractor? PrefixExtractor { get; init; }
}
