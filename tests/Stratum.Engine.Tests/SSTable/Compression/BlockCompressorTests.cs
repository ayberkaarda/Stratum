using System.Buffers;
using System.IO.Compression;
using System.Text;
using Stratum.Engine.Primitives;
using Stratum.Engine.SSTable;
using Stratum.Engine.SSTable.Compression;

namespace Stratum.Engine.Tests.SSTable.Compression;

[Collection(AllocationTestGroup.Name)]
public sealed class BlockCompressorTests
{
    private const int MaxBlock = TableFormat.MaxDataBlockContents;

    public static TheoryData<BlockCompression> Codecs => [BlockCompression.Deflate, BlockCompression.Zstd];

    [Fact]
    public void GetName_ReturnsFormatNames()
    {
        Assert.Equal("none", BlockCompressors.GetName(BlockCompression.None));
        Assert.Equal("deflate", BlockCompressors.GetName(BlockCompression.Deflate));
        Assert.Equal("zstd", BlockCompressors.GetName(BlockCompression.Zstd));
        Assert.Throws<ArgumentOutOfRangeException>(() => BlockCompressors.GetName((BlockCompression)3));
    }

    [Fact]
    public void ForWriting_SelectsCodec()
    {
        Assert.Null(BlockCompressors.ForWriting(BlockCompression.None, 1));
        Assert.Null(BlockCompressors.ForWriting(BlockCompression.None, int.MaxValue));
        Assert.Equal(BlockCompression.Deflate, BlockCompressors.ForWriting(BlockCompression.Deflate, int.MaxValue)!.Type);
        IBlockCompressor zstd = BlockCompressors.ForWriting(BlockCompression.Zstd, 7)!;
        Assert.Equal(BlockCompression.Zstd, zstd.Type);
        Assert.Equal(7, Assert.IsType<ZstdBlockCompressor>(zstd).Level);
        Assert.Throws<ArgumentOutOfRangeException>(() => BlockCompressors.ForWriting((BlockCompression)9, 1));
    }

