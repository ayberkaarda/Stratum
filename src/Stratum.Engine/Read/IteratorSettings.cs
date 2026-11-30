using Stratum.Engine.Version;

namespace Stratum.Engine.Read;

/// <summary>Owned iterator bounds and prefix policy.</summary>
internal sealed record IteratorSettings(byte[]? LowerBound, byte[]? UpperBound, IPrefixExtractor? PrefixExtractor,
    byte[]? Prefix, bool FillCache)
{
    internal bool Overlaps(FileMetadata file, IKeyComparer comparer) =>
        (LowerBound is null || comparer.Compare(file.LargestUserKey, LowerBound) >= 0)
        && (UpperBound is null || comparer.Compare(file.SmallestUserKey, UpperBound) < 0)
        && (LowerBound is null || UpperBound is null || comparer.Compare(LowerBound, UpperBound) < 0);

    public static IteratorSettings Create(ReadOptions? options, StratumOptions databaseOptions)
    {
        byte[]? lower = options?.LowerBound?.ToArray();
        byte[]? upper = options?.UpperBound?.ToArray();
        byte[]? prefix = options?.Prefix?.ToArray();
        IPrefixExtractor? extractor = null;
        if (prefix is not null)
        {
            extractor = databaseOptions.PrefixExtractor
                ?? throw new ArgumentException("Prefix mode requires a configured prefix extractor.", nameof(options));
            PrefixBounds bounds = extractor.GetBounds(prefix);
            if (lower is null || databaseOptions.Comparer.Compare(bounds.LowerInclusive.Span, lower) > 0)
            {
                lower = bounds.LowerInclusive.ToArray();
            }

            if (bounds.UpperExclusive is { } end && (upper is null || databaseOptions.Comparer.Compare(end.Span, upper) < 0))
            {
                upper = end.ToArray();
            }
        }

        return new IteratorSettings(lower, upper, extractor, prefix, options?.FillCache ?? true);
    }
}
