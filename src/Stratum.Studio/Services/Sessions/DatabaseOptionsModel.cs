namespace Stratum.Studio.Services.Sessions;

/// <summary>
/// The open-time options the Studio lets the user edit, one property per <c>StratumOptions</c>
/// property of the same name. Defaults equal the engine defaults; the session service maps the model
/// to engine options. The comparer is always the bytewise comparer and no prefix extractor is
/// configured, because the Studio cannot load user code; persisted names are reported by
/// <see cref="DirectoryProbe"/>. Creation flags follow <see cref="OpenMode"/>.
/// </summary>
internal sealed record DatabaseOptionsModel
{
    /// <summary>Gets the engine defaults.</summary>
    public static DatabaseOptionsModel Default { get; } = new();

    /// <summary>Gets a value indicating whether the database opens without write workers.</summary>
    public bool ReadOnly { get; init; }

    /// <summary>Gets a value indicating whether recovery treats every inconsistency as an error.</summary>
    public bool ParanoidChecks { get; init; } = true;

    /// <summary>Gets the WAL sync policy.</summary>
    public SyncMode SyncMode { get; init; } = SyncMode.Interval;

    /// <summary>Gets the WAL sync interval for <see cref="SyncMode.Interval"/>.</summary>
    public TimeSpan SyncInterval { get; init; } = TimeSpan.FromMilliseconds(100);

    /// <summary>Gets the active MemTable budget in bytes.</summary>
    public long MemTableBytes { get; init; } = 32L * 1024 * 1024;

    /// <summary>Gets the write queue request capacity.</summary>
    public int WriteQueueCapacity { get; init; } = 1024;

    /// <summary>Gets the write queue admission budget in bytes.</summary>
    public long WriteQueueBytes { get; init; } = 64L * 1024 * 1024;

    /// <summary>Gets the group commit size in bytes.</summary>
    public int GroupCommitBytes { get; init; } = 1024 * 1024;

    /// <summary>Gets the largest accepted batch in bytes.</summary>
    public int MaxBatchBytes { get; init; } = 64 * 1024 * 1024;

    /// <summary>Gets the largest accepted batch in operations.</summary>
    public int MaxBatchOperations { get; init; } = 1_000_000;

    /// <summary>Gets the number of immutable MemTables allowed to wait for flush.</summary>
    public int MaxImmutableMemTables { get; init; } = 2;

    /// <summary>Gets the L0 file count that triggers compaction.</summary>
    public int L0CompactionTrigger { get; init; } = 4;

    /// <summary>Gets the L0 file count that slows writes.</summary>
    public int L0SlowdownTrigger { get; init; } = 8;

    /// <summary>Gets the L0 file count that stops writes.</summary>
    public int L0StopTrigger { get; init; } = 12;

    /// <summary>Gets the per-write delay while writes are slowed.</summary>
    public TimeSpan WriteSlowdown { get; init; } = TimeSpan.FromMilliseconds(1);

    /// <summary>Gets the target table file size in bytes.</summary>
    public long TargetFileBytes { get; init; } = 32L * 1024 * 1024;

    /// <summary>Gets the L1 size target in bytes.</summary>
    public long Level1Bytes { get; init; } = 256L * 1024 * 1024;

    /// <summary>Gets the size ratio between adjacent levels.</summary>
    public int LevelSizeMultiplier { get; init; } = 10;

    /// <summary>Gets the data block size in bytes.</summary>
    public int DataBlockBytes { get; init; } = 4096;

    /// <summary>Gets the whole-key bloom density.</summary>
    public int BloomBitsPerKey { get; init; } = 10;

    /// <summary>Gets the prefix bloom density.</summary>
    public int PrefixBloomBitsPerKey { get; init; } = 10;

    /// <summary>Gets the block compression codec.</summary>
    public BlockCompression Compression { get; init; } = BlockCompression.Zstd;

    /// <summary>Gets the Zstandard level.</summary>
    public int ZstdLevel { get; init; } = 1;

    /// <summary>Gets the block cache capacity in bytes.</summary>
    public long BlockCacheBytes { get; init; } = 64L * 1024 * 1024;

    /// <summary>Gets the block cache shard count.</summary>
    public int BlockCacheShards { get; init; } = 16;

    /// <summary>Gets the table cache capacity.</summary>
    public int TableCacheCapacity { get; init; } = 500;

    /// <summary>Gets the engine event queue capacity.</summary>
    public int EventQueueCapacity { get; init; } = 1024;

    /// <summary>Gets the low-cardinality label attached to metrics and events.</summary>
    public string MetricsLabel { get; init; } = "default";
}
