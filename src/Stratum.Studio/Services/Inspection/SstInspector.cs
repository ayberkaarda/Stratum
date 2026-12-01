using Stratum.Studio.Services.Sessions;

namespace Stratum.Studio.Services.Inspection;

internal sealed class SstInspector(IDatabaseAccess access, IDatabaseSession session) : ISstInspector
{
    private long _nextId;
    public async Task<InspectionOutcome<ISstInspectionSession>> OpenLiveAsync(ulong fileNumber, CancellationToken cancellationToken = default)
    {
        long id = access.SessionId;
        try
        {
            string directory = session.Status.Session?.DirectoryPath ?? throw new SessionClosedException();
            SstSession result = await access.RunAsync(async (db, ct) =>
            {
                FileDescription file = db.DescribeCurrentVersion().Files.FirstOrDefault(f => f.Number == fileNumber) ?? throw new ArgumentOutOfRangeException(nameof(fileNumber));
                string path = Path.Combine(directory, $"{fileNumber:D6}.sst");
                SstInspection table = await db.OpenSstAsync(fileNumber, ct: ct);
                try { return new SstSession(table, Interlocked.Increment(ref _nextId), path, fileNumber, file.Level, access, ct); }
                catch { await table.DisposeAsync(); throw; }
            }, cancellationToken);
            if (id != access.SessionId) { await result.DisposeAsync(); throw new SessionClosedException(); }
            try { access.Register(result); } catch { await result.DisposeAsync(); throw; }
            return new(result, null);
        }
        catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or NotSupportedException or IOException or StratumException or OperationCanceledException or SessionClosedException or ArgumentException) { return new(null, InspectionMapping.Failure(error)); }
    }
    public async Task<InspectionOutcome<ISstInspectionSession>> OpenFileAsync(string path, CancellationToken cancellationToken = default)
    {
        try
        {
            return await Task.Run(async () =>
            {
                SstInspection table = await StratumInspection.OpenSstAsync(path, ct: cancellationToken);
                try { return new InspectionOutcome<ISstInspectionSession>(new SstSession(table, Interlocked.Increment(ref _nextId), path, null, null, null, cancellationToken), null); }
                catch { await table.DisposeAsync(); throw; }
            }, cancellationToken);
        }
        catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or NotSupportedException or IOException or StratumException or OperationCanceledException or ArgumentException) { return new(null, InspectionMapping.Failure(error)); }
    }
    private sealed class SstSession : ISstInspectionSession
    {
        private readonly SstInspection _table;
        private readonly IDatabaseAccess? _access;
        private readonly SemaphoreSlim _gate = new(1, 1);
        private bool _disposed;
        private readonly CancellationTokenSource _lifetime = new();
        private Task? _disposeTask;
        public SstOverview Overview { get; }
        public SstSession(SstInspection table, long id, string path, ulong? number, int? level, IDatabaseAccess? owner, CancellationToken ct)
        {
            _table = table; _access = owner;
            SstProperties p = table.Properties; SstFooter footer = table.Footer; BloomDescription bloom = table.Bloom;
            if (table.Blocks.Count > 1000000 || table.Index.Count > 1000000) { throw new NotSupportedException("The file has more than one million blocks."); }
            SstBlockInfo[] blocks = table.Blocks.Select((b, i) => { ct.ThrowIfCancellationRequested(); return new SstBlockInfo(i, InspectionMapping.Range(b.Handle), b.Kind, b.Compression, b.StoredBytes, b.UncompressedBytes, b.Checksum); }).ToArray();
            Dictionary<ByteRange, int> ordinals = new(blocks.Length);
            foreach (SstBlockInfo block in blocks) { ct.ThrowIfCancellationRequested(); ordinals[block.Handle] = block.Ordinal; }
            SstIndexEntryInfo[] index = table.Index.Select((entry, i) => { ct.ThrowIfCancellationRequested(); return new SstIndexEntryInfo(i, entry.Separator.ToArray(), InspectionMapping.Range(entry.Block), ordinals.GetValueOrDefault(InspectionMapping.Range(entry.Block), -1)); }).ToArray();
            long length = blocks.Length == 0 ? 52 : blocks.Max(b => b.Handle.Offset + b.Handle.Length + 5) + 52;
            static ReadOnlyMemory<byte> UserKey(ReadOnlyMemory<byte> key) => key.Length >= 8 ? key[..^8].ToArray() : key.ToArray();
            string[] required = ["stratum.entries", "stratum.tombstones", "stratum.smallest.key", "stratum.largest.key", "stratum.smallest.seq", "stratum.largest.seq", "stratum.raw.key.bytes", "stratum.raw.value.bytes", "stratum.comparer", "stratum.compressor", "stratum.creation.time.ms", "stratum.data.blocks", "stratum.filter.bits.per.key"];
            Overview = new(id, path, Path.GetFileName(path), number, level, owner is null ? InspectionOrigin.Standalone : InspectionOrigin.LiveFile, length,
                new(footer.FormatVersion, footer.Magic, footer.Magic == 0x5453535441525453, InspectionMapping.Range(footer.Index), InspectionMapping.Range(footer.Metaindex), new(length - 52, 52)),
                new(p.Entries, p.Tombstones, UserKey(p.SmallestInternalKey), UserKey(p.LargestInternalKey), p.SmallestSequence, p.LargestSequence, p.RawKeyBytes, p.RawValueBytes, p.ComparerName, p.CompressorName, p.PrefixExtractorName, p.CreatedAt, p.DataBlocks, p.FilterBitsPerKey, p.RawProperties.Take(4096).Select(pair => new KeyValuePair<string, ReadOnlyMemory<byte>>(pair.Key, pair.Value.ToArray())).ToArray(), required.Count(p.RawProperties.ContainsKey), required.Length), blocks,
                index,
                new(bloom.KeyBits, bloom.KeyProbes, bloom.PrefixBits, bloom.PrefixProbes, bloom.PrefixExtractorName, bloom.KeyBits == 0 || p.Entries == 0 ? null : Math.Pow(1 - Math.Exp(-bloom.KeyProbes * (double)p.Entries / bloom.KeyBits), bloom.KeyProbes)));
        }
        public Task<SstEntryPage> ReadBlockAsync(int blockOrdinal, int maxEntries = 512, CancellationToken cancellationToken = default)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(maxEntries, 1); ArgumentOutOfRangeException.ThrowIfGreaterThan(maxEntries, 65536);
            return Task.Run(async () =>
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
                cancellationToken = linked.Token;
                await _gate.WaitAsync(cancellationToken);
                try
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    SstBlockInfo block = Overview.Blocks[blockOrdinal]; List<SstEntryInfo> entries = new(Math.Min(maxEntries, 512)); bool complete = true;
                    await foreach (InspectedEntry entry in _table.ReadBlockAsync(new((ulong)block.Handle.Offset, (ulong)block.Handle.Length), cancellationToken))
                    { if (entries.Count == maxEntries) { complete = false; break; } entries.Add(new(entries.Count, entry.Key.ToArray(), entry.Value.ToArray(), entry.Sequence, entry.Type)); }
                    return new SstEntryPage(blockOrdinal, entries.ToArray(), complete);
                }
                finally { _gate.Release(); }
            }, cancellationToken);
        }
        public Task<VerifyResult> VerifyAsync(CancellationToken cancellationToken = default) => Task.Run(async () =>
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
            cancellationToken = linked.Token;
            await _gate.WaitAsync(cancellationToken);
            try { ObjectDisposedException.ThrowIf(_disposed, this); return InspectionMapping.Verify(await _table.VerifyAsync(cancellationToken)); }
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
            try { await _table.DisposeAsync(); _access?.Unregister(this); }
            finally { _gate.Release(); }
        }
    }
}
