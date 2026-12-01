using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Diagnostics.Tracing;
using System.Globalization;

namespace Stratum.Benchmarks;

/// <summary>
/// The allocation profile run (<c>--alloc-profile</c>): runs one write workload and one seek workload through the
/// public API and attributes the allocated bytes to types with the runtime's sampled allocation events. It answers
/// where the bytes of a workload go; the benchmark classes remain the source of the reported numbers.
/// </summary>
internal static class AllocationProfile
{
    /// <summary>The command-line flag that selects this run.</summary>
    internal const string Flag = "--alloc-profile";

    private const int TopTypes = 15;

    /// <summary>Runs the profile and prints the results to the console.</summary>
    /// <returns>The process exit code.</returns>
    internal static int Run()
    {
        int count = BenchmarkSettings.ResolveCount(BenchmarkSettings.DefaultCount);
        var data = new DataSet(count);

        ProfileFill(data, SyncMode.None, warmup: true);
        ProfileFill(data, SyncMode.None, warmup: false);
        ProfileSeek(data);
        return 0;
    }

    private static void ProfileFill(DataSet data, SyncMode mode, bool warmup)
    {
        BenchmarkDatabase database = BenchmarkDatabase.CreateAsync(mode, "profile-fill").GetAwaiter().GetResult();
        try
        {
            Measure($"fill sequential ({mode})", data.Count, warmup, () =>
                database.FillAsync(data, shuffled: false).GetAwaiter().GetResult());
        }
        finally
        {
            database.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static void ProfileSeek(DataSet data)
    {
        BenchmarkDatabase database = BenchmarkDatabase.CreateAsync(SyncMode.None, "profile-seek").GetAwaiter().GetResult();
        try
        {
            database.LoadAsync(data).GetAwaiter().GetResult();
            database.SettleAsync().GetAwaiter().GetResult();
            Seek(database, data);
            Measure("seek random", data.Count, warmup: false, () => Seek(database, data));
        }
        finally
        {
            database.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static void Seek(BenchmarkDatabase database, DataSet data)
    {
        using StratumIterator iterator = database.Db.CreateIterator();
        foreach (int index in data.Shuffled)
        {
            iterator.Seek(data.Key(index).Span);
            if (!iterator.IsValid)
            {
                throw new InvalidOperationException("A seek to a written key found nothing.");
            }
        }
    }

    private static void Measure(string name, int operations, bool warmup, Action workload)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        using var listener = new AllocationListener();
        using var latency = new LatencyListener();
        int gen0 = GC.CollectionCount(0);
        int gen1 = GC.CollectionCount(1);
        long before = GC.GetTotalAllocatedBytes(precise: true);
        var clock = Stopwatch.StartNew();
        workload();
        clock.Stop();
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        if (warmup)
        {
            return;
        }

        CultureInfo invariant = CultureInfo.InvariantCulture;
        Console.WriteLine(string.Create(invariant,
            $"== {name}: {operations} ops, {operations / clock.Elapsed.TotalSeconds:N0} ops/s, " +
            $"{(double)allocated / operations:N1} B/op, gen0 {GC.CollectionCount(0) - gen0}, gen1 {GC.CollectionCount(1) - gen1}"));
        if (latency.Count > 0)
        {
            // Admission to completion inside the engine, against the wall time per operation seen by the caller.
            Console.WriteLine(string.Create(invariant,
                $"   write latency in engine {latency.Sum / latency.Count * 1e6:N1} us, wall time per op " +
                $"{clock.Elapsed.TotalMicroseconds / operations:N1} us"));
        }

        long sampled = listener.Total;
        foreach ((string type, long bytes) in listener.Snapshot().OrderByDescending(p => p.Value).Take(TopTypes)
            .Select(p => (p.Key, p.Value)))
        {
            double share = sampled == 0 ? 0 : 100.0 * bytes / sampled;
            Console.WriteLine(string.Create(invariant, $"   {share,5:N1} %  ~{(double)bytes / operations,8:N1} B/op  {type}"));
        }
    }

    /// <summary>Sums the engine's write latency histogram (admission to completion of each write).</summary>
    private sealed class LatencyListener : IDisposable
    {
        private readonly MeterListener _listener = new();
        private double _sum;
        private long _count;

        public LatencyListener()
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Name == "stratum.write.latency")
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<double>((_, value, _, _) =>
            {
                Interlocked.Increment(ref _count);
                double current;
                do
                {
                    current = Volatile.Read(ref _sum);
                }
                while (Interlocked.CompareExchange(ref _sum, current + value, current) != current);
            });
            _listener.Start();
        }

        public double Sum => Volatile.Read(ref _sum);

        public long Count => Interlocked.Read(ref _count);

        public void Dispose() => _listener.Dispose();
    }

    /// <summary>Collects the sampled allocation events (one per roughly 100 KB allocated) by type name.</summary>
    private sealed class AllocationListener : EventListener
    {
        private const EventKeywords GcKeyword = (EventKeywords)0x1;
        private readonly Dictionary<string, long> _bytes = new(StringComparer.Ordinal);
        private readonly Lock _gate = new();

        public long Total { get; private set; }

        public Dictionary<string, long> Snapshot()
        {
            lock (_gate)
            {
                return new Dictionary<string, long>(_bytes, StringComparer.Ordinal);
            }
        }

        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (eventSource.Name == "Microsoft-Windows-DotNETRuntime")
            {
                EnableEvents(eventSource, EventLevel.Verbose, GcKeyword);
            }
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData)
        {
            if (eventData.EventName is null || !eventData.EventName.StartsWith("GCAllocationTick", StringComparison.Ordinal)
                || eventData.PayloadNames is null)
            {
                return;
            }

            int typeIndex = eventData.PayloadNames.IndexOf("TypeName");
            int amountIndex = eventData.PayloadNames.IndexOf("AllocationAmount64");
            if (typeIndex < 0 || amountIndex < 0 || eventData.Payload is null)
            {
                return;
            }

            string type = eventData.Payload[typeIndex] as string ?? "?";
            long amount = Convert.ToInt64(eventData.Payload[amountIndex], CultureInfo.InvariantCulture);
            lock (_gate)
            {
                _bytes[type] = _bytes.GetValueOrDefault(type) + amount;
                Total += amount;
            }
        }
    }
}
