using System.Buffers;
using System.IO.Compression;

namespace Stratum.Engine.Tests.Abstractions;

public sealed class StratumOptionsTests
{
    [Fact]
    public void Defaults_MatchTheDocumentedContract()
    {
        StratumOptions options = new();

        Assert.False(options.ReadOnly);
        Assert.True(options.CreateIfMissing);
        Assert.False(options.ErrorIfExists);
        Assert.True(options.ParanoidChecks);
        Assert.Same(BytewiseKeyComparer.Instance, options.Comparer);
        Assert.Null(options.PrefixExtractor);
        Assert.Equal(SyncMode.Interval, options.SyncMode);
        Assert.Equal(TimeSpan.FromMilliseconds(100), options.SyncInterval);
        Assert.Equal(32L * 1024 * 1024, options.MemTableBytes);
        Assert.Equal(1024, options.WriteQueueCapacity);
        Assert.Equal(64L * 1024 * 1024, options.WriteQueueBytes);
        Assert.Equal(1024 * 1024, options.GroupCommitBytes);
        Assert.Equal(64 * 1024 * 1024, options.MaxBatchBytes);
        Assert.Equal(1_000_000, options.MaxBatchOperations);
        Assert.Equal(2, options.MaxImmutableMemTables);
        Assert.Equal(4, options.L0CompactionTrigger);
        Assert.Equal(8, options.L0SlowdownTrigger);
        Assert.Equal(12, options.L0StopTrigger);
        Assert.Equal(TimeSpan.FromMilliseconds(1), options.WriteSlowdown);
        Assert.Equal(32L * 1024 * 1024, options.TargetFileBytes);
        Assert.Equal(256L * 1024 * 1024, options.Level1Bytes);
        Assert.Equal(10, options.LevelSizeMultiplier);
        Assert.Equal(4096, options.DataBlockBytes);
        Assert.Equal(10, options.BloomBitsPerKey);
        Assert.Equal(10, options.PrefixBloomBitsPerKey);
        Assert.Equal(BlockCompression.Zstd, options.Compression);
        Assert.Equal(1, options.ZstdLevel);
        Assert.Equal(64L * 1024 * 1024, options.BlockCacheBytes);
        Assert.Equal(16, options.BlockCacheShards);
        Assert.Equal(500, options.TableCacheCapacity);
        Assert.Equal(1024, options.EventQueueCapacity);
        Assert.Null(options.EventListener);
        Assert.Equal("default", options.MetricsLabel);
    }

    [Fact]
    public void Validate_AcceptsDefaults()
    {
        StratumOptions.Validate(new StratumOptions());
    }

    [Fact]
    public void Validate_RejectsNullOptions()
    {
        Assert.Throws<ArgumentNullException>("options", () => StratumOptions.Validate(null!));
    }

    [Fact]
    public void Validate_AcceptsInclusiveBounds()
    {
        StratumOptions.Validate(new StratumOptions
        {
            MaxBatchBytes = 64 * 1024 * 1024,
            MaxBatchOperations = 1_000_000,
            GroupCommitBytes = 64 * 1024 * 1024,
            DataBlockBytes = 8 * 1024 * 1024,
            BloomBitsPerKey = 32,
            PrefixBloomBitsPerKey = 32,
            ZstdLevel = ZstandardCompressionOptions.MaxQuality,
            WriteSlowdown = TimeSpan.Zero,
            BlockCacheBytes = 0,
            TableCacheCapacity = 0,
            BlockCacheShards = 1,
            LevelSizeMultiplier = 2,
        });

        StratumOptions.Validate(new StratumOptions
        {
            MaxBatchBytes = 1,
            MaxBatchOperations = 1,
            GroupCommitBytes = 1,
            DataBlockBytes = 1,
            BloomBitsPerKey = 0,
            PrefixBloomBitsPerKey = 0,
            ZstdLevel = ZstandardCompressionOptions.MinQuality,
            L0CompactionTrigger = 1,
            L0SlowdownTrigger = 2,
            L0StopTrigger = 3,
        });
    }

