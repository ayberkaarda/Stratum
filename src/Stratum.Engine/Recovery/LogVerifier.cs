using System.Globalization;
using Stratum.Engine.IO;
using Stratum.Engine.Version;
using Stratum.Engine.Wal;
using Stratum.Engine.Write;

namespace Stratum.Engine.Recovery;

/// <summary>The outcome of traversing one write-ahead log segment.</summary>
/// <param name="DiscardedBytes">The bytes a recovery of this segment as the newest one would discard: from the first
/// defect to the captured end; 0 for an earlier segment.</param>
/// <param name="Complete">False when the traversal was canceled.</param>
/// <param name="LastSequence">The last accepted sequence after this segment.</param>
internal readonly record struct WalTraversal(long DiscardedBytes, bool Complete, ulong LastSequence);

/// <summary>
/// Traverses write-ahead log segments and manifests with the frozen <see cref="LogReader"/>, turning every defect
/// into a finding instead of failing (FORMAT 5, 6 and 7). Reads never go beyond the given file's length, and record
/// assembly is bounded by the record limit of the log kind.
/// </summary>
internal static class LogVerifier
{
    /// <summary>The manifest record limit (FORMAT 10).</summary>
    public const int ManifestRecordLimit = 1024 * 1024 * 1024;

    /// <summary>
    /// Traverses one segment with the replay rules of ARCHITECTURE 9 steps 3 to 5. In the newest segment of a
    /// recovery (<paramref name="tail"/>) the first defect ends the traversal and every later byte counts as
    /// discarded: a framing defect there is an expected crash artifact (a warning), a complete record with an invalid
    /// payload or sequence is an error. In any other segment every defect is an error and the traversal resumes at
    /// the next valid record.
    /// </summary>
    /// <param name="file">The segment, ending at its captured length.</param>
    /// <param name="name">The relative segment name.</param>
    /// <param name="tail">True for the newest segment of a recovery.</param>
    /// <param name="lastSequence">The last sequence accepted by earlier segments, 0 for the first.</param>
    /// <param name="findings">Receives the findings.</param>
    /// <param name="ct">Checked between records.</param>
    /// <returns>The traversal outcome.</returns>
    public static WalTraversal VerifyWal(IRandomAccessFile file, string name, bool tail, ulong lastSequence,
        FindingList findings, CancellationToken ct)
    {
        long length = file.Length;
        using var reader = new LogReader(file, name);
        bool segmentHasRecord = false;
        var pending = new PendingDefect(findings, name);
        while (true)
        {
            if (ct.IsCancellationRequested)
            {
                pending.Close(length);
                return new WalTraversal(0, false, lastSequence);
            }

            LogReadResult result = reader.ReadRecord(out ReadOnlySpan<byte> record);
            if (result == LogReadResult.EndOfFile)
            {
                pending.Close(length);
                return new WalTraversal(0, true, lastSequence);
            }

            long offset;
            string code;
            string message;
            bool framing = false;
            bool torn = false;
            if (result == LogReadResult.Record)
            {
                offset = reader.RecordOffset;
                WriteBatchStatus status = WriteBatchFormat.Validate(record, out ulong first, out uint count);
                if (status != WriteBatchStatus.Valid)
                {
                    code = FindingCodes.WalBatchInvalid;
                    message = "The record payload is not a valid batch: " + WriteBatchFormat.Describe(status) + ".";
                }
                else if (first <= lastSequence)
                {
                    code = segmentHasRecord ? FindingCodes.WalSequenceRegression : FindingCodes.WalSequenceGap;
                    message = string.Create(CultureInfo.InvariantCulture,
                        $"The first sequence {first} does not exceed the last accepted sequence {lastSequence}.");
                }
                else
                {
                    pending.Close(offset);
                    lastSequence = first + count - 1;
                    segmentHasRecord = true;
                    continue;
                }
            }
            else
            {
                offset = reader.DefectOffset;
                message = reader.DefectReason ?? "Framing defect.";
                code = Classify(message, out torn);
                framing = true;
            }

            pending.Close(offset);
            if (tail)
            {
                if (torn)
                {
                    code = FindingCodes.LogTornTail;
                }

                findings.Add(framing ? FindingSeverity.Warning : FindingSeverity.Error, code, name, offset,
                    length - offset, message + " Recovery discards the rest of the segment.");
                return new WalTraversal(length - offset, true, lastSequence);
            }

            pending.Open(torn ? FindingCodes.LogFramingInvalid : code, offset, message);
        }
    }

