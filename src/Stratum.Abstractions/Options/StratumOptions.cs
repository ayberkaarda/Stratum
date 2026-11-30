using System.IO.Compression;

namespace Stratum;

/// <summary>
/// Database-wide options. They are validated and frozen when a database is opened.
/// </summary>
/// <remarks>
/// Tuning values may change between sessions. The comparer identity must not change for an existing database;
/// the prefix extractor identity follows the sticky-name rules of the on-disk format.
/// </remarks>
public sealed record StratumOptions
{
    /// <summary>The largest accepted <see cref="MaxBatchBytes"/> value: 64 MiB.</summary>
    internal const int MaxBatchBytesLimit = 64 * 1024 * 1024;

    /// <summary>The largest permitted <see cref="MaxBatchOperations"/> (ADR 0003).</summary>
    internal const int MaxBatchOperationsLimit = 1_000_000;

    /// <summary>The largest accepted <see cref="DataBlockBytes"/> value: 8 MiB.</summary>
    internal const int MaxDataBlockBytes = 8 * 1024 * 1024;

    /// <summary>The largest accepted bloom density in bits per key.</summary>
    internal const int MaxBloomBitsPerKey = 32;

    /// <summary>
    /// Gets a value indicating whether the database is opened read-only. Read-only takes precedence over
    /// <see cref="CreateIfMissing"/>, starts no write workers and performs no write or sync.
    /// </summary>
    public bool ReadOnly { get; init; }

    /// <summary>Gets a value indicating whether a missing database is created on open.</summary>
    public bool CreateIfMissing { get; init; } = true;

    /// <summary>Gets a value indicating whether opening an existing database fails.</summary>
    public bool ErrorIfExists { get; init; }

    /// <summary>
    /// Gets a value indicating whether damage in fully synced log segments fails open. When <see langword="false"/>,
    /// recovery reports and skips the damaged record instead, without the normal batch-prefix guarantee.
    /// </summary>
    public bool ParanoidChecks { get; init; } = true;

    /// <summary>Gets the user-key comparer. Its name is persisted and must match on every later open.</summary>
    public IKeyComparer Comparer { get; init; } = BytewiseKeyComparer.Instance;

    /// <summary>Gets the optional prefix extractor used by prefix blooms and prefix-mode iterators.</summary>
    public IPrefixExtractor? PrefixExtractor { get; init; }

    /// <summary>Gets the default durability mode of writes that do not override it.</summary>
    public SyncMode SyncMode { get; init; } = SyncMode.Interval;

    /// <summary>Gets the target period of the <see cref="SyncMode.Interval"/> timer. Must be positive.</summary>
    public TimeSpan SyncInterval { get; init; } = TimeSpan.FromMilliseconds(100);

    /// <summary>Gets the active MemTable size, in bytes, at which it is sealed and rotated. Must be positive.</summary>
    public long MemTableBytes { get; init; } = 32L * 1024 * 1024;

    /// <summary>Gets the maximum number of admitted, uncompleted write requests. Must be positive.</summary>
    public int WriteQueueCapacity { get; init; } = 1024;

    /// <summary>Gets the byte budget for queued and in-flight copied batches. Must be positive.</summary>
    public long WriteQueueBytes { get; init; } = 64L * 1024 * 1024;

    /// <summary>
    /// Gets the encoded size, in bytes, up to which queued requests are combined into one commit group. Must be
    /// positive and must not exceed <see cref="MaxBatchBytes"/> or <see cref="WriteQueueBytes"/>.
    /// </summary>
    public int GroupCommitBytes { get; init; } = 1024 * 1024;

    /// <summary>Gets the maximum encoded size of one batch, in bytes. Must be in 1..67108864.</summary>
    public int MaxBatchBytes { get; init; } = MaxBatchBytesLimit;

    /// <summary>Gets the maximum number of operations in one batch. Must be in 1..1000000.</summary>
    public int MaxBatchOperations { get; init; } = MaxBatchOperationsLimit;

    /// <summary>Gets the maximum number of sealed MemTables awaiting flush. Must be positive.</summary>
    public int MaxImmutableMemTables { get; init; } = 2;

    /// <summary>
    /// Gets the level-0 file count that triggers compaction. Must be positive and below <see cref="L0SlowdownTrigger"/>.
    /// </summary>
    public int L0CompactionTrigger { get; init; } = 4;

    /// <summary>
    /// Gets the level-0 file count at which each write is delayed once. Must be below <see cref="L0StopTrigger"/>.
    /// </summary>
    public int L0SlowdownTrigger { get; init; } = 8;

