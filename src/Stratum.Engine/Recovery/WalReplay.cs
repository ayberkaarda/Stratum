using System.Globalization;
using Stratum.Engine.IO;
using Stratum.Engine.MemTable;
using Stratum.Engine.Primitives;
using Stratum.Engine.Wal;
using Stratum.Engine.Write;

namespace Stratum.Engine.Recovery;

/// <summary>
/// Replays WAL segments into a MemTable under the recovery policy of FORMAT 5.4 and ARCHITECTURE 9 steps 3 to 5.
/// </summary>
/// <remarks>
/// <para>
/// Every record passes log framing and then the complete payload validation of FORMAT 6.3 before any entry is applied.
/// Across all segments, the first sequence of a record must exceed the last accepted sequence; a violation is mid-log
/// corruption in earlier segments that fails replay with <see cref="StratumOptions.ParanoidChecks"/> and is reported and skipped
/// otherwise.
/// </para>
/// <para>
/// In the highest-numbered segment the first framing or validation defect ends replay regardless of
/// <see cref="StratumOptions.ParanoidChecks"/>: the defective record and every later byte are discarded and, for a
/// writable open, the segment is truncated at the defect and flushed. A writable open also flushes the last segment
/// without a defect, because it may hold replayed records that were never synced. A defect in an earlier segment is
/// media corruption: it fails replay with <see cref="StratumOptions.ParanoidChecks"/>; otherwise the dropped range up
/// to the next accepted record is reported and the reader resynchronizes. Read-only replay applies the same cutoffs
/// in memory and never modifies a file.
/// </para>
/// </remarks>
internal static class WalReplay
{
    /// <summary>Replays the given segments in ascending number order.</summary>
    /// <param name="fileSystem">The file system.</param>
    /// <param name="directory">The full database directory path.</param>
    /// <param name="segments">The segments in ascending number order, with distinct numbers.</param>
    /// <param name="writable">True when the last segment may be truncated and flushed.</param>
    /// <param name="paranoidChecks">True when damage outside the last segment fails replay.</param>
    /// <param name="table">The MemTable that receives the accepted records.</param>
    /// <param name="findings">Receives the findings in file order.</param>
    /// <returns>The last accepted sequence, or 0 when no record was accepted.</returns>
    /// <exception cref="StratumCorruptionException">Damage that the policy does not tolerate.</exception>
    public static ulong Run(
        IFileSystem fileSystem,
        string directory,
        IReadOnlyList<WalSegment> segments,
        bool writable,
        bool paranoidChecks,
        SkipListMemTable table,
        List<WalRecoveryFinding> findings)
    {
        ulong lastSequence = 0;
        for (int index = 0; index < segments.Count; index++)
        {
            bool last = index == segments.Count - 1;
            string name = segments[index].FileName;
            using IRandomAccessFile file = fileSystem.OpenFile(Path.Combine(directory, name), writable: writable && last);
            ReplaySegment(file, name, last, writable && last, paranoidChecks, table, findings, ref lastSequence);
        }

        return lastSequence;
    }

    private static void ReplaySegment(
        IRandomAccessFile file,
        string name,
        bool last,
        bool writable,
        bool paranoidChecks,
        SkipListMemTable table,
        List<WalRecoveryFinding> findings,
        ref ulong lastSequence)
    {
        long fileLength = file.Length;
        using var reader = new LogReader(file, name);
        long droppedOffset = -1;
        string droppedReason = string.Empty;
        while (true)
        {
            LogReadResult result = reader.ReadRecord(out ReadOnlySpan<byte> record);
            if (result == LogReadResult.EndOfFile)
            {
                if (droppedOffset >= 0)
                {
                    findings.Add(new WalRecoveryFinding(name, droppedOffset, fileLength - droppedOffset, droppedReason,
                        false));
                }

                break;
            }

            long offset;
            string reason;
            if (result == LogReadResult.Record)
            {
                offset = reader.RecordOffset;
                WriteBatchStatus status = WriteBatchFormat.Validate(record, out ulong firstSequence, out uint count);
                if (status != WriteBatchStatus.Valid)
                {
                    reason = "invalid record payload: " + WriteBatchFormat.Describe(status);
                }
                else if (firstSequence > lastSequence)
                {
                    if (droppedOffset >= 0)
                    {
                        findings.Add(new WalRecoveryFinding(name, droppedOffset, offset - droppedOffset, droppedReason,
                            false));
                        droppedOffset = -1;
                    }

                    Apply(table, record, firstSequence, count);
                    lastSequence = firstSequence + count - 1;
                    continue;
                }
                else
                {
                    reason = string.Create(CultureInfo.InvariantCulture,
                        $"first sequence {firstSequence} does not exceed the last accepted sequence {lastSequence}");
                }
            }
            else
            {
                offset = reader.DefectOffset;
                reason = reader.DefectReason ?? "framing defect";
            }

            if (last)
            {
                if (droppedOffset >= 0)
                {
                    findings.Add(new WalRecoveryFinding(name, droppedOffset, offset - droppedOffset, droppedReason,
                        false));
                }

                if (writable)
                {
                    file.SetLength(offset);
                }

                findings.Add(new WalRecoveryFinding(name, offset, fileLength - offset, reason, writable));
                break;
            }

            if (paranoidChecks)
            {
                throw Corruption(name, offset, reason);
            }

            if (droppedOffset < 0)
            {
                droppedOffset = offset;
                droppedReason = reason;
            }
        }

        if (writable)
        {
            file.FlushToDisk();
        }
    }

    private static void Apply(SkipListMemTable table, ReadOnlySpan<byte> record, ulong firstSequence, uint count)
    {
        table.Reserve((int)count, record.Length);
        var reader = new WriteBatchReader(record);
        ulong sequence = firstSequence;
        while (reader.TryReadNext(out EntryType type, out ReadOnlySpan<byte> key, out ReadOnlySpan<byte> value))
        {
            table.Add(sequence++, type, key, value);
        }
    }

    private static StratumCorruptionException Corruption(string name, long offset, string reason) => new(
        string.Create(CultureInfo.InvariantCulture, $"WAL segment {name} is corrupt at offset {offset}: {reason}."),
        name,
        offset);
}

/// <summary>A write-ahead log segment found in the database directory.</summary>
/// <param name="Number">The parsed file number.</param>
/// <param name="FileName">The name as it appears in the directory, which may use more than six digits.</param>
internal readonly record struct WalSegment(long Number, string FileName);
