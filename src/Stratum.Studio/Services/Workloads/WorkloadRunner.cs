using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Text.Json;
using Stratum.Studio.Services.Metrics;
using Stratum.Studio.Services.Sessions;
using Stratum.Studio.Services.Threading;

namespace Stratum.Studio.Services.Workloads;

internal sealed class WorkloadRunner : IWorkloadRunner, IDisposable
{
    private readonly IDatabaseAccess _access;
    private readonly IDatabaseSession _session;
    private readonly IUiDispatcher _dispatcher;
    private readonly TimeProvider _time;
    private CancellationTokenSource? _runStop;
    private long _identity;
    private bool _disposed;
    public WorkloadRunner(IDatabaseAccess access, IDatabaseSession session, IUiDispatcher dispatcher, TimeProvider time)
    {
        _access = access; _session = session; _dispatcher = dispatcher; _time = time;
        _identity = access.SessionId; session.StatusChanged += SessionChanged;
    }
    private void SessionChanged(object? sender, EventArgs args)
    {
        long id = _access.SessionId;
        if (id == _identity) { return; }
        _identity = id; CancelRun(); Progress = null; State = WorkloadRunState.Idle; NotifyChanged();
    }
    private void NotifyChanged() { try { Changed?.Invoke(this, EventArgs.Empty); } catch (Exception error) { System.Diagnostics.Trace.TraceError(error.ToString()); } }
    private void CancelRun() { try { Volatile.Read(ref _runStop)?.Cancel(); } catch (ObjectDisposedException) { } }
    private readonly List<WorkloadResult> _results = new(100);
    private int _active;
    private int _drain;
    private int _nextRun;
    public WorkloadRunState State { get; private set; }
    public WorkloadProgress? Progress { get; private set; }
    public IReadOnlyList<WorkloadResult> Results => _results;
    public event EventHandler? Changed;
    public IReadOnlyList<WorkloadIssue> Validate(WorkloadSpec spec, bool sessionIsReadOnly)
    {
        List<WorkloadIssue> issues = [];
        if (!Enum.IsDefined(spec.Kind)) { issues.Add(new(nameof(spec.Kind), "Choose a workload.")); }
        if (!Enum.IsDefined(spec.Sync)) { issues.Add(new(nameof(spec.Sync), "Choose a sync mode.")); }
        if (spec.ReadPercent is < 0 or > 100) { issues.Add(new(nameof(spec.ReadPercent), "Use 0..100.")); }
        if (spec.KeySpace <= 0) { issues.Add(new(nameof(spec.KeySpace), "Use a positive key count.")); }
        if (spec.Workers is < 1 or > 64) { issues.Add(new(nameof(spec.Workers), "Use 1..64 workers.")); }
        if (spec.Duration < TimeSpan.FromSeconds(1) || spec.Duration > TimeSpan.FromHours(1)) { issues.Add(new(nameof(spec.Duration), "Use 1 second to 1 hour.")); }
        CheckSize(spec.KeySize, nameof(spec.KeySize), 1, 4096);
        CheckSize(spec.ValueSize, nameof(spec.ValueSize), 0, 4194304);
        if (sessionIsReadOnly && Writes(spec)) { issues.Add(new("Target", "The database is open read-only.")); }
        return issues.ToArray();
        void CheckSize(SizeDistribution size, string field, int minimum, int maximum)
        {
            if (!Enum.IsDefined(size.Kind) || size.Minimum < minimum || size.Maximum < size.Minimum || size.Maximum > maximum || !double.IsFinite(size.ZipfExponent) || size.ZipfExponent <= 0)
            { issues.Add(new(field, $"Use sizes within {minimum}..{maximum} bytes and a positive exponent.")); }
        }
    }
    internal static bool Writes(WorkloadSpec spec) => spec.Kind is not (WorkloadKind.ReadRandom or WorkloadKind.ReadSequential) && (spec.Kind != WorkloadKind.Mixed || spec.ReadPercent < 100);
    public void Drain() { if (Volatile.Read(ref _active) != 0) { Volatile.Write(ref _drain, 1); } }
    public async Task<WorkloadResult> RunAsync(WorkloadSpec spec, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        IReadOnlyList<WorkloadIssue> issues = Validate(spec, _access.IsReadOnly);
        if (issues.Count != 0) { throw new ArgumentException(string.Join(" ", issues.Select(i => i.Message)), nameof(spec)); }
        if (_access.SessionId == 0) { throw new SessionClosedException(); }
        if (Interlocked.CompareExchange(ref _active, 1, 0) != 0) { throw new InvalidOperationException("A workload is already running."); }
        Volatile.Write(ref _drain, 0);
        int run = ++_nextRun; string name = _session.Status.Session?.Name ?? "database"; long id = _access.SessionId;
        DateTimeOffset start = _time.GetUtcNow(); long startStamp = _time.GetTimestamp();
        Counters counters = new(); List<double> throughput = new(3600);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _runStop = stop;
        EngineStats? before = null; EngineStats? after = null; string? error = null; WorkloadRunState outcome = WorkloadRunState.Succeeded;
        Task all = Task.CompletedTask;
        WorkloadResult? result = null;
        long previous = 0; int lastSecond = 0;
        try
        {
            await _dispatcher.InvokeAsync(() => { State = WorkloadRunState.Running; Progress = null; NotifyChanged(); });
            before = await _access.RunAsync((db, _) => db.GetStats(), stop.Token);
            Task[] workers = Enumerable.Range(0, spec.Workers).Select(worker => _access.RunAsync(async (db, ct) =>
            {
                try { await WorkerAsync(db, spec, worker, counters, startStamp, ct); return true; } catch { stop.Cancel(); throw; }
            }, stop.Token)).ToArray();
            all = Task.WhenAll(workers);
            using PeriodicTimer timer = new(TimeSpan.FromMilliseconds(250), _time);

            while (!all.IsCompleted)
            {
                if (!await timer.WaitForNextTickAsync(stop.Token)) { break; }
                TimeSpan elapsed = _time.GetElapsedTime(startStamp);
                if (elapsed >= spec.Duration || _access.SessionId != id) { Volatile.Write(ref _drain, 1); }
                after = await _access.RunAsync((db, _) => db.GetStats(), CancellationToken.None);
                int second = (int)elapsed.TotalSeconds;
                if (second > lastSecond && throughput.Count < 3600) { double rate = (counters.Operations - previous) / (double)(second - lastSecond); for (int missing = lastSecond; missing < second && throughput.Count < 3600; missing++) { throughput.Add(rate); } previous = counters.Operations; lastSecond = second; }
                WorkloadProgress progress = new(run, spec, elapsed, counters.Operations, counters.Reads, counters.Writes, counters.Operations / Math.Max(elapsed.TotalSeconds, 1e-9), Summary(counters.Read), Summary(counters.Write), Delta(before, after, "stratum.stall.duration"), after.L0FileCount, after.ImmutableCount, throughput.ToArray());
                await _dispatcher.InvokeAsync(() => { if (_access.SessionId != id) { return; } State = Volatile.Read(ref _drain) != 0 ? WorkloadRunState.Draining : WorkloadRunState.Running; Progress = progress; NotifyChanged(); });
            }
            await all;
            after = await _access.RunAsync((db, _) => db.GetStats(), CancellationToken.None);
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) { outcome = WorkloadRunState.Canceled; }
        catch (Exception failure) { outcome = WorkloadRunState.Failed; error = failure.Message; }
        finally
        {
            Interlocked.CompareExchange(ref _runStop, null, stop);
            State = WorkloadRunState.Idle;
            try { stop.Cancel(); } catch (Exception failure) { outcome = WorkloadRunState.Failed; error = failure.Message; }
            try { await all; }
            catch (OperationCanceledException) { if (outcome != WorkloadRunState.Failed) { outcome = WorkloadRunState.Canceled; } }
            catch (Exception failure) { outcome = WorkloadRunState.Failed; error = failure.Message; }
            if (id == _access.SessionId)
            {
                try { after = await _access.RunAsync((db, _) => db.GetStats(), CancellationToken.None); }
                catch (Exception failure) { error ??= failure.Message; }
            }
            TimeSpan duration = _time.GetElapsedTime(startStamp);
            int finalSecond = Math.Min(3600, (int)duration.TotalSeconds);
            if (finalSecond > lastSecond) { double rate = (counters.Operations - previous) / (double)(finalSecond - lastSecond); while (throughput.Count < finalSecond) { throughput.Add(rate); } }
            double user = before is null || after is null ? 0 : Delta(before, after, "stratum.write.user.bytes");
            double? amplification = before is not null && after is not null && user > 0 ? (Delta(before, after, "stratum.wal.bytes") + Delta(before, after, "stratum.flush.bytes") + Delta(before, after, "stratum.compaction.write.bytes")) / user : null;
            result = new(run, spec, name, start, duration, outcome, counters.Operations, counters.Reads, counters.Writes, counters.Bytes, counters.Operations / Math.Max(duration.TotalSeconds, 1e-9), Summary(counters.Read), Summary(counters.Write), amplification, before is null || after is null ? 0 : Delta(before, after, "stratum.stall.duration"), error);
            try { await _dispatcher.InvokeAsync(() => { State = WorkloadRunState.Idle; if (id == _access.SessionId) { Progress = new(run, spec, duration, result.Operations, result.Reads, result.Writes, result.OpsPerSecond, result.Read, result.Write, result.StallSeconds, after?.L0FileCount ?? 0, after?.ImmutableCount ?? 0, throughput.ToArray()); } if (_results.Count == 100) { _results.RemoveAt(99); } _results.Insert(0, result); NotifyChanged(); }); }
            finally { Interlocked.CompareExchange(ref _runStop, null, stop); Volatile.Write(ref _active, 0); State = WorkloadRunState.Idle; }
        }
        return result;
    }
    private async Task WorkerAsync(StratumDb db, WorkloadSpec spec, int worker, Counters counters, long start, CancellationToken ct)
    {
        Random random = new(unchecked(spec.Seed + worker)); byte[] key = new byte[Math.Max(8, spec.KeySize.Maximum)]; byte[] value = new byte[spec.ValueSize.Maximum];
        ArrayBufferWriter<byte> destination = new(); WriteOptions options = new() { SyncMode = spec.Sync };
        using StratumIterator? iterator = spec.Kind == WorkloadKind.ReadSequential ? db.CreateIterator() : null;
        iterator?.SeekToFirst(); if (iterator is not null) { for (int skip = 0; skip < worker && iterator.IsValid; skip++) { iterator.Next(); } }
        long sequential = worker; int iterations = 0;
        while (Volatile.Read(ref _drain) == 0 && _time.GetElapsedTime(start) < spec.Duration)
        {
            ct.ThrowIfCancellationRequested();
            if (++iterations % 256 == 0) { await Task.Yield(); }
            int keyLength = Draw(spec.KeySize, random); int valueLength = Draw(spec.ValueSize, random);
            long ordinal = spec.Kind is WorkloadKind.FillSequential or WorkloadKind.ReadSequential ? sequential % spec.KeySpace : random.NextInt64(spec.KeySpace);
            sequential = (sequential + spec.Workers) % spec.KeySpace;
            Array.Clear(key); BinaryPrimitives.WriteInt64BigEndian(key, ordinal); if (keyLength < 8) { key.AsSpan(8 - keyLength, keyLength).CopyTo(key); }
            bool read = spec.Kind is WorkloadKind.ReadRandom or WorkloadKind.ReadSequential || (spec.Kind == WorkloadKind.Mixed && random.Next(100) < spec.ReadPercent);
            long stamp = Stopwatch.GetTimestamp();
            if (read)
            {
                if (iterator is not null)
                {
                    if (!iterator.IsValid) { iterator.SeekToFirst(); for (int skip = 0; skip < worker && iterator.IsValid; skip++) { iterator.Next(); } }
                    if (!iterator.IsValid) { await Task.Delay(10, ct); continue; }
                    _ = iterator.Key;
                    for (int skip = 0; skip < spec.Workers && iterator.IsValid; skip++) { iterator.Next(); }
                }
                else { destination.Clear(); db.TryGet(key.AsSpan(0, keyLength), destination); }
                counters.Read.Record(Stopwatch.GetElapsedTime(stamp).TotalSeconds, 0); Interlocked.Increment(ref counters.ReadCount);
            }
            else
            {
                random.NextBytes(value.AsSpan(0, valueLength)); await db.PutAsync(key.AsMemory(0, keyLength), value.AsMemory(0, valueLength), options, ct);
                counters.Write.Record(Stopwatch.GetElapsedTime(stamp).TotalSeconds, 0); Interlocked.Increment(ref counters.WriteCount); Interlocked.Add(ref counters.ByteCount, keyLength + valueLength);
            }
        }
    }
    internal static int Draw(SizeDistribution distribution, Random random)
    {
        if (distribution.Kind == SizeDistributionKind.Fixed || distribution.Minimum == distribution.Maximum) { return distribution.Minimum; }
        if (distribution.Kind == SizeDistributionKind.Uniform) { return random.Next(distribution.Minimum, distribution.Maximum + 1); }
        int count = distribution.Maximum - distribution.Minimum + 1; double exponent = distribution.ZipfExponent;
        double H(double x) => Math.Abs(exponent - 1) < 1e-8 ? Math.Log(x) : (Math.Pow(x, 1 - exponent) - 1) / (1 - exponent);
        double Inverse(double x) => Math.Abs(exponent - 1) < 1e-8 ? Math.Exp(x) : Math.Pow(1 + x * (1 - exponent), 1 / (1 - exponent));
        double lower = H(1.5) - 1; double upper = H(count + 0.5);
        while (true)
        {
            double u = upper + random.NextDouble() * (lower - upper); double x = Inverse(u);
            int k = Math.Clamp((int)(x + 0.5), 1, count);
            if (u >= H(k + 0.5) - Math.Pow(k, -exponent)) { return distribution.Minimum + k - 1; }
        }
    }
    private static double Delta(EngineStats before, EngineStats after, string name) => Math.Max(0, (after.Metrics.FirstOrDefault(m => m.Name == name)?.Value ?? 0) - (before.Metrics.FirstOrDefault(m => m.Name == name)?.Value ?? 0));
    private static LatencySummary? Summary(LogHistogram histogram)
    {
        (double p50, long count) = histogram.Percentile(0.5, 0);
        return count == 0 ? null : new(p50, histogram.Percentile(0.99, 0).Value, histogram.Percentile(0.999, 0).Value, count);
    }
    private sealed class Counters
    {
        public long ReadCount; public long WriteCount; public long ByteCount;
        public LogHistogram Read { get; } = new(1); public LogHistogram Write { get; } = new(1);
        public long Reads => Interlocked.Read(ref ReadCount); public long Writes => Interlocked.Read(ref WriteCount); public long Bytes => Interlocked.Read(ref ByteCount); public long Operations => Reads + Writes;
    }
    public void WriteJson(IReadOnlyList<WorkloadResult> results, Utf8JsonWriter writer)
    {
        if (results.Count == 1) { WriteResult(results[0], writer); return; }
        writer.WriteStartArray(); foreach (WorkloadResult result in results) { WriteResult(result, writer); }
        writer.WriteEndArray();
    }
    private static void WriteResult(WorkloadResult result, Utf8JsonWriter writer)
    {
        writer.WriteStartObject(); writer.WriteNumber("run", result.RunNumber); writer.WriteString("workload", Name(result.Spec.Kind)); writer.WriteString("database", Path.GetFileName(result.DatabaseName));
        writer.WriteNumber("workers", result.Spec.Workers); writer.WriteNumber("durationSeconds", result.Elapsed.TotalSeconds);
        Size("keySize", result.Spec.KeySize); Size("valueSize", result.Spec.ValueSize);
        writer.WriteNumber("operations", result.Operations); writer.WriteNumber("opsPerSecond", result.OpsPerSecond);
        Latency("readLatencyMs", result.Read); Latency("writeLatencyMs", result.Write);
        if (result.WriteAmplification is { } amplification) { writer.WriteNumber("writeAmplification", amplification); } else { writer.WriteNull("writeAmplification"); }
        writer.WriteNumber("stallSeconds", result.StallSeconds); writer.WriteString("state", Lower(result.State.ToString())); writer.WriteEndObject();
        void Size(string name, SizeDistribution size)
        {
            writer.WriteStartObject(name); writer.WriteString("distribution", Lower(size.Kind.ToString()));
            if (size.Kind == SizeDistributionKind.Fixed) { writer.WriteNumber("bytes", size.Minimum); } else { writer.WriteNumber("min", size.Minimum); writer.WriteNumber("max", size.Maximum); }
            writer.WriteEndObject();
        }
        void Latency(string name, LatencySummary? latency)
        {
            if (latency is null) { writer.WriteNull(name); return; }
            writer.WriteStartObject(name); writer.WriteNumber("p50", latency.P50Seconds * 1000); writer.WriteNumber("p99", latency.P99Seconds * 1000); writer.WriteNumber("p999", latency.P999Seconds * 1000); writer.WriteEndObject();
        }
    }
    internal static string Name(WorkloadKind kind) => Lower(kind.ToString());
    public void Dispose() { if (_disposed) { return; } _disposed = true; _session.StatusChanged -= SessionChanged; CancelRun(); }
    private static string Lower(string text) => char.ToLowerInvariant(text[0]) + text[1..];
}
