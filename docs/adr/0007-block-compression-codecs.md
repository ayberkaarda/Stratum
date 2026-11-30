# 0007. SSTable Block Compression Codecs

Status: Accepted
Date: 2026-11-30

## Context

Data blocks target 4 KiB uncompressed. The project specification requires three BCL codecs, records a codec byte in every trailer, and selects compression only when the space saving is meaningful.

## Decision

Implement closed block IDs None=0, Deflate=1 and Zstd=2 with BCL codecs; IBlockCompressor is internal, available to tests through friend access. Compressor name in properties is informational only; every block self-describes its codec, so changing codecs is compatible. Zstd defaults to level 1; validate the level against the selected BCL codec before opening. Deflate uses CompressionLevel.Fastest and raw RFC 1951 bytes, with no zlib/gzip wrapper.

Only data blocks may be compressed; metadata and filter blocks remain None. Compressed stored bytes are varint32 uncompressed_size followed by the stream/frame. Store compressed only if c < raw - (raw >> 3), counting that prefix in c. Codec failure, insufficient output or inadequate saving falls back to None. Trailer is type u8 then checksum32 u32 over stored bytes and type. Verify checksum before decoding; enforce declared decompressed length exactly and the 8 MiB hard bound before allocating. Invalid compressed bytes are corruption; decode failure never falls back to interpreting them as raw data.

## Alternatives considered

- Default to no compression: rejected because the specification sets Zstd as the default and uses 12.5 percent as the minimum useful saving.
- Always store compressed output: rejected because small savings do not justify decode cost and format overhead.
- Add a third-party codec dependency: rejected because the engine runtime dependency set excludes it and the BCL Zstandard codec is specified.

## Consequences

Positive: the format supports fast Deflate, Zstd, and an uncompressed path with explicit stable type IDs. Negative: compression consumes CPU, codec availability is tied to the selected runtime, and properties retain an informational codec name for inspection; compatibility follows each block trailer.
