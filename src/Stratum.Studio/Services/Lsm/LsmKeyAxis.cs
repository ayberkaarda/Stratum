using System.Collections.Immutable;
using Stratum.Studio.Services.Encoding;

namespace Stratum.Studio.Services.Lsm;

/// <summary>
/// Maps user keys to positions 0..1 shared by every level. The axis is built from the sorted, distinct
/// file boundary keys. Each key owns a point slot, wide only when files holding that single key sit on
/// it, followed by the gap to the next key, as wide as the bytes the files spanning it hold there (each
/// file spreads its size evenly over the gaps it spans). A floor keeps a small file or a single-key
/// file visible next to large ones; gaps no file spans have no width, so neighbouring files of a level
/// touch. Keys compare bytewise, the order of the Studio's comparer.
/// </summary>
internal sealed class LsmKeyAxis
{
    private const int MaxTicks = 7;
    private const int MaxLabelLength = 14;
    private const double MinTickSpacing = 0.09;

    private readonly ReadOnlyMemory<byte>[] _boundaries;
    private readonly double[] _lower;
    private readonly double[] _upper;
    private readonly int[] _startIndex;
    private readonly int[] _endIndex;

    private LsmKeyAxis(ReadOnlyMemory<byte>[] boundaries, double[] lower, double[] upper, int[] startIndex, int[] endIndex)
    {
        _boundaries = boundaries;
        _lower = lower;
        _upper = upper;
        _startIndex = startIndex;
        _endIndex = endIndex;
    }

    /// <summary>Builds the axis for <paramref name="files"/>; <see cref="Span"/> takes indices into the same list.</summary>
    public static LsmKeyAxis Build(IReadOnlyList<LsmFileSource> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        List<ReadOnlyMemory<byte>> keys = new(files.Count * 2);
        foreach (LsmFileSource file in files)
        {
            keys.Add(file.SmallestKey);
            keys.Add(file.LargestKey);
        }

        keys.Sort(static (a, b) => a.Span.SequenceCompareTo(b.Span));
        List<ReadOnlyMemory<byte>> distinct = new(keys.Count);
        foreach (ReadOnlyMemory<byte> key in keys)
        {
            if (distinct.Count == 0 || !distinct[^1].Span.SequenceEqual(key.Span))
            {
                distinct.Add(key);
            }
        }

        ReadOnlyMemory<byte>[] boundaries = [.. distinct];
        int count = boundaries.Length;
        int[] startIndex = new int[files.Count];
        int[] endIndex = new int[files.Count];

        // Slot 2i is the point slot of key i; slot 2i + 1 is the gap from key i to key i + 1.
        int slots = Math.Max(0, (2 * count) - 1);
        double[] weights = new double[slots];
        double[] delta = new double[Math.Max(1, count)];
        for (int index = 0; index < files.Count; index++)
        {
            int start = IndexOf(boundaries, files[index].SmallestKey.Span);
            int end = IndexOf(boundaries, files[index].LargestKey.Span);
            if (end < start)
            {
                (start, end) = (end, start);
            }

            startIndex[index] = start;
            endIndex[index] = end;
            double bytes = Math.Max(1, files[index].SizeBytes);
            if (end > start)
            {
                double density = bytes / (end - start);
                delta[start] += density;
                delta[end] -= density;
            }
            else
            {
                weights[2 * start] += bytes;
            }
        }

        double running = 0;
        for (int gap = 0; gap < count - 1; gap++)
        {
            running += delta[gap];
            weights[(2 * gap) + 1] = running > 1e-9 ? running : 0;
        }

        double covered = 0;
        int coveredCount = 0;
        foreach (double weight in weights)
        {
            if (weight > 0)
            {
                covered += weight;
                coveredCount++;
            }
        }

        // A floor keeps small files visible next to large ones; empty slots stay empty.
        double floor = coveredCount == 0 ? 0 : covered / coveredCount * 0.25;
        double sum = 0;
        for (int slot = 0; slot < slots; slot++)
        {
            if (weights[slot] > 0)
            {
                weights[slot] = Math.Max(weights[slot], floor);
            }

            sum += weights[slot];
        }

        double[] lower = new double[count];
        double[] upper = new double[count];
        double cumulative = 0;
        for (int key = 0; key < count; key++)
        {
            lower[key] = sum <= 0 ? (count <= 1 ? 0 : key / (double)(count - 1)) : cumulative / sum;
            cumulative += weights[2 * key];
            upper[key] = sum <= 0 ? lower[key] : cumulative / sum;
            if (key < count - 1)
            {
                cumulative += weights[(2 * key) + 1];
            }
        }

        return new LsmKeyAxis(boundaries, lower, upper, startIndex, endIndex);
    }

