using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Stratum.Engine.Diagnostics;

/// <summary>The kind of bloom filter consulted by a read.</summary>
internal enum BloomFilterKind
{
    /// <summary>The whole-key filter.</summary>
    Key,

    /// <summary>The prefix filter.</summary>
    Prefix,
}

/// <summary>
/// The <c>Stratum.Engine</c> meter of one database instance with every instrument of ARCHITECTURE.md 13.
/// </summary>
/// <remarks>
/// <para>
/// Every measurement carries the tag <see cref="DatabaseTagName"/> with the configured label; bloom instruments also
/// carry <see cref="FilterTagName"/> (<c>key</c> or <c>prefix</c>) and stall transitions <see cref="ReasonTagName"/>.
/// Histograms record individual observations, counters are monotonic totals recorded by the producer, and gauges
/// read <see cref="IEngineMetricsSource"/> or the totals kept here. Ratios are zero when their denominator is zero.
/// </para>
/// <para>
/// <c>stratum.cache.requests</c> and <c>stratum.cache.hits</c> are observable counters over the block cache's own
/// totals, because the cache counts lookups internally; every other counter is a <see cref="Counter{T}"/>.
/// All recording members are thread-safe, lock-free and allocation-free; the totals use striped cells so concurrent
/// readers do not contend.
/// </para>
/// </remarks>
internal sealed class EngineMetrics : IDisposable
{
    /// <summary>The meter name.</summary>
    public const string MeterName = "Stratum.Engine";

    /// <summary>The meter version.</summary>
    public const string MeterVersion = "1.0.0";

    /// <summary>The tag that carries the database label.</summary>
    public const string DatabaseTagName = "stratum.database";

    /// <summary>The tag that carries the bloom filter kind.</summary>
    public const string FilterTagName = "stratum.filter";

    /// <summary>The tag that carries the stall reason.</summary>
    public const string ReasonTagName = "stratum.reason";

    private readonly IEngineMetricsSource _source;
    private readonly KeyValuePair<string, object?> _database;
    private readonly KeyValuePair<string, object?> _keyFilter = new(FilterTagName, "key");
    private readonly KeyValuePair<string, object?> _prefixFilter = new(FilterTagName, "prefix");
    private readonly List<(string Name, string Unit, Func<double> Read)> _samples = [];

    private readonly Histogram<double> _writeLatency;
    private readonly Histogram<double> _readLatency;
    private readonly Histogram<double> _iteratorMoveLatency;
    private readonly Counter<long> _writeOperations;
    private readonly Counter<long> _readOperations;
    private readonly Counter<long> _iteratorEntries;
    private readonly Counter<long> _writeUserBytes;
    private readonly Counter<long> _walBytes;
    private readonly Counter<long> _flushBytes;
    private readonly Counter<long> _compactionReadBytes;
    private readonly Counter<long> _compactionWriteBytes;
    private readonly Counter<long> _bloomChecks;
    private readonly Counter<long> _bloomUseful;
    private readonly Counter<double> _stallDuration;
    private readonly Counter<long> _stallTransitions;
    private readonly Counter<long> _eventsDropped;
    private readonly Counter<long> _backgroundErrors;

    private readonly StripedCounter _writeOperationsTotal = new();
    private readonly StripedCounter _readOperationsTotal = new();
    private readonly StripedCounter _iteratorEntriesTotal = new();
    private readonly StripedCounter _writeUserBytesTotal = new();
    private readonly StripedCounter _walBytesTotal = new();
    private readonly StripedCounter _flushBytesTotal = new();
    private readonly StripedCounter _compactionReadBytesTotal = new();
    private readonly StripedCounter _compactionWriteBytesTotal = new();
    private readonly StripedCounter _bloomChecksTotal = new();
    private readonly StripedCounter _bloomUsefulTotal = new();
    private readonly StripedCounter _dataBlockProbesTotal = new();
    private readonly StripedCounter _stallTransitionsTotal = new();
    private readonly StripedCounter _eventsDroppedTotal = new();
    private readonly StripedCounter _backgroundErrorsTotal = new();
    private double _stallDurationTotal;
    private long _observerFailures;
    private string? _lastObserverError;