    /// <summary>Gets the level-0 file count at which writes stop until compaction makes progress.</summary>
    public int L0StopTrigger { get; init; } = 12;

    /// <summary>
    /// Gets the per-request delay applied during a slowdown. Must not be negative; zero disables the delay.
    /// </summary>
    public TimeSpan WriteSlowdown { get; init; } = TimeSpan.FromMilliseconds(1);

    /// <summary>Gets the target size of a compaction output table, in bytes. Must be positive.</summary>
    public long TargetFileBytes { get; init; } = 32L * 1024 * 1024;

    /// <summary>Gets the target total size of level 1, in bytes. Must be positive.</summary>
    public long Level1Bytes { get; init; } = 256L * 1024 * 1024;

    /// <summary>Gets the size ratio between adjacent levels below level 1. Must be greater than one.</summary>
    public int LevelSizeMultiplier { get; init; } = 10;

    /// <summary>Gets the uncompressed data block size target, in bytes. Must be in 1..8388608.</summary>
    public int DataBlockBytes { get; init; } = 4096;

    /// <summary>Gets the whole-key bloom density in bits per key: 0 disables the key filter, otherwise 1..32.</summary>
    public int BloomBitsPerKey { get; init; } = 10;

    /// <summary>
    /// Gets the prefix bloom density in bits per key: 0 disables the prefix filter, otherwise 1..32. A prefix filter
    /// is built only when <see cref="PrefixExtractor"/> is configured.
    /// </summary>
    public int PrefixBloomBitsPerKey { get; init; } = 10;

    /// <summary>Gets the codec used for new table blocks.</summary>
    public BlockCompression Compression { get; init; } = BlockCompression.Zstd;

    /// <summary>Gets the Zstandard compression level. It must be accepted by the runtime Zstandard codec.</summary>
    public int ZstdLevel { get; init; } = 1;

    /// <summary>Gets the block cache capacity, in bytes. Zero disables insertion.</summary>
    public long BlockCacheBytes { get; init; } = 64L * 1024 * 1024;

    /// <summary>Gets the number of block cache shards. Must be a positive power of two.</summary>
    public int BlockCacheShards { get; init; } = 16;

    /// <summary>Gets the number of retained table readers. Zero disables reader retention.</summary>
    public int TableCacheCapacity { get; init; } = 500;

    /// <summary>Gets the capacity of the bounded drop-oldest event queue. Must be positive.</summary>
    public int EventQueueCapacity { get; init; } = 1024;

    /// <summary>Gets the optional listener that receives engine events serially, off all storage paths.</summary>
    public IEngineEventListener? EventListener { get; init; }

    /// <summary>Gets the low-cardinality database label attached to metrics and events. Must not be empty.</summary>
    public string MetricsLabel { get; init; } = "default";

