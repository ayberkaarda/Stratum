namespace Stratum.Engine.Diagnostics;

/// <summary>
/// Estimates the logical visible key and value bytes of the database for the space-amplification gauge.
/// </summary>
/// <remarks>
/// The estimate is invalid until a full forward scan completes. Afterwards it is the scanned byte count plus the key
/// and value bytes of puts minus the key bytes of deletes observed since that scan, clamped at zero (the estimate
/// deliberately ignores overwrites). The class is thread-safe.
/// </remarks>
internal sealed class LogicalBytesEstimator
{
    private readonly TimeProvider _timeProvider;
    private readonly Lock _gate = new();
    private bool _scanned;
    private long _baseline;
    private long _delta;
    private DateTimeOffset _estimatedAt;

    /// <summary>Creates an estimator without a baseline.</summary>
    /// <param name="timeProvider">The clock that stamps completed scans.</param>
    /// <exception cref="ArgumentNullException"><paramref name="timeProvider"/> is <see langword="null"/>.</exception>
    public LogicalBytesEstimator(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
    }

    /// <summary>Records an accepted put.</summary>
    /// <param name="keyBytes">The key length.</param>
    /// <param name="valueBytes">The value length.</param>
    public void ObservePut(int keyBytes, int valueBytes)
    {
        lock (_gate)
        {
            _delta += (long)keyBytes + valueBytes;
        }
    }

    /// <summary>Records an accepted delete.</summary>
    /// <param name="keyBytes">The key length.</param>
    public void ObserveDelete(int keyBytes)
    {
        lock (_gate)
        {
            _delta -= keyBytes;
        }
    }

    /// <summary>Sets a new baseline from a complete forward scan and clears the accumulated changes.</summary>
    /// <param name="visibleBytes">The summed key and value bytes of every visible entry.</param>
    public void CompleteScan(long visibleBytes)
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        lock (_gate)
        {
            _scanned = true;
            _baseline = Math.Max(0, visibleBytes);
            _delta = 0;
            _estimatedAt = now;
        }
    }

    /// <summary>Reads the estimate.</summary>
    /// <param name="bytes">The estimated logical bytes, zero when invalid.</param>
    /// <param name="estimatedAt">The time of the last scan, the default value when invalid.</param>
    /// <returns><see langword="true"/> once a scan has completed.</returns>
    public bool TryGetEstimate(out long bytes, out DateTimeOffset estimatedAt)
    {
        lock (_gate)
        {
            if (!_scanned)
            {
                bytes = 0;
                estimatedAt = default;
                return false;
            }

            bytes = Math.Max(0, _baseline + _delta);
            estimatedAt = _estimatedAt;
            return true;
        }
    }
}