    /// <summary>Creates the meter and all instruments.</summary>
    /// <param name="databaseLabel">The configured low-cardinality label.</param>
    /// <param name="source">The current-state readings for observable instruments.</param>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    public EngineMetrics(string databaseLabel, IEngineMetricsSource source)
    {
        ArgumentNullException.ThrowIfNull(databaseLabel);
        ArgumentNullException.ThrowIfNull(source);
        _source = source;
        _database = new KeyValuePair<string, object?>(DatabaseTagName, databaseLabel);
        DatabaseLabel = databaseLabel;
        Meter = new Meter(MeterName, MeterVersion);

        _writeLatency = Meter.CreateHistogram<double>("stratum.write.latency", "s",
            "Invocation to completion for accepted write requests, including queue and stalls");
        _readLatency = Meter.CreateHistogram<double>("stratum.read.latency", "s", "Point-read duration");
        _iteratorMoveLatency = Meter.CreateHistogram<double>("stratum.iterator.move.latency", "s",
            "Seek and move duration");
        _writeOperations = CreateCounter("stratum.write.operations", "{operation}",
            "Successfully visible put/delete operations", _writeOperationsTotal);
        _readOperations = CreateCounter("stratum.read.operations", "{operation}",
            "Completed point reads, including misses", _readOperationsTotal);
        _iteratorEntries = CreateCounter("stratum.iterator.entries", "{entry}",
            "Visible entries returned by iterator movement", _iteratorEntriesTotal);
        _writeUserBytes = CreateCounter("stratum.write.user.bytes", "By",
            "Accepted key/value bytes, excluding internal metadata", _writeUserBytesTotal);
        _walBytes = CreateCounter("stratum.wal.bytes", "By",
            "Physical WAL bytes appended, including framing and padding", _walBytesTotal);
        _flushBytes = CreateCounter("stratum.flush.bytes", "By", "Physical table bytes produced by flush", _flushBytesTotal);
        _compactionReadBytes = CreateCounter("stratum.compaction.read.bytes", "By",
            "Physical table bytes read by compaction", _compactionReadBytesTotal);
        _compactionWriteBytes = CreateCounter("stratum.compaction.write.bytes", "By",
            "Physical table bytes produced by compaction", _compactionWriteBytesTotal);

        CreateGauge("stratum.write.amplification", "1",
            "WAL plus flush plus compaction output bytes divided by user bytes since open",
            () => Ratio(_walBytesTotal.Sum + _flushBytesTotal.Sum + _compactionWriteBytesTotal.Sum, _writeUserBytesTotal.Sum));
        CreateGauge("stratum.read.amplification", "1",
            "Data-block probes divided by completed point reads since open, including cached probes",
            () => Ratio(_dataBlockProbesTotal.Sum, _readOperationsTotal.Sum));
        CreateGauge("stratum.space.amplification", "1",
            "Current live SSTable bytes divided by estimated logical visible key/value bytes",
            () => _source.TryGetLogicalBytesEstimate(out long logical) ? Ratio(_source.LiveTableBytes, logical) : 0);

        CreateObservableCounter("stratum.cache.requests", "{request}", "Block-cache lookups", () => _source.CacheRequests);
        CreateObservableCounter("stratum.cache.hits", "{hit}", "Block-cache hits", () => _source.CacheHits);
        CreateGauge("stratum.cache.hit.ratio", "1", "Block-cache hits divided by requests since open",
            () => Ratio(_source.CacheHits, _source.CacheRequests));
        CreateGauge("stratum.cache.resident.bytes", "By", "Mapped block-cache charge", () => _source.CacheResidentBytes);
        CreateGauge("stratum.cache.pinned.bytes", "By", "Unique cached or transient bytes with pins",
            () => _source.CachePinnedBytes);
        CreateGauge("stratum.table.cache.entries", "{entry}", "Mapped open table readers", () => _source.TableCacheEntries);
        CreateGauge("stratum.table.cache.metadata.bytes", "By", "Resident table index/filter metadata",
            () => _source.TableCacheMetadataBytes);

        _bloomChecks = CreateCounter("stratum.bloom.checks", "{check}",
            "Whole-key and prefix filter consultations, tagged by filter kind", _bloomChecksTotal);
        _bloomUseful = CreateCounter("stratum.bloom.useful", "{rejection}",
            "Negative filter results avoiding a file probe", _bloomUsefulTotal);
        CreateGauge("stratum.bloom.useful.ratio", "1", "Useful negatives divided by checks since open",
            () => Ratio(_bloomUsefulTotal.Sum, _bloomChecksTotal.Sum));

        _stallDuration = Meter.CreateCounter<double>("stratum.stall.duration", "s",
            "Wall-clock time with writer slowdown or stop active; states never double-count");
        _samples.Add(("stratum.stall.duration", "s", () => Volatile.Read(ref _stallDurationTotal)));
        _stallTransitions = CreateCounter("stratum.stall.transitions", "{transition}",
            "Stall state changes, tagged by reason", _stallTransitionsTotal);

        CreateGauge("stratum.l0.files", "{file}", "Current installed L0 file count", () => _source.L0FileCount);
        CreateGauge("stratum.compaction.pending.bytes", "By", "Sum of bytes above L1-L5 targets plus L0 bytes at trigger",
            () => _source.CompactionPendingBytes);
        CreateGauge("stratum.memtable.bytes", "By", "Current active plus immutable arena charge", () => _source.MemTableBytes);
        CreateGauge("stratum.memtable.immutable.count", "{table}", "Pending immutable count",
            () => _source.ImmutableMemTableCount);
        CreateGauge("stratum.write.queue.requests", "{request}", "Admitted, not completed requests",
            () => _source.WriteQueueRequests);
        CreateGauge("stratum.write.queue.bytes", "By", "Admission bytes currently reserved", () => _source.WriteQueueBytes);
        CreateGauge("stratum.snapshots", "{snapshot}", "Explicit live snapshots", () => _source.SnapshotCount);
        CreateGauge("stratum.versions.pinned", "{version}", "Distinct live pinned versions", () => _source.PinnedVersionCount);

        _eventsDropped = CreateCounter("stratum.events.dropped", "{event}", "Events discarded by bounded dispatch",
            _eventsDroppedTotal);
        _backgroundErrors = CreateCounter("stratum.background.errors", "{error}", "Background job or callback failures",
            _backgroundErrorsTotal);
    }

