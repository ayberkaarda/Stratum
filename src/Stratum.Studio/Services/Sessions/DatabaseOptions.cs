using System.IO.Compression;

namespace Stratum.Studio.Services.Sessions;

internal static class DatabaseOptions
{
    public static StratumOptions ToEngine(DatabaseOptionsModel model, OpenMode mode, IEngineEventListener listener) => new()
    {
        CreateIfMissing = mode == OpenMode.CreateNew,
        ErrorIfExists = mode == OpenMode.CreateNew,
        Comparer = BytewiseKeyComparer.Instance,
        EventListener = listener,
        ReadOnly = model.ReadOnly,
        ParanoidChecks = model.ParanoidChecks,
        SyncMode = model.SyncMode,
        SyncInterval = model.SyncInterval,
        MemTableBytes = model.MemTableBytes,
        WriteQueueCapacity = model.WriteQueueCapacity,
        WriteQueueBytes = model.WriteQueueBytes,
        GroupCommitBytes = model.GroupCommitBytes,
        MaxBatchBytes = model.MaxBatchBytes,
        MaxBatchOperations = model.MaxBatchOperations,
        MaxImmutableMemTables = model.MaxImmutableMemTables,
        L0CompactionTrigger = model.L0CompactionTrigger,
        L0SlowdownTrigger = model.L0SlowdownTrigger,
        L0StopTrigger = model.L0StopTrigger,
        WriteSlowdown = model.WriteSlowdown,
        TargetFileBytes = model.TargetFileBytes,
        Level1Bytes = model.Level1Bytes,
        LevelSizeMultiplier = model.LevelSizeMultiplier,
        DataBlockBytes = model.DataBlockBytes,
        BloomBitsPerKey = model.BloomBitsPerKey,
        PrefixBloomBitsPerKey = model.PrefixBloomBitsPerKey,
        Compression = model.Compression,
        ZstdLevel = model.ZstdLevel,
        BlockCacheBytes = model.BlockCacheBytes,
        BlockCacheShards = model.BlockCacheShards,
        TableCacheCapacity = model.TableCacheCapacity,
        EventQueueCapacity = model.EventQueueCapacity,
        MetricsLabel = model.MetricsLabel,
    };

    public static IReadOnlyList<OptionIssue> Validate(DatabaseOptionsModel model)
    {
        Dictionary<string, OptionIssue> issues = new(StringComparer.Ordinal);
        void Check(string name, bool valid, string message)
        {
            if (!valid) { issues.TryAdd(name, new(name, message)); }
        }
        Check(nameof(model.MemTableBytes), model.MemTableBytes > 0, "Must be positive");
        Check(nameof(model.WriteQueueCapacity), model.WriteQueueCapacity > 0, "Must be positive");
        Check(nameof(model.WriteQueueBytes), model.WriteQueueBytes > 0, "Must be positive");
        Check(nameof(model.GroupCommitBytes), model.GroupCommitBytes > 0, "Must be positive");
        Check(nameof(model.MaxImmutableMemTables), model.MaxImmutableMemTables > 0, "Must be positive");
        Check(nameof(model.L0CompactionTrigger), model.L0CompactionTrigger > 0, "Must be positive");
        Check(nameof(model.TargetFileBytes), model.TargetFileBytes > 0, "Must be positive");
        Check(nameof(model.Level1Bytes), model.Level1Bytes > 0, "Must be positive");
        Check(nameof(model.EventQueueCapacity), model.EventQueueCapacity > 0, "Must be positive");
        Check(nameof(model.SyncMode), Enum.IsDefined(model.SyncMode), "Unknown sync mode");
        Check(nameof(model.Compression), Enum.IsDefined(model.Compression), "Unknown compression");
        Check(nameof(model.SyncInterval), model.SyncInterval > TimeSpan.Zero, "Must be positive");
        Check(nameof(model.WriteSlowdown), model.WriteSlowdown >= TimeSpan.Zero, "Must not be negative");
        Check(nameof(model.MaxBatchBytes), model.MaxBatchBytes is > 0 and <= 67108864, "Must be in 1..67108864");
        Check(nameof(model.MaxBatchOperations), model.MaxBatchOperations is > 0 and <= 1000000, "Must be in 1..1000000");
        Check(nameof(model.DataBlockBytes), model.DataBlockBytes is > 0 and <= 8388608, "Must be in 1..8388608");
        Check(nameof(model.BloomBitsPerKey), model.BloomBitsPerKey is >= 0 and <= 32, "Must be in 0..32");
        Check(nameof(model.PrefixBloomBitsPerKey), model.PrefixBloomBitsPerKey is >= 0 and <= 32, "Must be in 0..32");
        Check(nameof(model.ZstdLevel), model.ZstdLevel >= ZstandardCompressionOptions.MinQuality && model.ZstdLevel <= ZstandardCompressionOptions.MaxQuality, "Unsupported compression level");
        Check(nameof(model.BlockCacheBytes), model.BlockCacheBytes >= 0, "Must not be negative");
        Check(nameof(model.TableCacheCapacity), model.TableCacheCapacity >= 0, "Must not be negative");
        Check(nameof(model.BlockCacheShards), int.IsPow2(model.BlockCacheShards), "Must be a power of two");
        Check(nameof(model.LevelSizeMultiplier), model.LevelSizeMultiplier > 1, "Must be greater than one");
        Check(nameof(model.GroupCommitBytes), model.GroupCommitBytes <= model.MaxBatchBytes && model.GroupCommitBytes <= model.WriteQueueBytes, "Must not exceed batch or queue bytes");
        Check(nameof(model.L0CompactionTrigger), model.L0CompactionTrigger < model.L0SlowdownTrigger, "Must be below slowdown trigger");
        Check(nameof(model.L0SlowdownTrigger), model.L0SlowdownTrigger > model.L0CompactionTrigger && model.L0SlowdownTrigger < model.L0StopTrigger, "Must be between compaction and stop triggers");
        Check(nameof(model.L0StopTrigger), model.L0StopTrigger > model.L0SlowdownTrigger, "Must exceed slowdown trigger");
        Check(nameof(model.MetricsLabel), !string.IsNullOrEmpty(model.MetricsLabel), "Must not be empty");
        return issues.Values.ToArray();
    }
}
