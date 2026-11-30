# 0005. WAL and Manifest Log Framing

Status: Accepted
Date: 2026-11-30

## Context

WAL and manifest records need a common bounded-block framing that supports large logical records, detects corruption, and lets recovery continue at a later block boundary where permitted.

## Decision

Use the exact FORMAT 5.2-5.4 framing and recovery rules: 32 KiB physical blocks, 7-byte little-endian header checksum32 u32 | length u16 | type u8, Full=1, First=2, Middle=3, Last=4; checksum covers type then payload. Fragments never cross blocks. Zero-pad fewer than 7 remaining bytes. At exactly 7 bytes emit an empty First or Middle fragment and continue; a logical record itself is non-empty.

In the highest-numbered WAL, stop replay at the first checksum or framing defect regardless of ParanoidChecks. Discard the affected logical record and every following byte, including later complete records; truncate at its First fragment (or defective fragment if no partial record) and sync before recovery flush/retirement. Report file, offset and exact discarded bytes through an event of kind BackgroundError with Operation = "recovery" and DiscardedBytes set to that count, and through VerifyReport. Always acknowledges only after fsync, so its acknowledged groups precede crash damage on storage honoring successful flushes. This covers reordered page writeback and zero-filled extents without replaying a gap.

Sync each WAL before roll regardless of mode. Other WAL damage is media corruption: default ParanoidChecks true fails open; false reports and skips the damaged logical record, resuming at the next block after a header defect and waiting for valid Full/First. Never join fragments across a gap. Opt-in salvage has no prefix guarantee. Replay and retain all segments >= LogNumber.

Each manifest edit is synced before the next is appended. A manifest tail is torn only when the exhaustive byte-offset detection scan of FORMAT 5.4 finds no complete valid logical record after the damage. Ignore valid Middle/Last fragments belonging to the same unfinished final record; only a later complete valid logical record makes the damage corruption. Ignore that incomplete edit; all other manifest corruption is fatal regardless of ParanoidChecks. Never modify or append to a torn manifest. Every writable open writes a fresh snapshot manifest and durably switches CURRENT. Read-only open and verification apply replay cutoffs in memory, never mutate files, and can report prospective discarded bytes.

## Alternatives considered

- One unfragmented record per block: rejected because it wastes block capacity and cannot efficiently represent records larger than a block.
- Fragments spanning blocks: rejected because a boundary-aligned reader could not independently resume at the next block after damage.
- Separate manifest framing: rejected because a single framing implementation and recovery model reduces format variation.

## Consequences

Positive: bounded fragments, explicit record assembly, and zero-padded tails make boundary handling deterministic. Negative: readers must validate fragment sequences and lengths, and the 7-byte header consumes space in each fragment. QA-CRS must cover a torn multi-fragment final manifest edit with reordered writeback or zero-filled extents followed by valid Middle/Last fragments: open succeeds and ignores the unfinished edit. A companion case with a complete valid logical record after the damage must fail open as corruption.