    /// <summary>Gets the meter; disposed with this instance.</summary>
    public Meter Meter { get; }

    /// <summary>Gets the database label carried by every measurement.</summary>
    public string DatabaseLabel { get; }

    /// <summary>Gets the data-block probes recorded since open, including cached probes.</summary>
    public long DataBlockProbes => _dataBlockProbesTotal.Sum;

    /// <summary>Gets a high-resolution timestamp for a later <see cref="ElapsedSeconds"/>.</summary>
    /// <returns>A <see cref="Stopwatch"/> timestamp.</returns>
    public static long GetTimestamp() => Stopwatch.GetTimestamp();

    /// <summary>Gets the seconds elapsed since <paramref name="startTimestamp"/>.</summary>
    /// <param name="startTimestamp">A value from <see cref="GetTimestamp"/>.</param>
    /// <returns>The elapsed time in seconds.</returns>
    public static double ElapsedSeconds(long startTimestamp) => Stopwatch.GetElapsedTime(startTimestamp).TotalSeconds;

    /// <summary>Gets the number of measurement callbacks that threw; they never reach the recording caller.</summary>
    public long ObserverFailures => Interlocked.Read(ref _observerFailures);

    /// <summary>Gets the most recent measurement callback failure as its exception type name, or <see langword="null"/>.</summary>
    public string? LastObserverError => Volatile.Read(ref _lastObserverError);

