using System.Buffers;
using Stratum.Engine.IO;
using Stratum.Engine.Primitives;
using Stratum.Engine.Read;
using Stratum.Engine.SSTable;
using Stratum.Engine.Version;

namespace Stratum.Engine.Compaction;

/// <summary>
/// Executes one <see cref="CompactionPlan"/> (ARCHITECTURE.md 7, 8.2 and 8.3): a trivial move, or a merge of every
/// input with snapshot and tombstone retention into outputs cut at the target size and at grandparent overlap, made
/// durable and installed with a single manifest edit.
/// </summary>
internal static class CompactionJob
{
    /// <summary>Runs the plan and installs its edit.</summary>
    /// <param name="context">The job context.</param>
    /// <param name="version">The referenced version the plan was picked from.</param>
    /// <param name="plan">The plan.</param>
    /// <param name="boundary">The retention boundary captured with the plan.</param>
    /// <param name="maxGrandparentOverlapBytes">The grandparent overlap that cuts an output early.</param>
    /// <param name="ct">Checked during the merge and once more before the installation; never after it.</param>
    /// <returns>The installed outputs at the output level.</returns>
    /// <remarks>Every pending output number is released before this method returns or throws; an output of a failed
    /// or canceled job stays unreferenced for obsolete-file collection.</remarks>
    public static IReadOnlyList<FileMetadata> Execute(BackgroundJobContext context, LsmVersion version,
        CompactionPlan plan, ulong boundary, long maxGrandparentOverlapBytes, CancellationToken ct)
    {
        var edit = new VersionEdit();
        foreach (FileMetadata file in plan.Inputs)
        {
            edit.AddDeletedFile(plan.Level, file.Number);
        }

        foreach (FileMetadata file in plan.NextLevelInputs)
        {
            edit.AddDeletedFile(plan.OutputLevel, file.Number);
        }

        edit.SetCompactPointer(plan.Level, plan.CompactPointer.Span);
        if (plan.IsTrivialMove)
        {
            FileMetadata moved = plan.Inputs[0];
            edit.AddNewFile(plan.OutputLevel, moved);
            ct.ThrowIfCancellationRequested();
            context.Versions.LogAndApply(edit, null);
            return [moved];
        }

        var pending = new List<ulong>();
        try
        {
            List<FileMetadata> outputs = Merge(context, version, plan, boundary, maxGrandparentOverlapBytes, pending, ct);
            if (outputs.Count > 0)
            {
                context.FileSystem.SyncDirectory(context.Directory);
            }

            foreach (FileMetadata output in outputs)
            {
                edit.AddNewFile(plan.OutputLevel, output);
            }

            ct.ThrowIfCancellationRequested();
            context.Versions.LogAndApply(edit, null);
            return outputs;
        }
        finally
        {
            foreach (ulong number in pending)
            {
                context.Versions.ReleasePendingFileNumber(number);
            }
        }
    }

