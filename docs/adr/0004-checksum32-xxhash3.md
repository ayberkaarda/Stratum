# 0004. Checksum: Truncated XxHash3

Status: Accepted
Date: 2026-11-30

## Context

The project specification requires checksums for SSTable blocks, WAL fragments, and manifest fragments, using `System.IO.Hashing` and a fixed-width on-disk representation.

## Decision

Compute `checksum32` as the low 32 bits of XxHash3-64 with seed 0. Store it as a little-endian `u32`. For a WAL or manifest fragment, hash the type byte followed by its payload; for an SSTable block, hash the block bytes followed by its compression type byte. Use this identical choice and byte order for all three record classes.

## Alternatives considered

- CRC32C: hardware acceleration and its polynomial burst-error guarantees make it attractive for storage. Truncated XxHash3 instead shares the high-throughput hash implementation used for blooms and has BCL availability through System.IO.Hashing, reducing hot-path variants. No universal speed advantage is assumed without measurements. Both are 32-bit accidental-corruption checks with collision risk; neither authenticates data.
- Full 64-bit XxHash3 on disk: rejected because the specified framing allocates a `u32` checksum field.
- Hashing only the payload: rejected because the block compression type and fragment type are format-significant and must be covered by the checksum.

## Consequences

Positive: one deterministic checksum algorithm and serialization rule applies across persistent formats. Negative: truncating a 64-bit hash to 32 bits has a higher collision probability than retaining all 64 bits; it is an integrity check for accidental corruption, not an authentication mechanism.