    /// <summary>
    /// Traverses a manifest and replays its edits leniently into a <see cref="ManifestState"/> (FORMAT 5.4 and 7). A
    /// defect with no complete valid record after it is a torn tail (a warning); any other defect is an error.
    /// </summary>
    /// <param name="file">The manifest, ending at its captured length.</param>
    /// <param name="name">The relative manifest name.</param>
    /// <param name="options">The configured identities.</param>
    /// <param name="findings">Receives the findings.</param>
    /// <param name="ct">Checked between records.</param>
    /// <param name="complete">False when the traversal was canceled.</param>
    /// <returns>The replayed state.</returns>
    public static ManifestState VerifyManifest(IRandomAccessFile file, string name, StratumOptions options,
        FindingList findings, CancellationToken ct, out bool complete)
    {
        var state = new ManifestState(options, name, findings);
        long length = file.Length;
        var defects = new List<(long Offset, string Code, string Message)>();
        bool recordAfterDefect = false;
        bool oversized = false;
        complete = true;
        using (var reader = new LogReader(file, name, ManifestRecordLimit))
        {
            while (true)
            {
                if (ct.IsCancellationRequested)
                {
                    complete = false;
                    break;
                }

                LogReadResult result;
                ReadOnlySpan<byte> record;
                try
                {
                    result = reader.ReadRecord(out record);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    // Edits replayed so far still bound the watermarks; the rest of the file is unknown.
                    complete = false;
                    state.ReferencesComplete = false;
                    findings.Error(FindingCodes.TraversalIncomplete, name, 0, 0, "The file could not be read: " + error.Message);
                    break;
                }

                if (result == LogReadResult.EndOfFile)
                {
                    break;
                }

                if (result == LogReadResult.Defect)
                {
                    string message = reader.DefectReason ?? "Framing defect.";
                    string code = Classify(message, out bool torn);
                    if (ManifestTail.ExceedsRecordLimit(file, reader.DefectOffset, ManifestRecordLimit))
                    {
                        code = FindingCodes.LogRecordTooLarge;
                        oversized = true;
                    }
                    else if (torn)
                    {
                        code = FindingCodes.LogFramingInvalid;
                    }

                    defects.Add((reader.DefectOffset, code, message));
                    continue;
                }

                recordAfterDefect |= defects.Count != 0;
                VersionEdit edit;
                try
                {
                    edit = VersionEdit.Decode(record, name, reader.RecordOffset);
                }
                catch (StratumCorruptionException error)
                {
                    state.ReferencesComplete = false;
                    findings.Error(FindingCodes.ManifestEditInvalid, name, error.Offset ?? reader.RecordOffset,
                        0, error.Message);
                    continue;
                }

                state.Apply(edit, reader.RecordOffset);
            }
        }

        if (defects.Count != 0)
        {
            long first = defects[0].Offset;
            if (complete && !recordAfterDefect && !oversized && !ManifestTail.HasCompleteRecordAfter(file, first))
            {
                findings.Warning(FindingCodes.LogTornTail, name, first, length - first,
                    defects[0].Message + " The incomplete final edit is ignored.");
            }
            else
            {
                state.ReferencesComplete = false;
                for (int i = 0; i < defects.Count; i++)
                {
                    long end = i + 1 < defects.Count ? defects[i + 1].Offset : length;
                    findings.Error(defects[i].Code, name, defects[i].Offset, Math.Max(0, end - defects[i].Offset),
                        defects[i].Message);
                }
            }
        }

        if (complete)
        {
            state.Finish();
        }

        return state;
    }

    /// <summary>Maps a <see cref="LogReader"/> defect reason to its finding code.</summary>
    /// <param name="reason">The defect reason.</param>
    /// <param name="torn">True when the defect is an incomplete record at the end of the file.</param>
    /// <returns>The code.</returns>
    internal static string Classify(string reason, out bool torn)
    {
        torn = false;
        if (reason.Contains("checksum", StringComparison.OrdinalIgnoreCase))
        {
            return FindingCodes.LogChecksumMismatch;
        }

        if (reason.Contains("size limit", StringComparison.OrdinalIgnoreCase))
        {
            return FindingCodes.LogRecordTooLarge;
        }

        if (reason.Contains("Truncated fragment", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("End of file", StringComparison.OrdinalIgnoreCase))
        {
            torn = true;
            return FindingCodes.LogTornTail;
        }

        return FindingCodes.LogFramingInvalid;
    }

    /// <summary>An error whose skipped range ends where the next record or defect starts.</summary>
    private struct PendingDefect(FindingList findings, string name)
    {
        private string? _code;
        private long _offset;
        private string _message = string.Empty;

        public void Open(string code, long offset, string message)
        {
            _code = code;
            _offset = offset;
            _message = message;
        }

        public void Close(long end)
        {
            if (_code is not null)
            {
                findings.Error(_code, name, _offset, Math.Max(0, end - _offset), _message);
                _code = null;
            }
        }
    }
}
