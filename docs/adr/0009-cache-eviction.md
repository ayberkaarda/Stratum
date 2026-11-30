# 0009. Sharded LRU Block Cache

Status: Accepted
Date: 2026-11-30

## Context

The read path reuses data blocks across point lookups and iterators. Cache capacity is byte-based, and a block in use must remain valid even when eviction occurs.

## Decision

Use a 16-shard byte-capacity LRU block cache, default aggregate capacity 64 MiB, keyed by (database identity, file number, block offset). Charge decompressed bytes plus entry overhead. Zero capacity disables insertion. Each shard has a lock and recency list. A hit returns a reference-counted borrow pin; eviction removes the mapping and releases cache ownership, returning storage only after the final pin. Pinned blocks may exceed capacity temporarily. A block exceeding its shard budget gets a transient uncached pin. Concurrent misses may read redundantly but only one checked entry is retained; corrupt blocks never enter the cache.

Use a separate count-bounded LRU table cache, default 500 readers; zero disables retention. Readers own handles and resident index/filter metadata, returning borrow pins. Eviction or invalidation removes the mapping to prevent new borrows; close is deferred until all existing borrows drain. Pinned readers may temporarily exceed the target. Report metadata bytes and pinned excess separately. Version and inspection pins, rather than cache residency alone, determine file liveness. Sequential reads, compaction and verification may bypass insertion while using existing hits.

## Alternatives considered

- One global LRU: rejected because all cache activity would contend on one recency structure.
- FIFO eviction: rejected because it ignores whether a block has been reused since insertion.
- Entry-count-only capacity: rejected because 4 KiB-target blocks and other block sizes vary, so counts do not bound memory bytes.
- Evict pinned storage immediately: rejected because active readers could observe invalid memory.

## Consequences

Positive: byte capacity bounds resident data, sharding distributes contention, and pinning preserves active reads. Negative: per-shard capacity can leave unused bytes in one shard while another evicts; pinned blocks can temporarily keep total live memory above the resident-cache target.