    public static TheoryData<string, StratumOptions> OutOfRangeOptions => new()
    {
        { "SyncMode", new StratumOptions { SyncMode = (SyncMode)3 } },
        { "Compression", new StratumOptions { Compression = (BlockCompression)3 } },
        { "SyncInterval zero", new StratumOptions { SyncInterval = TimeSpan.Zero } },
        { "SyncInterval negative", new StratumOptions { SyncInterval = TimeSpan.FromMilliseconds(-1) } },
        { "WriteSlowdown negative", new StratumOptions { WriteSlowdown = TimeSpan.FromTicks(-1) } },
        { "MemTableBytes", new StratumOptions { MemTableBytes = 0 } },
        { "WriteQueueCapacity", new StratumOptions { WriteQueueCapacity = 0 } },
        { "WriteQueueBytes", new StratumOptions { WriteQueueBytes = 0 } },
        { "GroupCommitBytes", new StratumOptions { GroupCommitBytes = 0 } },
        { "MaxBatchBytes zero", new StratumOptions { MaxBatchBytes = 0 } },
        { "MaxBatchBytes above 64 MiB", new StratumOptions { MaxBatchBytes = (64 * 1024 * 1024) + 1 } },
        { "MaxBatchOperations zero", new StratumOptions { MaxBatchOperations = 0 } },
        { "MaxBatchOperations above 1000000", new StratumOptions { MaxBatchOperations = 1_000_001 } },
        { "MaxImmutableMemTables", new StratumOptions { MaxImmutableMemTables = 0 } },
        { "L0CompactionTrigger", new StratumOptions { L0CompactionTrigger = 0 } },
        { "TargetFileBytes", new StratumOptions { TargetFileBytes = 0 } },
        { "Level1Bytes", new StratumOptions { Level1Bytes = -1 } },
        { "LevelSizeMultiplier one", new StratumOptions { LevelSizeMultiplier = 1 } },
        { "DataBlockBytes zero", new StratumOptions { DataBlockBytes = 0 } },
        { "DataBlockBytes above 8 MiB", new StratumOptions { DataBlockBytes = 8388609 } },
        { "BloomBitsPerKey negative", new StratumOptions { BloomBitsPerKey = -1 } },
        { "BloomBitsPerKey above 32", new StratumOptions { BloomBitsPerKey = 33 } },
        { "PrefixBloomBitsPerKey negative", new StratumOptions { PrefixBloomBitsPerKey = -1 } },
        { "PrefixBloomBitsPerKey above 32", new StratumOptions { PrefixBloomBitsPerKey = 33 } },
        { "ZstdLevel above codec maximum", new StratumOptions { ZstdLevel = ZstandardCompressionOptions.MaxQuality + 1 } },
        { "ZstdLevel below codec minimum", new StratumOptions { ZstdLevel = ZstandardCompressionOptions.MinQuality - 1 } },
        { "BlockCacheBytes", new StratumOptions { BlockCacheBytes = -1 } },
        { "BlockCacheShards zero", new StratumOptions { BlockCacheShards = 0 } },
        { "BlockCacheShards not a power of two", new StratumOptions { BlockCacheShards = 12 } },
        { "TableCacheCapacity", new StratumOptions { TableCacheCapacity = -1 } },
        { "EventQueueCapacity", new StratumOptions { EventQueueCapacity = 0 } },
    };

    [Theory]
    [MemberData(nameof(OutOfRangeOptions))]
    public void Validate_RejectsOutOfRangeValues(string description, StratumOptions options)
    {
        ArgumentOutOfRangeException error = Assert.Throws<ArgumentOutOfRangeException>(
            nameof(options),
            () => StratumOptions.Validate(options));
        Assert.False(string.IsNullOrEmpty(error.Message), description);
    }

    public static TheoryData<string, StratumOptions> InconsistentOptions => new()
    {
        { "GroupCommitBytes above MaxBatchBytes", new StratumOptions { MaxBatchBytes = 4096, GroupCommitBytes = 4097 } },
        { "GroupCommitBytes above WriteQueueBytes", new StratumOptions { WriteQueueBytes = 1024, GroupCommitBytes = 2048 } },
        { "trigger equals slowdown", new StratumOptions { L0CompactionTrigger = 8 } },
        { "slowdown equals stop", new StratumOptions { L0SlowdownTrigger = 12 } },
        { "slowdown above stop", new StratumOptions { L0SlowdownTrigger = 20 } },
        { "empty MetricsLabel", new StratumOptions { MetricsLabel = string.Empty } },
        { "null MetricsLabel", new StratumOptions { MetricsLabel = null! } },
        { "empty comparer name", new StratumOptions { Comparer = new NamedComparer(string.Empty) } },
        { "comparer name above 255 bytes", new StratumOptions { Comparer = new NamedComparer(new string('a', 256)) } },
        { "comparer name above 255 UTF-8 bytes", new StratumOptions { Comparer = new NamedComparer(new string('é', 128)) } },
        { "comparer name with lone surrogate", new StratumOptions { Comparer = new NamedComparer("x\ud800") } },
        { "empty extractor name", new StratumOptions { PrefixExtractor = new NamedExtractor(string.Empty) } },
        { "extractor name above 255 bytes", new StratumOptions { PrefixExtractor = new NamedExtractor(new string('p', 256)) } },
    };