    [Fact]
    public void ForWriting_ZstdLevelOutsideRuntimeBounds_Throws()
    {
        Assert.NotNull(BlockCompressors.ForWriting(BlockCompression.Zstd, ZstandardCompressionOptions.MinQuality));
        Assert.NotNull(BlockCompressors.ForWriting(BlockCompression.Zstd, ZstandardCompressionOptions.MaxQuality));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => BlockCompressors.ForWriting(BlockCompression.Zstd, ZstandardCompressionOptions.MinQuality - 1));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => BlockCompressors.ForWriting(BlockCompression.Zstd, ZstandardCompressionOptions.MaxQuality + 1));
    }

    [Fact]
    public void ForReading_SelectsCodec()
    {
        Assert.Equal(BlockCompression.Deflate, BlockCompressors.ForReading(BlockCompression.Deflate).Type);
        Assert.Equal(BlockCompression.Zstd, BlockCompressors.ForReading(BlockCompression.Zstd).Type);
        Assert.Same(BlockCompressors.ForReading(BlockCompression.Zstd), BlockCompressors.ForReading(BlockCompression.Zstd));
        Assert.Throws<ArgumentOutOfRangeException>(() => BlockCompressors.ForReading(BlockCompression.None));
        Assert.Throws<ArgumentOutOfRangeException>(() => BlockCompressors.ForReading((BlockCompression)3));
    }

    [Theory]
    [InlineData(0, -1)]
    [InlineData(1, 0)]
    [InlineData(2, 1)]
    [InlineData(8, 6)]
    [InlineData(4096, 3583)]
    [InlineData(MaxBlock, 7340031)]
    public void GetMaxStoredLength_IsLargestAcceptedLength(int raw, int expected)
    {
        Assert.Equal(expected, BlockCompressors.GetMaxStoredLength(raw));
        if (expected >= 0)
        {
            Assert.True(BlockCompressors.IsWorthStoring(raw, expected));
        }

        Assert.False(BlockCompressors.IsWorthStoring(raw, expected + 1));
    }

    [Fact]
    public void IsWorthStoring_ExactBoundary()
    {
        Assert.False(BlockCompressors.IsWorthStoring(4096, 3584));
        Assert.True(BlockCompressors.IsWorthStoring(4096, 3583));
        Assert.False(BlockCompressors.IsWorthStoring(0, 0));
        Assert.True(BlockCompressors.IsWorthStoring(1, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => BlockCompressors.IsWorthStoring(-1, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => BlockCompressors.IsWorthStoring(10, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => BlockCompressors.GetMaxStoredLength(-1));
    }

    [Theory]
    [InlineData("00", 0, 1)]
    [InlineData("7f", 127, 1)]
    [InlineData("8020", 4096, 2)]
    [InlineData("8080800400", MaxBlock, 4)]
    [InlineData("8080800400ff", MaxBlock, 4)]
    public void TryReadUncompressedLength_ValidPrefix(string hex, int length, int prefix)
    {
        Assert.Equal(BlockDecodeStatus.Success, BlockCompressors.TryReadUncompressedLength(Convert.FromHexString(hex), out int value, out int consumed));
        Assert.Equal(length, value);
        Assert.Equal(prefix, consumed);
    }

    [Theory]
    [InlineData("", nameof(BlockDecodeStatus.MalformedSizePrefix))]
    [InlineData("80", nameof(BlockDecodeStatus.MalformedSizePrefix))]
    [InlineData("ffffffff", nameof(BlockDecodeStatus.MalformedSizePrefix))]
    [InlineData("ffffffff1f", nameof(BlockDecodeStatus.MalformedSizePrefix))]
    [InlineData("8080808080", nameof(BlockDecodeStatus.MalformedSizePrefix))]
    [InlineData("8180800400", nameof(BlockDecodeStatus.SizeExceedsLimit))]
    [InlineData("ffffffff0f", nameof(BlockDecodeStatus.SizeExceedsLimit))]
    public void TryReadUncompressedLength_RejectsMalformedOrOversizedPrefix(string hex, string expected)
    {
        Assert.Equal(Enum.Parse<BlockDecodeStatus>(expected), BlockCompressors.TryReadUncompressedLength(Convert.FromHexString(hex), out int value, out int consumed));
        Assert.Equal(0, value);
        Assert.Equal(0, consumed);
    }

    [Theory]
    [MemberData(nameof(Codecs))]
    public void CompressibleText_RoundTrips(BlockCompression type)
    {
        byte[] contents = Text(4096);
        byte[] stored = CompressOrFail(type, contents);
        Assert.True(stored.Length < 4096 - 512);
        Assert.Equal(contents, Decode(type, stored));
    }

    [Theory]
    [MemberData(nameof(Codecs))]
    public void MaxBlockSize_HighlyCompressible_RoundTrips(BlockCompression type)
    {
        byte[] contents = new byte[MaxBlock];
        for (int index = 0; index < contents.Length; index += 4096)
        {
            contents[index] = (byte)(index >> 12);
        }

        byte[] stored = CompressOrFail(type, contents);
        Assert.True(stored.Length < MaxBlock / 50);
        Assert.Equal(contents, Decode(type, stored));
    }

    [Theory]
    [MemberData(nameof(Codecs))]
    public void MaxBlockSize_Random_IsRejectedButCodecStreamRoundTrips(BlockCompression type)
    {
        byte[] contents = RandomBytes(MaxBlock, 11);
        IBlockCompressor compressor = Writer(type);
        byte[] destination = new byte[BlockCompressors.GetMaxStoredLength(contents.Length)];
        Assert.False(compressor.TryCompress(contents, destination, out int storedLength));
        Assert.Equal(0, storedLength);

        byte[] payload = RuntimeStream(type, contents);
        byte[] output = new byte[contents.Length];
        Assert.Equal(BlockDecodeStatus.Success, compressor.TryDecompress(payload, output));
        Assert.Equal(contents, output);
    }

    [Theory]
    [MemberData(nameof(Codecs))]
    public void AbandonedStreams_DoNotAffectLaterBlocksOnTheSameThread(BlockCompression type)
    {
        IBlockCompressor compressor = Writer(type);
        byte[] random = RandomBytes(MaxBlock, 3);
        byte[] compressible = new byte[MaxBlock];
        for (int index = 0; index < compressible.Length; index += 4096)
        {
            compressible[index] = (byte)(index >> 12);
        }

        byte[] payload = Payload(CompressOrFail(type, compressible));
        for (int round = 0; round < 3; round++)
        {
            Assert.False(compressor.TryCompress(random, new byte[BlockCompressors.GetMaxStoredLength(random.Length)], out _));
            Assert.Equal(compressible, Decode(type, CompressOrFail(type, compressible)));
            Assert.Equal(BlockDecodeStatus.LengthMismatch, compressor.TryDecompress(payload, new byte[4096]));
            Assert.Equal(BlockDecodeStatus.CodecError, compressor.TryDecompress(payload.AsSpan(0, payload.Length / 2), new byte[MaxBlock]));
            byte[] output = new byte[MaxBlock];
            Assert.Equal(BlockDecodeStatus.Success, compressor.TryDecompress(payload, output));
            Assert.Equal(compressible, output);
        }
    }

    [Theory]
    [MemberData(nameof(Codecs))]
    public void TinyAndEmptyBlocks_AreNeverCompressed_ButDecode(BlockCompression type)
    {
        IBlockCompressor compressor = Writer(type);
        byte[] destination = new byte[64];
        Assert.False(compressor.TryCompress(ReadOnlySpan<byte>.Empty, destination, out int stored));
        Assert.Equal(0, stored);
        Assert.False(compressor.TryCompress(new byte[] { 42 }, destination, out stored));
        Assert.Equal(0, stored);

        Assert.Equal(BlockDecodeStatus.Success, compressor.TryDecompress(RuntimeStream(type, []), Span<byte>.Empty));
        byte[] one = new byte[1];
        Assert.Equal(BlockDecodeStatus.Success, compressor.TryDecompress(RuntimeStream(type, [42]), one));
        Assert.Equal(42, one[0]);
    }

    [Theory]
    [MemberData(nameof(Codecs))]
    public void RandomInputs_RoundTripOrAreRejected(BlockCompression type)
    {
        var random = new Random(77);
        IBlockCompressor compressor = Writer(type);
        int compressed = 0;
        for (int round = 0; round < 200; round++)
        {
            int length = random.Next(0, 20_000);
            byte[] contents = new byte[length];
            int alphabet = random.Next(1, 257);
            for (int index = 0; index < length; index++)
            {
                contents[index] = (byte)random.Next(alphabet);
            }

            byte[] destination = new byte[Math.Max(0, BlockCompressors.GetMaxStoredLength(length))];
            if (compressor.TryCompress(contents, destination, out int stored))
            {
                compressed++;
                Assert.True(BlockCompressors.IsWorthStoring(length, stored));
                Assert.Equal(contents, Decode(type, destination.AsSpan(0, stored).ToArray()));
            }

            byte[] output = new byte[length];
            Assert.Equal(BlockDecodeStatus.Success, compressor.TryDecompress(RuntimeStream(type, contents), output));
            Assert.Equal(contents, output);
        }

        Assert.InRange(compressed, 10, 199);
    }

    [Fact]
    public void ZstdLevels_MinAndMax_RoundTrip()
    {
        byte[] contents = new byte[1024 * 1024];
        for (int index = 0; index < contents.Length; index += 4096)
        {
            contents[index] = (byte)(index >> 12);
        }

        foreach (int level in new[] { -5, 1, 3, 19, ZstandardCompressionOptions.MaxQuality })
        {
            var compressor = new ZstdBlockCompressor(level);
            byte[] destination = new byte[BlockCompressors.GetMaxStoredLength(contents.Length)];
            Assert.True(compressor.TryCompress(contents, destination, out int stored), $"level {level}");
            Assert.Equal(contents, Decode(BlockCompression.Zstd, destination.AsSpan(0, stored).ToArray()));
        }

        // The minimum level stores literals almost verbatim: the 12.5 percent rule rejects its output, and the frame
        // it produces still decodes.
        var fastest = new ZstdBlockCompressor(ZstandardCompressionOptions.MinQuality);
        Assert.False(fastest.TryCompress(contents, new byte[contents.Length * 2], out int rejected));
        Assert.Equal(0, rejected);
        byte[] frame = new byte[contents.Length * 2];
        using var encoder = new ZstandardEncoder(ZstandardCompressionOptions.MinQuality, ZstdBlockCompressor.WindowLog2);
        Assert.Equal(OperationStatus.Done, encoder.Compress(contents, frame, out _, out int written, isFinalBlock: true));
        byte[] output = new byte[contents.Length];
        Assert.Equal(BlockDecodeStatus.Success, fastest.TryDecompress(frame.AsSpan(0, written), output));
        Assert.Equal(contents, output);
    }

    [Theory]
    [MemberData(nameof(Codecs))]
    public void TwelvePointFivePercentRule_BothSidesOfThreshold(BlockCompression type)
    {
        // Contents are random bytes followed by zeros. The stored length grows with the random part, so a search
        // finds inputs whose codec output lands exactly on the threshold and exactly one byte below it.
        byte[] noise = RandomBytes(8192, 5);
        IBlockCompressor compressor = Writer(type);
        bool foundRejected = false;
        bool foundAccepted = false;
        for (int raw = 4096; raw < 4608 && !(foundRejected && foundAccepted); raw++)
        {
            int threshold = raw - (raw >> 3);
            int low = 0;
            int high = raw;
            while (low < high)
            {
                int middle = (low + high) / 2;
                if (UnconstrainedStoredLength(type, WithNoise(noise, raw, middle)) < threshold - 1)
                {
                    low = middle + 1;
                }
                else
                {
                    high = middle;
                }
            }

            for (int randomPart = Math.Max(0, low - 4); randomPart <= Math.Min(raw, low + 4); randomPart++)
            {
                byte[] contents = WithNoise(noise, raw, randomPart);
                int unconstrained = UnconstrainedStoredLength(type, contents);
                byte[] destination = new byte[raw + 1024];
                bool result = compressor.TryCompress(contents, destination, out int stored);
                Assert.Equal(unconstrained < threshold, result);
                if (unconstrained == threshold)
                {
                    Assert.Equal(0, stored);
                    foundRejected = true;
                }
                else if (unconstrained == threshold - 1)
                {
                    Assert.Equal(threshold - 1, stored);
                    Assert.Equal(contents, Decode(type, destination.AsSpan(0, stored).ToArray()));

                    // The builder passes a destination of exactly the largest accepted length.
                    byte[] exact = new byte[BlockCompressors.GetMaxStoredLength(raw)];
                    Assert.True(compressor.TryCompress(contents, exact, out int exactStored));
                    Assert.Equal(destination.AsSpan(0, stored).ToArray(), exact.AsSpan(0, exactStored).ToArray());
                    foundAccepted = true;
                }
            }
        }

        Assert.True(foundRejected, "No input landed exactly on the threshold.");
        Assert.True(foundAccepted, "No input landed one byte below the threshold.");
    }

    [Theory]
    [MemberData(nameof(Codecs))]
    public void TryCompress_DestinationTooSmall_ReturnsFalse(BlockCompression type)
    {
        byte[] contents = Text(4096);
        IBlockCompressor compressor = Writer(type);
        byte[] stored = CompressOrFail(type, contents);

        byte[] exact = new byte[stored.Length];
        Assert.True(compressor.TryCompress(contents, exact, out int length));
        Assert.Equal(stored, exact.AsSpan(0, length).ToArray());

        Assert.False(compressor.TryCompress(contents, new byte[stored.Length - 1], out length));
        Assert.Equal(0, length);
        Assert.False(compressor.TryCompress(contents, new byte[1], out length));
        Assert.False(compressor.TryCompress(contents, Span<byte>.Empty, out length));
    }

    [Theory]
    [MemberData(nameof(Codecs))]
    public void TryCompress_AboveDataBlockLimit_ReturnsFalse(BlockCompression type)
    {
        byte[] contents = new byte[MaxBlock + 1];
        Assert.False(Writer(type).TryCompress(contents, new byte[MaxBlock], out int stored));
        Assert.Equal(0, stored);
    }

    [Theory]
    [MemberData(nameof(Codecs))]
    public void TryDecompress_WrongDeclaredSize_IsLengthMismatch(BlockCompression type)
    {
        byte[] contents = Text(4096);
        byte[] payload = Payload(CompressOrFail(type, contents));
        IBlockCompressor reader = BlockCompressors.ForReading(type);
        Assert.Equal(BlockDecodeStatus.LengthMismatch, reader.TryDecompress(payload, new byte[4097]));
        Assert.Equal(BlockDecodeStatus.LengthMismatch, reader.TryDecompress(payload, new byte[4095]));
        Assert.Equal(BlockDecodeStatus.LengthMismatch, reader.TryDecompress(payload, new byte[1]));
        Assert.Equal(BlockDecodeStatus.LengthMismatch, reader.TryDecompress(payload, Span<byte>.Empty));
        Assert.Equal(BlockDecodeStatus.LengthMismatch, reader.TryDecompress(RuntimeStream(type, []), new byte[1]));
        Assert.Equal(BlockDecodeStatus.Success, reader.TryDecompress(payload, new byte[4096]));
    }

    [Theory]
    [MemberData(nameof(Codecs))]
    public void TryDecompress_DecompressionBomb_IsBoundedByDeclaredSize(BlockCompression type)
    {
        byte[] bomb = RuntimeStream(type, new byte[16 * 1024 * 1024]);
        Assert.True(bomb.Length < 256 * 1024);
        byte[] destination = new byte[4096];
        long allocated = AllocationMeter.MeasureSteadyState(_ =>
        {
            Assert.Equal(BlockDecodeStatus.LengthMismatch, BlockCompressors.ForReading(type).TryDecompress(bomb, destination));
        }, 1);
        Assert.True(allocated < 1024 * 1024);
    }

    [Theory]
    [MemberData(nameof(Codecs))]
    public void TryDecompress_DestinationAboveLimit_IsSizeExceedsLimit(BlockCompression type)
    {
        byte[] payload = Payload(CompressOrFail(type, Text(4096)));
        Assert.Equal(BlockDecodeStatus.SizeExceedsLimit, BlockCompressors.ForReading(type).TryDecompress(payload, new byte[MaxBlock + 1]));
    }

    [Theory]
    [MemberData(nameof(Codecs))]
    public void TryDecompress_TruncatedPayload_IsCodecError(BlockCompression type)
    {
        byte[] contents = Text(4096);
        byte[] payload = Payload(CompressOrFail(type, contents));
        IBlockCompressor reader = BlockCompressors.ForReading(type);
        byte[] output = new byte[contents.Length];
        Assert.Equal(BlockDecodeStatus.CodecError, reader.TryDecompress(payload.AsSpan(0, payload.Length - 1), output));
        Assert.Equal(BlockDecodeStatus.CodecError, reader.TryDecompress(ReadOnlySpan<byte>.Empty, output));
        Assert.Equal(BlockDecodeStatus.CodecError, reader.TryDecompress(ReadOnlySpan<byte>.Empty, Span<byte>.Empty));
        for (int length = 0; length < payload.Length; length++)
        {
            Assert.NotEqual(BlockDecodeStatus.Success, reader.TryDecompress(payload.AsSpan(0, length), output));
        }

        Assert.Equal(BlockDecodeStatus.Success, reader.TryDecompress(payload, output));
        Assert.Equal(contents, output);
    }

    [Theory]
    [MemberData(nameof(Codecs))]
    public void TryDecompress_TrailingBytes_IsCodecError(BlockCompression type)
    {
        byte[] contents = Text(4096);
        byte[] payload = Payload(CompressOrFail(type, contents));
        IBlockCompressor reader = BlockCompressors.ForReading(type);
        Assert.Equal(BlockDecodeStatus.CodecError, reader.TryDecompress([.. payload, 0], new byte[4096]));
        Assert.Equal(BlockDecodeStatus.CodecError, reader.TryDecompress([.. payload, .. payload], new byte[4096]));
    }

    [Theory]
    [MemberData(nameof(Codecs))]
    public void TryDecompress_Garbage_IsCodecError(BlockCompression type)
    {
        IBlockCompressor reader = BlockCompressors.ForReading(type);
        byte[] garbage = new byte[100];
        garbage.AsSpan().Fill(0xFF);
        Assert.Equal(BlockDecodeStatus.CodecError, reader.TryDecompress(garbage, new byte[4096]));

        byte[] contents = Text(4096);
        byte[] output = new byte[contents.Length];
        Assert.Equal(BlockDecodeStatus.Success, reader.TryDecompress(Payload(CompressOrFail(type, contents)), output));
        Assert.Equal(contents, output);
    }

    [Theory]
    [MemberData(nameof(Codecs))]
    public void TryDecompress_CorruptedPayloads_NeverThrowOrOverrun(BlockCompression type)
    {
        byte[] contents = Text(8192);
        byte[] payload = Payload(CompressOrFail(type, contents));
        IBlockCompressor reader = BlockCompressors.ForReading(type);
        var random = new Random(99);
        byte[] output = new byte[contents.Length + 16];
        int failures = 0;
        for (int round = 0; round < 2000; round++)
        {
            byte[] corrupted = (byte[])payload.Clone();
            int flips = random.Next(1, 4);
            for (int flip = 0; flip < flips; flip++)
            {
                corrupted[random.Next(corrupted.Length)] ^= (byte)(1 << random.Next(8));
            }

            output.AsSpan().Fill(0xA5);
            BlockDecodeStatus status = reader.TryDecompress(corrupted, output.AsSpan(0, contents.Length));
            Assert.All(output.AsSpan(contents.Length).ToArray(), value => Assert.Equal(0xA5, value));
            if (status != BlockDecodeStatus.Success)
            {
                Assert.True(status is BlockDecodeStatus.CodecError or BlockDecodeStatus.LengthMismatch);
                failures++;
            }
        }

        Assert.True(failures > 1000);
        for (int round = 0; round < 500; round++)
        {
            byte[] garbage = RandomBytes(random.Next(0, 300), round);
            BlockDecodeStatus status = reader.TryDecompress(garbage, output.AsSpan(0, random.Next(0, output.Length)));
            Assert.True(status is BlockDecodeStatus.CodecError or BlockDecodeStatus.LengthMismatch or BlockDecodeStatus.Success);
        }
    }

    [Fact]
    public void Zstd_FrameNeedingLargerWindow_IsCodecError()
    {
        byte[] contents = Text(4096);
        byte[] frame = new byte[8192];
        using var encoder = new ZstandardEncoder(1, 27);
        Assert.Equal(OperationStatus.Done, encoder.Compress(contents, frame, out _, out int written, isFinalBlock: false));
        Assert.Equal(OperationStatus.Done, encoder.Compress(ReadOnlySpan<byte>.Empty, frame.AsSpan(written), out _, out int tail, isFinalBlock: true));
        byte[] payload = frame.AsSpan(0, written + tail).ToArray();
        Assert.Equal(BlockDecodeStatus.CodecError, BlockCompressors.ForReading(BlockCompression.Zstd).TryDecompress(payload, new byte[4096]));
    }

    [Fact]
    public void Zstd_DifferentLevelsOnOneThread_StayCorrect()
    {
        byte[] contents = Text(16 * 1024);
        var fast = new ZstdBlockCompressor(1);
        var strong = new ZstdBlockCompressor(9);
        for (int round = 0; round < 4; round++)
        {
            foreach (ZstdBlockCompressor compressor in new[] { fast, strong, strong, fast })
            {
                byte[] destination = new byte[BlockCompressors.GetMaxStoredLength(contents.Length)];
                Assert.True(compressor.TryCompress(contents, destination, out int stored));
                Assert.Equal(contents, Decode(BlockCompression.Zstd, destination.AsSpan(0, stored).ToArray()));
            }
        }
    }

    [Theory]
    [MemberData(nameof(Codecs))]
    public void ConcurrentUse_IsThreadSafe(BlockCompression type)
    {
        IBlockCompressor compressor = Writer(type);
        Parallel.For(0, 64, new ParallelOptions { MaxDegreeOfParallelism = 8 }, index =>
        {
            byte[] contents = Text(2048 + (index * 97));
            for (int round = 0; round < 20; round++)
            {
                byte[] destination = new byte[BlockCompressors.GetMaxStoredLength(contents.Length)];
                Assert.True(compressor.TryCompress(contents, destination, out int stored));
                Assert.Equal(contents, Decode(type, destination.AsSpan(0, stored).ToArray()));
            }
        });
    }

    [Theory]
    [MemberData(nameof(Codecs))]
    public void CompressAndDecompress_AllocateNothing(BlockCompression type)
    {
        IBlockCompressor compressor = Writer(type);
        byte[] contents = Text(4096);
        byte[] destination = new byte[BlockCompressors.GetMaxStoredLength(contents.Length)];
        byte[] output = new byte[contents.Length];
        Assert.True(compressor.TryCompress(contents, destination, out int storedLength));
        byte[] stored = destination.AsSpan(0, storedLength).ToArray();
        int failures = 0;
        long allocated = AllocationMeter.MeasureSteadyState(
            _ =>
            {
                if (!compressor.TryCompress(contents, destination, out int length))
                {
                    failures++;
                }

                if (BlockCompressors.TryReadUncompressedLength(stored, out _, out int prefix) != BlockDecodeStatus.Success
                    || compressor.TryDecompress(stored.AsSpan(prefix), output) != BlockDecodeStatus.Success)
                {
                    failures++;
                }
            },
            200);
        Assert.Equal(0, allocated);
        Assert.Equal(0, failures);
    }

    private static IBlockCompressor Writer(BlockCompression type) => BlockCompressors.ForWriting(type, 1)!;

    private static byte[] CompressOrFail(BlockCompression type, byte[] contents)
    {
        byte[] destination = new byte[BlockCompressors.GetMaxStoredLength(contents.Length)];
        Assert.True(Writer(type).TryCompress(contents, destination, out int stored));
        Assert.Equal(BlockDecodeStatus.Success, BlockCompressors.TryReadUncompressedLength(destination, out int declared, out _));
        Assert.Equal(contents.Length, declared);
        return destination.AsSpan(0, stored).ToArray();
    }

    private static byte[] Decode(BlockCompression type, byte[] stored)
    {
        Assert.Equal(BlockDecodeStatus.Success, BlockCompressors.TryReadUncompressedLength(stored, out int length, out int prefix));
        byte[] output = new byte[length];
        Assert.Equal(BlockDecodeStatus.Success, BlockCompressors.ForReading(type).TryDecompress(stored.AsSpan(prefix), output));
        return output;
    }

    private static byte[] Payload(byte[] stored)
    {
        Assert.Equal(BlockDecodeStatus.Success, BlockCompressors.TryReadUncompressedLength(stored, out _, out int prefix));
        return stored[prefix..];
    }

    /// <summary>Encodes a complete stream with the runtime codec directly, without the 12.5 percent window.</summary>
    private static byte[] RuntimeStream(BlockCompression type, byte[] contents)
    {
        byte[] destination = new byte[contents.Length + (contents.Length / 8) + 1024];
        int written;
        if (type == BlockCompression.Deflate)
        {
            using var encoder = new DeflateEncoder(DeflateBlockCompressor.FastestQuality);
            Assert.Equal(OperationStatus.Done, encoder.Compress(contents, destination, out _, out written, isFinalBlock: true));
        }
        else
        {
            using var encoder = new ZstandardEncoder(1, ZstdBlockCompressor.WindowLog2);
            encoder.SetSourceLength(contents.Length);
            Assert.Equal(OperationStatus.Done, encoder.Compress(contents, destination, out _, out written, isFinalBlock: true));
        }

        return destination.AsSpan(0, written).ToArray();
    }

    private static int UnconstrainedStoredLength(BlockCompression type, byte[] contents) =>
        Varint.GetLength((uint)contents.Length) + RuntimeStream(type, contents).Length;

    private static byte[] WithNoise(byte[] noise, int length, int randomPart)
    {
        byte[] contents = new byte[length];
        noise.AsSpan(0, randomPart).CopyTo(contents);
        return contents;
    }

    private static byte[] Text(int length)
    {
        var builder = new StringBuilder(length + 64);
        int line = 0;
        while (builder.Length < length)
        {
            builder.Append("user:").Append(line * 7919 % 10007).Append(" value=").Append(line % 13).Append(';');
            line++;
        }

        return Encoding.ASCII.GetBytes(builder.ToString(0, length));
    }

    private static byte[] RandomBytes(int length, int seed)
    {
        byte[] bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }
}
