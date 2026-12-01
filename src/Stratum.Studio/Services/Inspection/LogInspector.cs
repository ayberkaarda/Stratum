using Stratum.Studio.Services.Engine;
using Stratum.Studio.Services.Sessions;

namespace Stratum.Studio.Services.Inspection;

internal sealed class LogInspector(IDatabaseAccess access, IDatabaseSession session, EngineEventHub events) : ILogInspector
{
    private long _nextId;
    public async Task<IReadOnlyList<LogFileItem>> ListLiveAsync(CancellationToken cancellationToken = default)
    {
        long id = access.SessionId; if (id == 0) { return []; }
        try
        {
            string directory = session.Status.Session?.DirectoryPath ?? throw new SessionClosedException();
            IReadOnlyList<LogFileItem> files = await access.RunAsync((db, _) =>
            {
                VersionDescription version = db.DescribeCurrentVersion();
                ulong active = version.LiveWalNumbers.Count == 0 ? 0 : version.LiveWalNumbers.Max();
                List<LogFileItem> result = new(version.LiveWalNumbers.Count + 1);
                RunningJob[] flushes = events.Jobs.Where(j => j.Kind == EngineJobKind.Flush).OrderBy(j => j.StartedAt).ToArray();
                int immutable = 0;
                foreach (ulong number in version.LiveWalNumbers.Order())
                {
                    string name = $"{number:D6}.log"; string path = Path.Combine(directory, name);
                    try { result.Add(new(path, name, LogKind.Wal, number == active ? LogFileRole.ActiveWal : LogFileRole.ImmutableWal, number, new FileInfo(path).Length, number != active && immutable < flushes.Length ? flushes[immutable++].JobId : null)); } catch (IOException) { }
                }
                string manifest = $"MANIFEST-{version.ManifestNumber:D6}"; string manifestPath = Path.Combine(directory, manifest);
                result.Add(new(manifestPath, manifest, LogKind.Manifest, LogFileRole.Manifest, version.ManifestNumber, new FileInfo(manifestPath).Length, null));
                return (IReadOnlyList<LogFileItem>)result.ToArray();
            }, cancellationToken);
            return id == access.SessionId ? files : [];
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return []; }
        catch (Exception error) when (error is SessionClosedException or IOException) { return []; }
    }
    public Task<InspectionOutcome<ILogInspectionSession>> OpenLiveAsync(LogFileItem file, CancellationToken cancellationToken = default) => OpenAsync(file, true, cancellationToken);
    public Task<InspectionOutcome<ILogInspectionSession>> OpenFileAsync(string path, CancellationToken cancellationToken = default)
    {
        string name = Path.GetFileName(path);
        if (!name.StartsWith("MANIFEST-", StringComparison.Ordinal) && !name.EndsWith(".log", StringComparison.OrdinalIgnoreCase))
        { return Task.FromResult(new InspectionOutcome<ILogInspectionSession>(null, new(InspectionFailureKind.Unsupported, "Choose a WAL or manifest file."))); }
        return OpenAsync(new(path, name, name.StartsWith("MANIFEST-", StringComparison.Ordinal) ? LogKind.Manifest : LogKind.Wal, LogFileRole.Standalone, null, 0, null), false, cancellationToken);
    }
    private async Task<InspectionOutcome<ILogInspectionSession>> OpenAsync(LogFileItem file, bool live, CancellationToken ct)
    {
        long id = access.SessionId;
        try
        {
            async ValueTask<LogSession> Create(LogInspection log)
            {
                try { return await LogSession.CreateAsync(log, Interlocked.Increment(ref _nextId), file, live ? access : null, ct); }
                catch { await log.DisposeAsync(); throw; }
            }
            LogSession result = live
                ? await access.RunAsync(async (db, token) => await Create(file.Kind == LogKind.Manifest ? await db.OpenManifestAsync(ct: token) : await db.OpenWalAsync(file.Number ?? throw new ArgumentException("A live WAL needs a number."), ct: token)), ct)
                : await Task.Run(async () => await Create(file.Kind == LogKind.Manifest ? await StratumInspection.OpenManifestAsync(file.FilePath, ct: ct) : await StratumInspection.OpenWalAsync(file.FilePath, ct: ct)), ct);
            if (live)
            {
                if (id != access.SessionId) { await result.DisposeAsync(); throw new SessionClosedException(); }
                try { access.Register(result); } catch { await result.DisposeAsync(); throw; }
            }
            return new(result, null);
        }
        catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or NotSupportedException or IOException or StratumException or OperationCanceledException or SessionClosedException or ArgumentException) { return new(null, InspectionMapping.Failure(error)); }
    }
    private sealed class LogSession(LogInspection log, IDatabaseAccess? access) : ILogInspectionSession
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly Dictionary<int, (IReadOnlyList<LogEntryInfo> Entries, VersionEditInfo? Edit)> _cache = [];
        private readonly LinkedList<int> _recency = [];
        private bool _disposed;
        private readonly CancellationTokenSource _lifetime = new();
        private Task? _disposeTask;
        public LogOverview Overview { get; private set; } = null!;
        public static async Task<LogSession> CreateAsync(LogInspection log, long id, LogFileItem file, IDatabaseAccess? access, CancellationToken ct)
        {
            List<LogRecordInfo> records = []; List<LogBlockSegment> map = []; List<FindingInfo> findings = [];
            long? discard = null; bool truncated = false; long previousEnd = 0;
            await foreach (InspectedLogRecord record in log.ReadRecordsAsync(ct))
            {
                if (records.Count == 1000000 || map.Count >= 4000000) { truncated = true; break; }
                List<LogFragment> fragments = [];
                long position = record.Offset; long remaining = record.PhysicalBytes; int part = 0;
                if (position > previousEnd && position - previousEnd < 7)
                { map.Add(new(checked((int)(previousEnd / 32768)), (int)(previousEnd % 32768), (int)(position - previousEnd), FragmentKind.Padding, null)); }
                while (remaining > 0)
                {
                    int start = (int)(position % 32768); int available = 32768 - start;
                    if (available < 7 && !record.TornTail)
                    { map.Add(new(checked((int)(position / 32768)), start, available, FragmentKind.Padding, null)); position += available; continue; }
                    int length = (int)Math.Min(remaining, available);
                    FragmentKind kind = record.TornTail ? FragmentKind.TornTail : part == 0 ? (remaining <= available ? FragmentKind.Full : FragmentKind.First) : remaining <= available ? FragmentKind.Last : FragmentKind.Middle;
                    fragments.Add(new(position, length, kind)); map.Add(new(checked((int)(position / 32768)), start, length, kind, records.Count));
                    remaining -= length; position += length; part++;
                    if (fragments.Count >= 65536) { throw new NotSupportedException("A record exceeds the fragment limit."); }
                }
                previousEnd = position;
                FindingInfo[] recordFindings = record.Findings.Take(10000).Select(InspectionMapping.Finding).ToArray();
                findings.AddRange(recordFindings.Take(Math.Max(0, 10000 - findings.Count)));
                records.Add(new(records.Count, record.Offset, record.PhysicalBytes, record.Checksum, record.TornTail, record.FirstSequence, record.Entries.Count, fragments.ToArray(), recordFindings));
                if ((record.TornTail || record.Findings.Any(f => f.Severity == FindingSeverity.Error)) && file.Role != LogFileRole.ImmutableWal && discard is null) { discard = record.Offset; }
            }
            long discardBytes = discard is { } offset ? log.CapturedLength - offset : 0;
            return new(log, access) { Overview = new(id, file with { Bytes = log.CapturedLength }, log.CapturedLength, records.ToArray(), map.ToArray(), findings.ToArray(), discard, discardBytes, truncated) };
        }
        private Task<(IReadOnlyList<LogEntryInfo> Entries, VersionEditInfo? Edit)> ReadAsync(int ordinal, CancellationToken ct) => Task.Run(async () =>
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
            ct = linked.Token;
            await _gate.WaitAsync(ct);
            try
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_cache.TryGetValue(ordinal, out (IReadOnlyList<LogEntryInfo> Entries, VersionEditInfo? Edit) cached)) { _recency.Remove(ordinal); _recency.AddLast(ordinal); return cached; }
                if (ordinal < 0 || ordinal >= Overview.Records.Count) { throw new ArgumentOutOfRangeException(nameof(ordinal)); }
                int index = 0;
                await foreach (InspectedLogRecord record in log.ReadRecordsAsync(ct))
                {
                    if (index++ != ordinal) { continue; }
                    if (record.Entries.Count > 1000000) { throw new NotSupportedException("A batch exceeds the entry limit."); }
                    IReadOnlyList<LogEntryInfo> entries = record.Entries.Select((e, i) => new LogEntryInfo(i, e.Type, e.Key.ToArray(), e.Value.ToArray(), e.Sequence)).ToArray();
                    VersionEditDescription? edit = record.VersionEdit;
                    VersionEditInfo? mapped = edit is null ? null : new(edit.IsSnapshot, edit.Added.Select(f => (f.Level, f.Number, f.SizeBytes)).ToArray(), edit.Removed.Select(f => (f.Level, f.Number)).ToArray(), edit.LogNumber, edit.LastSequence, edit.NextFileNumber, edit.ComparerName, edit.PrefixExtractorName);
                    if (_cache.Count == 64) { int oldest = _recency.First!.Value; _cache.Remove(oldest); _recency.RemoveFirst(); }
                    _cache[ordinal] = (entries, mapped); _recency.AddLast(ordinal); return (entries, mapped);
                }
                throw new IOException("The record is no longer available.");
            }
            finally { _gate.Release(); }
        }, ct);
        public async Task<IReadOnlyList<LogEntryInfo>> ReadEntriesAsync(int recordOrdinal, CancellationToken cancellationToken = default) => (await ReadAsync(recordOrdinal, cancellationToken)).Entries;
        public async Task<VersionEditInfo?> ReadVersionEditAsync(int recordOrdinal, CancellationToken cancellationToken = default) => (await ReadAsync(recordOrdinal, cancellationToken)).Edit;
        public Task<VerifyResult> VerifyAsync(CancellationToken cancellationToken = default) => Task.Run(async () =>
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
            cancellationToken = linked.Token;
            await _gate.WaitAsync(cancellationToken);
            try { ObjectDisposedException.ThrowIf(_disposed, this); return InspectionMapping.Verify(await log.VerifyAsync(cancellationToken)); }
            finally { _gate.Release(); }
        }, cancellationToken);
        public async ValueTask DisposeAsync()
        {
            Task cleanup;
            lock (_lifetime)
            {
                if (_disposeTask is null) { _disposed = true; _lifetime.Cancel(); _disposeTask = CleanupAsync(); }
                cleanup = _disposeTask;
            }
            try { await cleanup.WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (TimeoutException) { _ = cleanup.ContinueWith(t => System.Diagnostics.Trace.TraceError(t.Exception?.ToString()), TaskContinuationOptions.OnlyOnFaulted); }
        }
        private async Task CleanupAsync()
        {
            await _gate.WaitAsync();
            try { await log.DisposeAsync(); access?.Unregister(this); }
            finally { _gate.Release(); }
        }
    }
}