    /// <summary>Returns the axis span of the file at <paramref name="fileIndex"/> of the list the axis was built from.</summary>
    public (double Start, double End) Span(int fileIndex)
    {
        if (_boundaries.Length <= 1)
        {
            return (0, 1);
        }

        return (_lower[_startIndex[fileIndex]], _upper[_endIndex[fileIndex]]);
    }

    /// <summary>
    /// Picks up to seven boundaries near evenly spaced positions and labels each with the shortest prefix
    /// that tells it apart from the previous label, at most 14 characters.
    /// </summary>
    public ImmutableArray<LsmAxisTick> Ticks()
    {
        ImmutableArray<LsmAxisTick>.Builder ticks = ImmutableArray.CreateBuilder<LsmAxisTick>(MaxTicks);
        if (_boundaries.Length < 2)
        {
            return ticks.ToImmutable();
        }

        string previous = string.Empty;
        double lastPosition = double.NegativeInfinity;
        int lastIndex = -1;
        for (int step = 0; step < MaxTicks - 1; step++)
        {
            double wanted = step / (double)(MaxTicks - 1);
            int index = NearestBoundary(wanted);
            if (index <= lastIndex || _lower[index] - lastPosition < MinTickSpacing || _lower[index] > 0.94)
            {
                continue;
            }

            string text = ByteText.Format(_boundaries[index].Span, ByteEncoding.Utf8);
            string label = Shorten(text, previous);
            ticks.Add(new LsmAxisTick(_lower[index], label));
            previous = text;
            lastPosition = _lower[index];
            lastIndex = index;
        }

        return ticks.ToImmutable();
    }

    private int NearestBoundary(double position)
    {
        int low = 0;
        int high = _lower.Length - 1;
        while (low < high)
        {
            int middle = (low + high) >>> 1;
            if (_lower[middle] < position)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        if (low > 0 && position - _lower[low - 1] < _lower[low] - position)
        {
            low--;
        }

        return low;
    }

    /// <summary>
    /// Returns the shortest prefix of <paramref name="text"/> that ends at a natural break (after <c>/</c>,
    /// before <c>-</c>, <c>:</c>, <c>.</c>, <c>_</c> or a <c>T</c> after a digit) and is not also a prefix
    /// of <paramref name="previous"/>, so each label names where something new begins.
    /// </summary>
    internal static string Shorten(string text, string previous)
    {
        for (int end = 1; end <= text.Length && end <= MaxLabelLength; end++)
        {
            bool boundary = end == text.Length
                || text[end - 1] == '/'
                || text[end] is '-' or ':' or '.' or '_'
                || (text[end] == 'T' && char.IsAsciiDigit(text[end - 1]));
            if (boundary && !previous.AsSpan().StartsWith(text.AsSpan(0, end), StringComparison.Ordinal))
            {
                return text[..end];
            }
        }

        return text.Length <= MaxLabelLength ? text : text[..MaxLabelLength];
    }

    private static int IndexOf(ReadOnlyMemory<byte>[] boundaries, ReadOnlySpan<byte> key)
    {
        int index = LowerBound(boundaries, key);
        return Math.Min(index, boundaries.Length - 1);
    }

    private static int LowerBound(ReadOnlyMemory<byte>[] boundaries, ReadOnlySpan<byte> key)
    {
        int low = 0;
        int high = boundaries.Length;
        while (low < high)
        {
            int middle = (low + high) >>> 1;
            if (boundaries[middle].Span.SequenceCompareTo(key) < 0)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return low;
    }
}