    /// <summary>
    /// Validates every option against its documented bounds. The engine calls this when a database is opened.
    /// </summary>
    /// <param name="options">The options to validate.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> or its comparer is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A numeric or enumerated option is outside its bounds.</exception>
    /// <exception cref="ArgumentException">Options are inconsistent with each other or an identity name is invalid.</exception>
    internal static void Validate(StratumOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (options.Comparer is null)
        {
            throw new ArgumentNullException(nameof(options), $"{nameof(Comparer)} must not be null.");
        }

        IdentityName.Validate(options.Comparer.Name, nameof(options), $"{nameof(Comparer)}.{nameof(IKeyComparer.Name)}");
        if (options.PrefixExtractor is not null)
        {
            IdentityName.Validate(
                options.PrefixExtractor.Name,
                nameof(options),
                $"{nameof(PrefixExtractor)}.{nameof(IPrefixExtractor.Name)}");
        }

        if (!Enum.IsDefined(options.SyncMode))
        {
            throw OutOfRange(nameof(options), options.SyncMode, $"{nameof(SyncMode)} is not a defined value.");
        }

        if (!Enum.IsDefined(options.Compression))
        {
            throw OutOfRange(nameof(options), options.Compression, $"{nameof(Compression)} is not a defined value.");
        }

        if (options.SyncInterval <= TimeSpan.Zero)
        {
            throw OutOfRange(nameof(options), options.SyncInterval, $"{nameof(SyncInterval)} must be positive.");
        }

        if (options.WriteSlowdown < TimeSpan.Zero)
        {
            throw OutOfRange(nameof(options), options.WriteSlowdown, $"{nameof(WriteSlowdown)} must not be negative.");
        }

        RequirePositive(nameof(options), options.MemTableBytes, nameof(MemTableBytes));
        RequirePositive(nameof(options), options.WriteQueueCapacity, nameof(WriteQueueCapacity));
        RequirePositive(nameof(options), options.WriteQueueBytes, nameof(WriteQueueBytes));
        RequirePositive(nameof(options), options.GroupCommitBytes, nameof(GroupCommitBytes));
        RequireRange(nameof(options), options.MaxBatchBytes, 1, MaxBatchBytesLimit, nameof(MaxBatchBytes));
        RequireRange(nameof(options), options.MaxBatchOperations, 1, MaxBatchOperationsLimit, nameof(MaxBatchOperations));
        RequirePositive(nameof(options), options.MaxImmutableMemTables, nameof(MaxImmutableMemTables));
        RequirePositive(nameof(options), options.L0CompactionTrigger, nameof(L0CompactionTrigger));
        RequirePositive(nameof(options), options.TargetFileBytes, nameof(TargetFileBytes));
        RequirePositive(nameof(options), options.Level1Bytes, nameof(Level1Bytes));
        RequireRange(nameof(options), options.DataBlockBytes, 1, MaxDataBlockBytes, nameof(DataBlockBytes));
        RequireRange(nameof(options), options.BloomBitsPerKey, 0, MaxBloomBitsPerKey, nameof(BloomBitsPerKey));
        RequireRange(nameof(options), options.PrefixBloomBitsPerKey, 0, MaxBloomBitsPerKey, nameof(PrefixBloomBitsPerKey));
        RequireRange(
            nameof(options),
            options.ZstdLevel,
            ZstandardCompressionOptions.MinQuality,
            ZstandardCompressionOptions.MaxQuality,
            nameof(ZstdLevel));
        RequireNonNegative(nameof(options), options.BlockCacheBytes, nameof(BlockCacheBytes));
        RequirePositive(nameof(options), options.BlockCacheShards, nameof(BlockCacheShards));
        RequireNonNegative(nameof(options), options.TableCacheCapacity, nameof(TableCacheCapacity));
        RequirePositive(nameof(options), options.EventQueueCapacity, nameof(EventQueueCapacity));

        if (!int.IsPow2(options.BlockCacheShards))
        {
            throw OutOfRange(nameof(options), options.BlockCacheShards, $"{nameof(BlockCacheShards)} must be a power of two.");
        }

        if (options.LevelSizeMultiplier <= 1)
        {
            throw OutOfRange(nameof(options), options.LevelSizeMultiplier, $"{nameof(LevelSizeMultiplier)} must be greater than one.");
        }

        if (options.GroupCommitBytes > options.MaxBatchBytes)
        {
            throw new ArgumentException(
                $"{nameof(GroupCommitBytes)} must not exceed {nameof(MaxBatchBytes)}.",
                nameof(options));
        }

        if (options.GroupCommitBytes > options.WriteQueueBytes)
        {
            throw new ArgumentException(
                $"{nameof(GroupCommitBytes)} must not exceed {nameof(WriteQueueBytes)}.",
                nameof(options));
        }

        if (options.L0CompactionTrigger >= options.L0SlowdownTrigger
            || options.L0SlowdownTrigger >= options.L0StopTrigger)
        {
            throw new ArgumentException(
                $"Level-0 thresholds must satisfy {nameof(L0CompactionTrigger)} < {nameof(L0SlowdownTrigger)} < {nameof(L0StopTrigger)}.",
                nameof(options));
        }

        if (string.IsNullOrEmpty(options.MetricsLabel))
        {
            throw new ArgumentException($"{nameof(MetricsLabel)} must not be null or empty.", nameof(options));
        }
    }

    private static void RequirePositive(string paramName, long value, string name)
    {
        if (value <= 0)
        {
            throw OutOfRange(paramName, value, $"{name} must be positive.");
        }
    }

    private static void RequireNonNegative(string paramName, long value, string name)
    {
        if (value < 0)
        {
            throw OutOfRange(paramName, value, $"{name} must not be negative.");
        }
    }

    private static void RequireRange(string paramName, int value, int minimum, int maximum, string name)
    {
        if (value < minimum || value > maximum)
        {
            throw OutOfRange(paramName, value, $"{name} must be in {minimum}..{maximum}.");
        }
    }

    private static ArgumentOutOfRangeException OutOfRange(string paramName, object actualValue, string message)
        => new(paramName, actualValue, message);
}
