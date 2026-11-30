using System.Runtime.CompilerServices;
using Stratum.Engine.IO;
using Stratum.Engine.Primitives.Comparers;
using Stratum.Engine.Version;
using Stratum.Engine.Wal;
using Stratum.Engine.Write;

namespace Stratum.Engine.Diagnostics.Inspection;

internal sealed class SegmentInspection : LogInspection
{
    private readonly IRandomAccessFile _file;
    private readonly string _name;
    private readonly LogKind _kind;
    private readonly long _length;
    private readonly InspectionOptions _options;
    private int _disposed;
    internal IDisposable? Pin { get; set; }
    internal bool IsWalTail { get; set; }

    internal SegmentInspection(IRandomAccessFile file, string name, LogKind kind, InspectionOptions options)
    {
        _file = file;
        _name = name;
        _kind = kind;
        _length = file.Length;
        _options = options;
    }

    public override LogKind Kind { get { RequireAlive(); return _kind; } }
    public override long CapturedLength { get { RequireAlive(); return _length; } }

    public override IAsyncEnumerable<InspectedLogRecord> ReadRecordsAsync(CancellationToken ct = default)
    {
        RequireAlive();
        return Enumerate(ct);
    }

    private async IAsyncEnumerable<InspectedLogRecord> Enumerate([EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        foreach (InspectedLogRecord record in Read(ct))
        {
            yield return record;
        }
    }

    private IEnumerable<InspectedLogRecord> Read(CancellationToken ct)
    {
        using var bounded = new CapturedFile(_file, _length);
        using var reader = new LogReader(bounded, _name, _kind == LogKind.Wal ? LogFormat.WalRecordLimit : 1 << 30);
        InspectedLogRecord? pending = null;
        bool? manifestTorn = null;
        bool manifestHasRecord = false;
        while (true)
        {
            RequireAlive();
            ct.ThrowIfCancellationRequested();
            InspectedLogRecord? next = ReadNext(reader, bounded, ref manifestTorn, ref manifestHasRecord);
            if (pending is not null)
            {
                long end = next?.Offset ?? Math.Min(_length, _file.Length);
                long size = Math.Max(0, end - pending.Offset);
                yield return pending with
                {
                    PhysicalBytes = size,
                    Findings = pending.Findings.Select(f => f with { Length = size }).ToArray(),
                };
            }

            pending = null;
            if (next is null)
            {
                if (_file.Length < _length)
                {
                    yield return Invalid(_file.Length, _length - _file.Length, "file-length-changed", false,
                        ChecksumStatus.NotChecked);
                }

                yield break;
            }

            if (next.TornTail || (IsWalTail && next.Findings.Count != 0))
            {
                long size = Math.Max(0, bounded.Length - next.Offset);
                yield return next with
                {
                    PhysicalBytes = size,
                    Findings = next.Findings.Select(f => f with { Length = size }).ToArray(),
                };
                yield break;
            }

            if (next.Findings.Count != 0)
            {
                pending = next;
            }
            else
            {
                yield return next;
            }
        }
    }

    private InspectedLogRecord? ReadNext(LogReader reader, IRandomAccessFile bounded,
        ref bool? manifestTorn, ref bool manifestHasRecord)
    {
        LogReadResult result = reader.ReadRecord(out ReadOnlySpan<byte> payload);
        if (result == LogReadResult.EndOfFile)
        {
            return null;
        }

        if (result == LogReadResult.Defect)
        {
            string reason = reader.DefectReason!;
            bool checksumMismatch = reason.Contains("checksum", StringComparison.Ordinal);
            bool oversized = reason.Contains("size limit", StringComparison.Ordinal);
            bool torn = false;
            if (_kind == LogKind.Manifest)
            {
                oversized |= ManifestTail.ExceedsRecordLimit(bounded, reader.DefectOffset, 1 << 30);
                manifestTorn ??= !oversized && !ManifestTail.HasCompleteRecordAfter(bounded, reader.DefectOffset);
                torn = manifestTorn.Value;
            }
            else if (IsWalTail)
            {
                torn = reason.Contains("Truncated", StringComparison.Ordinal)
                    || reason.Contains("End of file", StringComparison.Ordinal);
            }

            string code = torn ? "log-torn-tail" : checksumMismatch ? "log-checksum-mismatch"
                : oversized ? "log-record-too-large" : "log-framing-invalid";
            ChecksumStatus checksum = checksumMismatch ? ChecksumStatus.Invalid
                : reason.Contains("Continuation fragment", StringComparison.Ordinal)
                    || reason.Contains("Interrupted partial record", StringComparison.Ordinal)
                    || oversized || reason.Contains("Empty logical record", StringComparison.Ordinal)
                    ? ChecksumStatus.Valid : ChecksumStatus.NotChecked;
            InspectedLogRecord invalid = Invalid(reader.DefectOffset, 0, code, torn, checksum);
            return IsWalTail ? invalid with
            {
                Findings = invalid.Findings.Select(f => f with { Severity = FindingSeverity.Warning }).ToArray(),
            } : invalid;
        }

        long offset = reader.RecordOffset;
        long bytes = PhysicalSize(offset, payload.Length);
        if (_kind == LogKind.Wal)
        {
            if (WriteBatchFormat.Validate(payload, out ulong first, out _) != WriteBatchStatus.Valid)
            {
                return Invalid(offset, bytes, "wal-batch-invalid", false, ChecksumStatus.Valid);
            }

            var entries = new List<InspectedEntry>();
            var batch = new WriteBatchReader(payload);
            while (batch.TryReadNext(out EntryType type, out ReadOnlySpan<byte> key, out ReadOnlySpan<byte> value))
            {
                entries.Add(new(key.ToArray(), value.ToArray(), first + (ulong)entries.Count, type));
            }

            return new(offset, bytes, ChecksumStatus.Valid, false, first, entries.AsReadOnly(), null, []);
        }

        bool firstManifestRecord = !manifestHasRecord;
        manifestHasRecord = true;
        try
        {
            var edit = VersionEdit.Decode(payload, _name, offset);
            if (edit.IsSnapshot != firstManifestRecord)
            {
                return Invalid(offset, bytes, "manifest-edit-invalid", false, ChecksumStatus.Valid);
            }

            edit.ValidateKeyOrder(new InternalKeyComparer(_options.Comparer), _name, offset);
            var description = new VersionEditDescription(edit.IsSnapshot,
                edit.NewFiles.Select(f => f.File.Describe(f.Level)).ToArray(),
                edit.DeletedFiles.Select(f => new RemovedFile(f.Level, f.Number)).ToArray(),
                edit.CompactPointers.Select(p => new CompactionPointer(p.Level, p.InternalKey)).ToArray(),
                edit.LogNumber, edit.LastSequence, edit.NextFileNumber, edit.ComparerName, edit.PrefixExtractorName);
            return new(offset, bytes, ChecksumStatus.Valid, false, null, [], description, []);
        }
        catch (StratumCorruptionException)
        {
            return Invalid(offset, bytes, "manifest-edit-invalid", false, ChecksumStatus.Valid);
        }
    }

    private static long PhysicalSize(long offset, int payload)
    {
        long bytes = 0;
        do
        {
            int left = LogFormat.BlockSize - (int)(offset % LogFormat.BlockSize);
            if (left < LogFormat.HeaderSize)
            {
                offset += left;
                continue;
            }

            int count = Math.Min(payload, left - LogFormat.HeaderSize);
            bytes += LogFormat.HeaderSize + count;
            offset += LogFormat.HeaderSize + count;
            payload -= count;
        } while (payload > 0);

        return bytes;
    }

    private InspectedLogRecord Invalid(long offset, long length, string code, bool torn, ChecksumStatus checksum) =>
        new(offset, length, checksum, torn, null, [], null,
            [new(torn ? FindingSeverity.Warning : FindingSeverity.Error, code, _name, offset, length,
                torn ? "Incomplete record at the captured end." : "Invalid log region.")]);

    public override ValueTask<VerifyReport> VerifyAsync(CancellationToken ct = default)
    {
        RequireAlive();
        var findings = new List<InspectionFinding>();
        long traversed = 0;
        long? firstDefect = null;
        ulong previous = 0;
        bool complete = true;
        try
        {
            foreach (InspectedLogRecord record in Read(ct))
            {
                traversed = Math.Min(_length, record.Offset + record.PhysicalBytes);
                findings.AddRange(record.Findings);
                if (record.Findings.Count != 0)
                {
                    firstDefect ??= record.Offset;
                }

                if (record.FirstSequence is { } sequence)
                {
                    if (sequence <= previous)
                    {
                        findings.Add(new(FindingSeverity.Error, "wal-sequence-regression", _name, record.Offset,
                            record.PhysicalBytes, "Batch sequence ranges overlap or regress."));
                        firstDefect ??= record.Offset;
                    }

                    previous = sequence + (ulong)record.Entries.Count - 1;
                }
            }

            traversed = Math.Min(_length, _file.Length);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            complete = false;
            findings.Add(new(FindingSeverity.Warning, "traversal-incomplete", _name, traversed, 0,
                "Log traversal was canceled."));
        }

        return ValueTask.FromResult(new VerifyReport(complete,
            !findings.Any(f => f.Severity == FindingSeverity.Error), 1, traversed,
            _kind == LogKind.Wal && firstDefect is { } start ? _length - start : 0,
            findings.OrderBy(f => f.Offset).ToArray()));
    }

    public override ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            try { _file.Dispose(); }
            finally { Pin?.Dispose(); }
        }

        return ValueTask.CompletedTask;
    }

    private void RequireAlive() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    private sealed class CapturedFile(IRandomAccessFile file, long length) : IRandomAccessFile
    {
        public long Length => Math.Min(length, file.Length);
        public int Read(Span<byte> destination, long offset) => offset >= length ? 0
            : file.Read(destination[..(int)Math.Min(destination.Length, length - offset)], offset);
        // This bounded view borrows the handle; its inspection owns the lifetime.
        public void Dispose() => GC.KeepAlive(file);
        public void Write(ReadOnlySpan<byte> source, long offset) => throw new InvalidOperationException("Read-only handle.");
        public void SetLength(long length) => throw new InvalidOperationException("Read-only handle.");
        public void FlushToDisk() => throw new InvalidOperationException("Read-only handle.");
    }
}
