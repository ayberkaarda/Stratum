# 0002. Skip List Concurrency Model

Status: Accepted
Date: 2026-11-30

## Context

The MemTable must support one ordered write stream and concurrent reads without serializing readers. It must use arena-backed storage and preserve internal-key ordering: user key ascending, then sequence descending.

## Decision

Use a single-writer skip list with lock-free readers and unique internal keys; inserting an equal internal key is an invariant violation. Maximum height is 12, branching probability 1/4; a per-MemTable nonzero xorshift32 state seeded from its WAL number chooses heights.

Use managed 1 MiB byte-array arena chunks for immutable key/value payloads, with dedicated oversized chunks for entries exceeding that size. Nodes are integer IDs (0 is null) indexing append-only managed int-array slabs for payload chunk/offset/length, height and forward links. Publish a new immutable slab-directory array with Volatile.Write before publishing any ID in that slab; readers use Volatile.Read to resolve it. Link slots are int32 elements accessed through a Primitives helper using Volatile.Read(ref links[index]) and Volatile.Write(ref links[index], nodeId); never apply volatile operations to a temporary decoded copy of payload bytes. No lookup allocates a per-key object.

Initialize payload and all successor IDs before linking level 0, then link higher levels bottom-up with release stores. Acquire loads let readers see a node only at lower levels temporarily, which remains searchable. Readers never mutate links. Prev re-searches from the head for the strict internal-key predecessor; no back links are stored. All nodes above the captured sequence ceiling are ignored even if already reachable. After every group is fully linked, publish its final ceiling with Volatile.Write, then acknowledge; readers load the ceiling with Volatile.Read on their pinned view.

Group-ceiling updates and all view replacement serialize under the metadata mutex; a replacement inherits the latest boundary, and a retired view is never advanced. Rotation publishes the new read view under that mutex before linking into its new active table. Read views use non-resurrecting Interlocked reference counts and Volatile pointer publication with acquire/recheck retries as in ARCHITECTURE section 2. Iterators pin their version and MemTables; snapshots register only sequence numbers. Flush installation removes the immutable from the current view, then releases its ownership reference. Free its complete arena only when installed or abandoned during shutdown and the final view/job/reader reference reaches zero. No individual node is reclaimed.

## Alternatives considered

- Reader-writer lock around a mutable ordered map: rejected because reads would acquire synchronization and compete with the writer on the hot lookup path.
- Lock-free multi-writer skip list: rejected because the write queue already establishes one writer, while multi-writer insertion adds compare-and-swap complexity without a specified benefit.
- Per-node heap allocation and reclamation: rejected because arena allocation matches the MemTable lifetime and avoids per-entry allocation/reclamation overhead.

- Doubly linked level 0: rejected because reverse-link mutation complicates publication; predecessor re-search keeps one immutable payload and forward-link protocol.

## Consequences

Positive: readers perform ordered traversal without locks, node initialization has an explicit publication boundary, and bulk lifetime management reduces allocation overhead. Negative: correctness depends on preserving single-writer ownership and volatile publication; arena memory remains live until all readers of the MemTable have drained.