    [Theory]
    [MemberData(nameof(InconsistentOptions))]
    public void Validate_RejectsInconsistentOptionsAndInvalidNames(string description, StratumOptions options)
    {
        ArgumentException error = Assert.Throws<ArgumentException>(() => StratumOptions.Validate(options));
        Assert.Equal("options", error.ParamName);
        Assert.False(string.IsNullOrEmpty(error.Message), description);
    }

    [Fact]
    public void Validate_RejectsNullComparer()
    {
        Assert.Throws<ArgumentNullException>("options", () => StratumOptions.Validate(new StratumOptions { Comparer = null! }));
    }

    [Fact]
    public void Validate_AcceptsCustomNamesUpTo255Utf8Bytes()
    {
        StratumOptions.Validate(new StratumOptions
        {
            Comparer = new NamedComparer(new string('c', 255)),
            PrefixExtractor = new NamedExtractor(new string('é', 127) + "x"),
        });
    }

    [Fact]
    public void Options_AreValueRecordsWithNondestructiveMutation()
    {
        StratumOptions original = new();
        StratumOptions changed = original with { ReadOnly = true, SyncMode = SyncMode.Always };

        Assert.False(original.ReadOnly);
        Assert.True(changed.ReadOnly);
        Assert.Equal(SyncMode.Always, changed.SyncMode);
        Assert.Equal(original, original with { });
        Assert.NotEqual(original, changed);
    }

    [Fact]
    public void ReadAndWriteOptions_HaveDocumentedDefaults()
    {
        ReadOptions read = new();
        Assert.Null(read.LowerBound);
        Assert.Null(read.UpperBound);
        Assert.Null(read.Prefix);
        Assert.True(read.FillCache);

        Assert.Null(new WriteOptions().SyncMode);
    }

    [Fact]
    public void PersistedEnumValues_MatchTheFormat()
    {
        Assert.Equal(0, (byte)BlockCompression.None);
        Assert.Equal(1, (byte)BlockCompression.Deflate);
        Assert.Equal(2, (byte)BlockCompression.Zstd);
        Assert.Equal(0, (byte)EntryType.Delete);
        Assert.Equal(1, (byte)EntryType.Put);
    }

    private sealed class NamedComparer(string name) : IKeyComparer
    {
        public string Name { get; } = name;

        public int Compare(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right) => left.SequenceCompareTo(right);

        public void FindShortestSeparator(ReadOnlySpan<byte> start, ReadOnlySpan<byte> limit, IBufferWriter<byte> destination)
            => destination.Write(start);

        public void FindShortSuccessor(ReadOnlySpan<byte> key, IBufferWriter<byte> destination)
            => destination.Write(key);
    }

    private sealed class NamedExtractor(string name) : IPrefixExtractor
    {
        public string Name { get; } = name;

        public bool InDomain(ReadOnlySpan<byte> key) => !key.IsEmpty;

        public ReadOnlySpan<byte> ExtractPrefix(ReadOnlySpan<byte> key) => key[..1];

        public PrefixBounds GetBounds(ReadOnlySpan<byte> prefix)
        {
            byte[] lower = prefix.ToArray();
            byte[]? upper = null;
            ArrayBufferWriter<byte> successor = new();
            BytewiseKeyComparer.Instance.FindShortSuccessor(prefix, successor);
            if (BytewiseKeyComparer.Instance.Compare(successor.WrittenSpan, prefix) > 0)
            {
                upper = successor.WrittenSpan.ToArray();
            }

            return new PrefixBounds(lower, upper);
        }
    }
}