    /// <summary>Records one completed, accepted write request.</summary>
    /// <param name="latencySeconds">Invocation to completion, including queueing and stalls.</param>
    /// <param name="operations">The visible put and delete operations of the request.</param>
    /// <param name="userBytes">The key and value bytes of the request.</param>
    public void RecordWrite(double latencySeconds, long operations, long userBytes)
    {
        Emit(_writeLatency, latencySeconds);
        Add(_writeOperations, _writeOperationsTotal, operations);
        Add(_writeUserBytes, _writeUserBytesTotal, userBytes);
    }

    /// <summary>Records physical WAL bytes appended, including framing and padding.</summary>
    /// <param name="bytes">The bytes.</param>
    public void RecordWalBytes(long bytes) => Add(_walBytes, _walBytesTotal, bytes);

    /// <summary>Records the physical table bytes produced by one flush.</summary>
    /// <param name="bytes">The bytes.</param>
    public void RecordFlush(long bytes) => Add(_flushBytes, _flushBytesTotal, bytes);

    /// <summary>Records the physical table bytes read and written by compaction work.</summary>
    /// <param name="readBytes">The input bytes.</param>
    /// <param name="writeBytes">The output bytes.</param>
    public void RecordCompaction(long readBytes, long writeBytes)
    {
        Add(_compactionReadBytes, _compactionReadBytesTotal, readBytes);
        Add(_compactionWriteBytes, _compactionWriteBytesTotal, writeBytes);
    }

    /// <summary>Records one completed point read, including a miss.</summary>
    /// <param name="latencySeconds">The read duration.</param>
    /// <param name="dataBlockProbes">The data blocks searched, cached or not.</param>
    public void RecordRead(double latencySeconds, int dataBlockProbes)
    {
        if (dataBlockProbes > 0)
        {
            _dataBlockProbesTotal.Add(dataBlockProbes);
        }

        Emit(_readLatency, latencySeconds);
        Add(_readOperations, _readOperationsTotal, 1);
    }

    /// <summary>Records one filter consultation.</summary>
    /// <param name="kind">The filter kind.</param>
    /// <param name="useful">Whether the filter rejected the file, avoiding a probe.</param>
    public void RecordBloomCheck(BloomFilterKind kind, bool useful)
    {
        KeyValuePair<string, object?> filter = kind == BloomFilterKind.Key ? _keyFilter : _prefixFilter;
        _bloomChecksTotal.Add(1);
        if (useful)
        {
            _bloomUsefulTotal.Add(1);
        }

        Emit(_bloomChecks, 1, filter);
        if (useful)
        {
            Emit(_bloomUseful, 1, filter);
        }
    }

    /// <summary>Records one iterator seek or movement.</summary>
    /// <param name="latencySeconds">The movement duration.</param>
    /// <param name="producedEntry">Whether the iterator is positioned on a visible entry afterwards.</param>
    public void RecordIteratorMove(double latencySeconds, bool producedEntry)
    {
        Emit(_iteratorMoveLatency, latencySeconds);
        if (producedEntry)
        {
            Add(_iteratorEntries, _iteratorEntriesTotal, 1);
        }
    }