    private static List<FileMetadata> Merge(BackgroundJobContext context, LsmVersion version, CompactionPlan plan,
        ulong boundary, long maxGrandparentOverlapBytes, List<ulong> pending, CancellationToken ct)
    {
        var outputs = new List<FileMetadata>();
        var writer = new OutputWriter(context, pending, outputs);
        byte[] runKey = ArrayPool<byte>.Shared.Rent(256);
        byte[] internalKey = ArrayPool<byte>.Shared.Rent(256);
        MergingIterator? merged = null;
        try
        {
            merged = OpenInputs(context, plan);
            IKeyComparer userComparer = context.Comparer.UserComparer;
            IReadOnlyList<FileMetadata> grandparents = plan.Grandparents;
            long targetBytes = context.Options.TargetFileBytes;
            int grandparentIndex = 0;
            long overlappedBytes = 0;
            int runKeyLength = 0;
            bool hasRun = false;
            bool keptAtOrBelowBoundary = false;
            int sinceCheck = 0;
            for (merged.SeekToFirst(); merged.IsValid; merged.Next())
            {
                if (++sinceCheck == FlushJob.CancellationCheckInterval)
                {
                    sinceCheck = 0;
                    ct.ThrowIfCancellationRequested();
                }

                ReadOnlySpan<byte> userKey = merged.UserKey;
                if (!hasRun || userComparer.Compare(userKey, runKey.AsSpan(0, runKeyLength)) != 0)
                {
                    // A new user-key run: the only place where an output may be cut, so a run is never split.
                    while (grandparentIndex < grandparents.Count
                        && userComparer.Compare(userKey, grandparents[grandparentIndex].LargestUserKey) > 0)
                    {
                        if (writer.IsOpen)
                        {
                            overlappedBytes += grandparents[grandparentIndex].Size;
                        }

                        grandparentIndex++;
                    }

                    if (writer.IsOpen && (writer.EstimatedFileSize >= targetBytes || overlappedBytes > maxGrandparentOverlapBytes))
                    {
                        writer.Finish();
                    }

                    if (!writer.IsOpen)
                    {
                        overlappedBytes = 0;
                    }

                    if (userKey.Length > runKey.Length)
                    {
                        ArrayPool<byte>.Shared.Return(runKey);
                        runKey = ArrayPool<byte>.Shared.Rent(userKey.Length);
                    }

                    userKey.CopyTo(runKey);
                    runKeyLength = userKey.Length;
                    hasRun = true;
                    keptAtOrBelowBoundary = false;
                }

                ulong trailer = merged.Trailer;
                if (InternalKey.GetSequence(trailer) <= boundary)
                {
                    if (keptAtOrBelowBoundary)
                    {
                        continue;
                    }

                    keptAtOrBelowBoundary = true;
                    if (InternalKey.GetEntryType(trailer) == EntryType.Delete
                        && !DeeperLevelMayContain(version, plan.OutputLevel, userKey))
                    {
                        continue;
                    }
                }

                int length = InternalKey.GetEncodedLength(userKey.Length);
                if (length > internalKey.Length)
                {
                    ArrayPool<byte>.Shared.Return(internalKey);
                    internalKey = ArrayPool<byte>.Shared.Rent(length);
                }

                InternalKey.Encode(internalKey, userKey, trailer);
                writer.Add(internalKey.AsSpan(0, length), merged.Value);
            }

            if (writer.IsOpen)
            {
                writer.Finish();
            }

            return outputs;
        }
        finally
        {
            writer.Dispose();
            merged?.Dispose();
            ArrayPool<byte>.Shared.Return(runKey);
            ArrayPool<byte>.Shared.Return(internalKey);
        }
    }

    private static MergingIterator OpenInputs(BackgroundJobContext context, CompactionPlan plan)
    {
        var children = new List<IInternalIterator>(plan.Inputs.Count + plan.NextLevelInputs.Count);
        try
        {
            foreach (FileMetadata file in plan.Inputs)
            {
                children.Add(new TableInternalIterator(context.TableCache.Borrow(file.Number), fillCache: false));
            }

            foreach (FileMetadata file in plan.NextLevelInputs)
            {
                children.Add(new TableInternalIterator(context.TableCache.Borrow(file.Number), fillCache: false));
            }

            return new MergingIterator(context.Comparer, children);
        }
        catch
        {
            foreach (IInternalIterator child in children)
            {
                child.Dispose();
            }

            throw;
        }
    }

    private static bool DeeperLevelMayContain(LsmVersion version, int outputLevel, ReadOnlySpan<byte> userKey)
    {
        for (int level = outputLevel + 1; level <= LsmVersion.MaxLevel; level++)
        {
            if (version.LevelMayContainKey(level, userKey))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Opens outputs lazily under reserved pending numbers and finishes them into metadata.</summary>
    private sealed class OutputWriter(BackgroundJobContext context, List<ulong> pending, List<FileMetadata> outputs)
        : IDisposable
    {
        private readonly TableBuilderOptions _options =
            TableBuilderOptions.From(context.Options, context.TimeProvider.GetUtcNow());
        private IRandomAccessFile? _file;
        private TableBuilder? _builder;
        private ulong _number;

        public bool IsOpen => _builder is not null;

        public long EstimatedFileSize => _builder?.EstimatedFileSize ?? 0;

        public void Add(ReadOnlySpan<byte> internalKey, ReadOnlySpan<byte> value)
        {
            if (_builder is null)
            {
                Open();
            }

            _builder!.Add(internalKey, value);
        }

        public void Finish()
        {
            TableBuildResult result = _builder!.Finish();
            Dispose();
            outputs.Add(new FileMetadata(_number, result.FileSize, result.SmallestKey, result.LargestKey,
                result.SmallestSequence, result.LargestSequence));
        }

        public void Dispose()
        {
            _builder?.Dispose();
            _builder = null;
            _file?.Dispose();
            _file = null;
        }

        private void Open()
        {
            _number = context.Versions.AllocatePendingFileNumber();
            pending.Add(_number);
            string name = DatabaseFileNames.Table((long)_number);
            _file = context.FileSystem.CreateFile(Path.Combine(context.Directory, name));
            _builder = new TableBuilder(_file, name, _options);
        }
    }
}
