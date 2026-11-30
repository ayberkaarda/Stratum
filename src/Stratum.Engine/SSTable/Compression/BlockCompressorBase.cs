using System.Buffers;
using System.Diagnostics;
using Stratum.Engine.Primitives;

namespace Stratum.Engine.SSTable.Compression;

/// <summary>
/// The codec-independent part of a data block compressor: the <c>varint32</c> size prefix, the 12.5 percent rule, the
/// size limits and the strict end-of-stream checks. Derived codecs provide streaming primitives over per-thread runtime
/// encoders and decoders, so a successful call allocates no managed memory.
/// </summary>
internal abstract class BlockCompressorBase : IBlockCompressor
{
    /// <inheritdoc/>
    public abstract BlockCompression Type { get; }

    /// <inheritdoc/>
    public bool TryCompress(ReadOnlySpan<byte> contents, Span<byte> destination, out int storedLength)
    {
        storedLength = 0;
        int rawLength = contents.Length;
        if (rawLength > TableFormat.MaxDataBlockContents)
        {
            return false;
        }

        int maxStoredLength = BlockCompressors.GetMaxStoredLength(rawLength);
        if (maxStoredLength <= 0)
        {
            return false;
        }

        // Output that does not fit below the 12.5 percent threshold is rejected by the codec itself.
        Span<byte> window = destination[..Math.Min(destination.Length, maxStoredLength)];
        if (!Varint.TryWrite(window, (uint)rawLength, out int prefixLength))
        {
            return false;
        }

        if (!Encode(contents, window[prefixLength..], out int payloadLength))
        {
            // The runtime encoders do not reliably recover from an abandoned stream through Reset: a later stream
            // can come out corrupt. The thread's encoder is therefore replaced after every unfinished stream.
            DiscardEncoder();
            return false;
        }

        storedLength = prefixLength + payloadLength;
        Debug.Assert(BlockCompressors.IsWorthStoring(rawLength, storedLength), "The window enforces the rule.");
        return true;
    }

    /// <inheritdoc/>
    public BlockDecodeStatus TryDecompress(ReadOnlySpan<byte> payload, Span<byte> destination)
    {
        if (destination.Length > TableFormat.MaxDataBlockContents)
        {
            return BlockDecodeStatus.SizeExceedsLimit;
        }

        BlockDecodeStatus status;
        try
        {
            status = Decode(payload, destination);
        }
        catch (InvalidDataException)
        {
            status = BlockDecodeStatus.CodecError;
        }
        catch (IOException)
        {
            // The runtime Zstandard decoder reports some malformed frames, such as a window above the configured
            // maximum, as I/O errors; for an in-memory block they always describe the data.
            status = BlockDecodeStatus.CodecError;
        }

        if (status != BlockDecodeStatus.Success)
        {
            // As with encoders, a decoder is not reused after a stream that did not end cleanly.
            DiscardDecoder();
        }

        return status;
    }

    /// <summary>Compresses <paramref name="source"/> into one complete stream, or continues the current one.</summary>
    /// <param name="source">The uncompressed bytes still to encode.</param>
    /// <param name="destination">The buffer that receives the stream.</param>
    /// <param name="consumed">The number of input bytes consumed.</param>
    /// <param name="written">The number of bytes written.</param>
    /// <param name="reset"><see langword="true"/> to start a new stream.</param>
    /// <returns><see cref="OperationStatus.Done"/> when the whole stream was written.</returns>
    protected abstract OperationStatus Compress(
        ReadOnlySpan<byte> source, Span<byte> destination, out int consumed, out int written, bool reset);

    /// <summary>Continues decoding one stream on the calling thread's decoder.</summary>
    /// <param name="source">The compressed input still to decode.</param>
    /// <param name="destination">The buffer that receives output.</param>
    /// <param name="consumed">The number of input bytes consumed.</param>
    /// <param name="written">The number of bytes written.</param>
    /// <param name="reset"><see langword="true"/> to start a new stream.</param>
    /// <returns>The codec status.</returns>
    protected abstract OperationStatus Decompress(
        ReadOnlySpan<byte> source, Span<byte> destination, out int consumed, out int written, bool reset);

    /// <summary>Disposes and forgets the calling thread's encoder.</summary>
    protected abstract void DiscardEncoder();

    /// <summary>Disposes and forgets the calling thread's decoder.</summary>
    protected abstract void DiscardDecoder();

    private bool Encode(ReadOnlySpan<byte> contents, Span<byte> destination, out int written)
    {
        OperationStatus status = Compress(contents, destination, out int consumed, out written, reset: true);
        if (status == OperationStatus.DestinationTooSmall && written == destination.Length)
        {
            // A stream that exactly fills the window may not have been able to confirm its end: continue into a
            // one-byte probe, which succeeds only when no further output byte exists.
            Span<byte> probe = stackalloc byte[1];
            status = Compress(contents[consumed..], probe, out _, out int extra, reset: false);
            if (extra != 0)
            {
                return false;
            }
        }

        return status == OperationStatus.Done;
    }

    private BlockDecodeStatus Decode(ReadOnlySpan<byte> payload, Span<byte> destination)
    {
        OperationStatus status = Decompress(payload, destination, out int consumed, out int written, reset: true);
        ReadOnlySpan<byte> remaining = payload[consumed..];
        if (status == OperationStatus.DestinationTooSmall)
        {
            // The destination is full. The stream may still need input to reach its end, or it may hold more output
            // than declared: continue into a one-byte probe, which bounds the work and catches any extra byte.
            Span<byte> probe = stackalloc byte[1];
            do
            {
                status = Decompress(remaining, probe, out consumed, out int extra, reset: false);
                if (extra != 0)
                {
                    return BlockDecodeStatus.LengthMismatch;
                }

                remaining = remaining[consumed..];
            }
            while (status == OperationStatus.DestinationTooSmall && consumed != 0);
        }

        if (status != OperationStatus.Done || !remaining.IsEmpty)
        {
            return BlockDecodeStatus.CodecError;
        }

        return written == destination.Length ? BlockDecodeStatus.Success : BlockDecodeStatus.LengthMismatch;
    }
}