    /// <summary>Records wall-clock time spent in a slowdown or stop state.</summary>
    /// <param name="seconds">The duration; not negative.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="seconds"/> is negative or not finite.</exception>
    public void RecordStallDuration(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(seconds), seconds, "The duration must be finite and not negative.");
        }

        double current = Volatile.Read(ref _stallDurationTotal);
        while (true)
        {
            double observed = Interlocked.CompareExchange(ref _stallDurationTotal, current + seconds, current);
            if (observed.Equals(current))
            {
                break;
            }

            current = observed;
        }

        try
        {
            _stallDuration.Add(seconds, _database);
        }
        catch (Exception exception)
        {
            NoteObserverFailure(exception);
        }
    }

    /// <summary>Records one stall state change.</summary>
    /// <param name="reason">A low-cardinality reason such as <c>l0-slowdown</c>.</param>
    public void RecordStallTransition(string reason)
    {
        ArgumentException.ThrowIfNullOrEmpty(reason);
        _stallTransitionsTotal.Add(1);
        Emit(_stallTransitions, 1, new KeyValuePair<string, object?>(ReasonTagName, reason));
    }

    /// <summary>Records events discarded by the bounded dispatcher.</summary>
    /// <param name="count">The number of events.</param>
    public void RecordEventsDropped(long count) => Add(_eventsDropped, _eventsDroppedTotal, count);

    /// <summary>Records one background job or listener callback failure.</summary>
    public void RecordBackgroundError() => Add(_backgroundErrors, _backgroundErrorsTotal, 1);

    /// <summary>Samples every counter total and gauge for <see cref="EngineStats.Metrics"/>.</summary>
    /// <returns>One sample per counter and gauge, in instrument creation order.</returns>
    public IReadOnlyList<MetricSample> Sample()
    {
        var samples = new MetricSample[_samples.Count];
        for (int index = 0; index < samples.Length; index++)
        {
            (string name, string unit, Func<double> read) = _samples[index];
            samples[index] = new MetricSample(name, read(), unit);
        }

        return samples;
    }

    /// <summary>Disposes the meter; later recordings are ignored.</summary>
    public void Dispose() => Meter.Dispose();

    private static double Ratio(long numerator, long denominator) =>
        denominator == 0 ? 0 : (double)numerator / denominator;

    private void Add(Counter<long> counter, StripedCounter total, long value)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(value);
        if (value != 0)
        {
            total.Add(value);
            Emit(counter, value);
        }
    }

    // Metric observers (meter listeners) run synchronously inside the instrument call. A failing observer must never
    // fail the storage operation that recorded the measurement, and the internal totals are updated first so they
    // stay exact whatever an observer does.
    private void Emit(Counter<long> counter, long value)
    {
        try
        {
            counter.Add(value, _database);
        }
        catch (Exception exception)
        {
            NoteObserverFailure(exception);
        }
    }

    private void Emit(Counter<long> counter, long value, KeyValuePair<string, object?> tag)
    {
        try
        {
            counter.Add(value, _database, tag);
        }
        catch (Exception exception)
        {
            NoteObserverFailure(exception);
        }
    }

    private void Emit(Histogram<double> histogram, double value)
    {
        try
        {
            histogram.Record(value, _database);
        }
        catch (Exception exception)
        {
            NoteObserverFailure(exception);
        }
    }

    private void NoteObserverFailure(Exception exception)
    {
        Interlocked.Increment(ref _observerFailures);
        // Only the type name is read: Message is virtual and a hostile observer could make it throw.
        Volatile.Write(ref _lastObserverError, exception.GetType().Name);
    }

    private Counter<long> CreateCounter(string name, string unit, string description, StripedCounter total)
    {
        _samples.Add((name, unit, () => total.Sum));
        return Meter.CreateCounter<long>(name, unit, description);
    }

    private void CreateObservableCounter(string name, string unit, string description, Func<long> read)
    {
        _samples.Add((name, unit, () => read()));
        Meter.CreateObservableCounter(name, () => new Measurement<long>(read(), _database), unit, description);
    }

    private void CreateGauge(string name, string unit, string description, Func<double> read)
    {
        _samples.Add((name, unit, read));
        Meter.CreateObservableGauge(name, () => new Measurement<double>(read(), _database), unit, description);
    }

    private void CreateGauge(string name, string unit, string description, Func<long> read)
    {
        _samples.Add((name, unit, () => read()));
        Meter.CreateObservableGauge(name, () => new Measurement<long>(read(), _database), unit, description);
    }
}
