# Stratum architecture

This document defines the engine, desktop Studio and command line architecture. The project specification, sections 3, 4, 6, 7, 8 and 9, governs scope. Decisions made here finalize behavior left open there. Serialized layouts belong to FORMAT.md; references below name its sections rather than reproduce layouts.

## 1. Scope and component map

Stratum is an embedded, ordered byte-key database with atomic write batches, sequence snapshots and a leveled log-structured merge tree. One process owns a database directory exclusively. Keys contain 1–4,096 bytes; values contain 0–4,194,304 bytes. Empty values are valid and distinguishable from deletion. The default comparer orders unsigned bytes lexicographically. Internal ordering compares user keys first, then sequence numbers descending; type breaks otherwise equal internal keys. Sequences use 56 bits, start at 1 and never wrap.

The implementation uses C# 15 and .NET 11 STS. ADR 0001 records the selection over .NET 10 LTS. The engine uses the BCL and System.IO.Hashing only. Abstractions and Engine are trim-safe and AOT-compatible. Nullable analysis, warnings as errors, deterministic builds and centrally pinned dependencies apply throughout. Package patches and the exact SDK are resolved during foundation work rather than asserted by this blueprint.

```mermaid
flowchart TD
    Views[Studio views and controls] --> VM[Studio view models]
    VM --> Facades[Studio service facades]
    Facades --> Engine[Stratum.Engine public entry points]
    CLI[Stratum.Cli command handlers] --> Engine
    Bench[Stratum.Benchmarks] --> Engine
    Engine --> Contracts[Stratum.Abstractions]
    Facades --> Contracts
    CLI --> Contracts
    Engine --> BCL[BCL and System.IO.Hashing]
    Unit[Engine unit and integration tests] --> Engine
    Fuzz[Stratum.Fuzz] --> Engine
    Headless[Studio headless tests] --> VM
```

Arrows mean compile-time dependency. No engine dependency points toward Studio, CLI, tests or benchmarks. Both executable projects reference Engine for construction and Abstractions for contracts. View models reference Studio service contracts and Studio presentation models only. File inspection is a public engine service; neither executable parses engine bytes itself.

| Project or area | Responsibility and direction |
|---|---|
| `Stratum.Abstractions` | Public options, comparer and prefix contracts, snapshots and iterator contracts, diagnostic records and listener contracts; BCL only. Engine-specific resources are supplied through internal implementations. |
| `Stratum.Engine/Primitives` | Encodings, internal keys, arena storage, hashing and default comparer; leaf dependency. Only this area can contain unsafe code, justified by ADR 0012. |
| `Stratum.Engine/IO` | Internal file-system contract, physical and fault-injecting implementations, exclusive locking and platform durability. |
| `Stratum.Engine/Write`, `Wal`, `MemTable` | WriteBatch representation, admission, group commit, WAL records and the single-writer skip list; depend on primitives and I/O. |
| `Stratum.Engine/SSTable` | Block, table and filter readers and builders; depend on primitives and I/O. |
| `Stratum.Engine/Cache` | Block and table ownership and eviction; used by reads and table access. |
| `Stratum.Engine/Version` | Manifest edits, immutable file sets, publication and reference accounting. |
| `Stratum.Engine/Compaction` | Flush, leveled picking, merging and file collection; depends on tables and versions. |
| `Stratum.Engine/Read` | Read views, lookup, iterators and snapshot registry; depends on MemTables, versions, tables and caches. |
| `Stratum.Engine/Recovery` | Open, replay, verification and offline repair; uses the same checked parsers and installers as normal operations. |
| `Stratum.Engine/Diagnostics` | Event dispatch, statistics, metrics and file inspection (`Diagnostics/Inspection`); observers never participate in correctness. |
| `Stratum.Engine/StratumDb.cs` | Public lifetime and operation coordination across these internal components. |
| `Stratum.Studio` | Avalonia MVVM shell, service facades, projections and custom controls. |
| `Stratum.Cli` | System.CommandLine binding, operation handlers and human/JSON rendering; Native AOT on Windows and Linux. |

Within Engine, coordination interfaces prevent cyclic ownership: the version coordinator owns metadata; jobs propose edits; diagnostics consumes immutable descriptions. Implementations remain internal even when tests receive friend access. Runtime types, exceptions and immutable records on the public surface are explicitly defined contracts, not exposed implementation objects.

## 2. Concurrency, ownership and shutdown

The writer loop, one flush worker, one compaction worker and one event dispatcher run as independent asynchronous tasks. They do not reserve dedicated operating-system threads. Reads execute synchronously on the calling thread with positional file reads. Studio runs such calls on background tasks. The interval-sync timer requests a captured appended offset from the writer loop. A single sync task flushes that prefix while append continues; rotation and Always requests join any in-flight sync and ensure their required offsets are durable before proceeding. A completion for an older offset never marks later appends durable.

| Participant | Exclusive responsibility | Synchronization |
|---|---|---|
| Writer loop | Sequence assignment, WAL append, active MemTable mutation, rotation and write visibility | Bounded FIFO channel; one consumer |
| Flush worker | Oldest immutable MemTable to table output | FIFO work queue; immutable input pinned until installation |
| Compaction worker | Automatic and manual compactions | One job at a time; selected files reserved until installation or cleanup |
| Version coordinator | Manifest append/sync, file-number allocation, read-view publication | Short metadata mutex; manifest I/O serialized separately |
| Readers | Point lookup or private iterator state | Pinned immutable read view; skip-list reads use acquire semantics |
| Event dispatcher | Listener callbacks | Bounded drop-oldest channel, one consumer |
| Obsolete collector | Deletion of eligible files | Runs after jobs and reference releases; serialized deletion queue |

No metadata mutex is held across table I/O, callbacks or waiting for queue space. Manifest commits are serialized, with input validation under the metadata mutex before append and atomic publication after successful sync. Only one manifest installer can be in flight. Readers continue using the previous published version during I/O. Read views are immutable reference-counted objects published with `Volatile.Write`. Readers use `Volatile.Read`, acquire a nonzero count with an `Interlocked.CompareExchange` retry loop, and recheck the current pointer; on change they release and retry. A zero count cannot be resurrected; the local managed reference keeps the wrapper accessible during acquisition. No point lookup takes the metadata mutex. Skip-list node links use release stores and acquire loads; node contents are immutable after insertion. Publication of the visible sequence uses `Volatile.Write` only after all entries in a group are linked. Each view owns its sequence ceiling: group completion and view replacement serialize under the metadata mutex so an installation inherits the latest group boundary and the writer updates only the current view with `Volatile.Write`; readers load it with `Volatile.Read` after pinning the view. Rotation publishes a new view carrying the previous ceiling under the metadata mutex before linking any entry in its new active table; retired views retain their last ceiling. Snapshot registration and iterator sequence retention occur under the metadata mutex, capturing the current view and ceiling in that same critical section and coordinated with compaction retention capture. Point reads still use the lock-free acquire/recheck protocol.

`DisposeAsync` closes admission, drains accepted writes, syncs every remaining WAL regardless of the configured sync mode, finishes an in-flight metadata installation, stops scheduling new jobs, and cancels jobs before their installation boundary. It waits for workers and the event dispatcher, invalidates child resources as described below, releases internal handles and finally the lock. Shutdown does not require flushing all MemTables to tables. After background work drains, shutdown invalidates outstanding snapshots, iterators and inspection sessions; their later use throws `ObjectDisposedException`. Each operation holds a lightweight lease, so shutdown waits for calls in flight, releases child pins and then completes. Outstanding handles do not cause disposal to throw. Read-only disposal performs no sync or other write operation. Once shutdown begins, further operations fail. Event delivery has a bounded shutdown drain of five seconds; remaining observational events may be discarded.

An I/O error with uncertain WAL or manifest progress, or any required fsync/flush failure, fail-stops the database for further writes and metadata installation. Never retry a failed fsync to declare success: dirty pages may already have been lost. Existing pinned reads remain available if their data can be read safely; reads encountering corruption return a typed error. There is no attempt to undo a partially written durable record in place. Reopen performs recovery. The first background failure is preserved in statistics and all dependent waiters are released with that failure.

## 3. Write path and admission

```mermaid
flowchart TD
    Validate[Validate and copy batch] --> Admit[Bounded FIFO admission]
    Admit --> Stall[Apply backpressure]
    Stall --> Group[Form FIFO group and reserve sequences]
    Group --> WAL[Append complete logical WAL record]
    WAL --> Sync[Apply group sync requirement]
    Sync --> Apply[Insert all entries into active MemTable]
    Apply --> Publish[Publish final visible sequence]
    Publish --> Complete[Complete accepted callers]
    Complete --> Rotate{MemTable threshold reached?}
    Rotate -->|Yes| Roll[Seal MemTable and start new WAL]
    Roll --> Flush[Queue immutable for flush]
```

1. Validate key/value lengths, comparer and extractor constraints, batch length and sequence capacity. `PutAsync` and `DeleteAsync` construct one-operation batches. Callers retain input memory and do not mutate or dispose a supplied batch until the returned operation completes. After admission permits are obtained, the engine copies the request before enqueueing it; subsequent execution uses only that owned copy. A batch preserves insertion order, including repeated operations on one key. An empty batch succeeds without a sequence, WAL record or sync.
2. Admit into a channel with default capacity 1,024 requests. A separate byte budget, default 64 MiB, bounds queued and in-flight copied batches. Request count and byte permits are obtained before copying into engine-owned storage. A single batch exceeding that budget obtains exclusive byte admission after prior bytes drain, preventing starvation and allowing the maximum supported value size. Validation counts encoded bytes with checked arithmetic before allocation. A batch is limited to 64 MiB encoded and 1,000,000 operations; the first limit reached rejects it. The admission copier holds a short batch lock while reading the batch.
3. Cancellation is honored until admission succeeds. After admission, the operation runs to completion and reports its actual result; cancellation cannot make a successful write appear canceled. A caller never needs to guess whether a canceled result committed. Queue order is admission order, not invocation order across competing callers.
4. Before dequeueing the next group, inspect the published L0 count and immutable queue. With at least 8 L0 files, delay each request once by 1 ms. At 12 L0 files or two pending immutable MemTables, block dequeueing until progress. A flush remains counted until its version edit is installed. Delays are charged per request even when requests later share a group. Thresholds are configurable and validated as `trigger < slowdown < stop`; fatal background failure interrupts a stall. Flush and compaction never wait on write admission, so they can relieve pressure.
5. Drain immediately available requests in FIFO order until adding a request would exceed 1 MiB encoded. Do not add artificial group latency. A request larger than 1 MiB forms its own group. Preserve request boundaries in memory for completion and accounting; persisted operations form one group record with one contiguous sequence interval. Reserve a separate contiguous subrange for each batch. Exhaustion of the 56-bit sequence space rejects further writes without wraparound.
6. Append exactly one complete logical WAL record for the group; see FORMAT.md, WAL. A complete record is the atomic replay unit. Fragment headers and checksums are validated before accepting the group. An append failure prevents visibility and faults the write path.
7. Apply the strongest durability requirement among the group's requests: `Always > Interval > None`. `Always` flushes the WAL to stable storage before visibility and acknowledgement. `Interval` acknowledges after a complete append and MemTable publication, without waiting for the timer; the timer syncs dirty logs at the configured interval, default 100 ms. `None` performs no scheduled sync of its own. Timer latency is a target, not a hard bound under I/O stalls. An `Always` sync also makes all prior appended records in that and older retained segments durable. At WAL rotation, sync the old WAL before any new segment can accept records, preserving a durable prefix across handles.
8. Apply every operation to the active MemTable. Capacity is reserved before append so normal memory exhaustion cannot split publication. Any unexpected apply failure faults the database and leaves the previous visible sequence unchanged; complete groups on disk remain recoverable. Publish the group's final sequence with release semantics, then complete every caller and release admission permits. A concurrent read never captures a sequence in the middle of a group.
9. Once the MemTable crosses its size threshold, rotate before processing another group. A group can exceed the threshold; it is never divided across MemTables. Flush commands and timer requests enter the same writer control stream without consuming user byte permits. Control work is processed even while user dequeueing is stopped by an L0 or immutable stall. Concurrent flush barriers coalesce; rotation waits for an immutable slot rather than exceeding `MaxImmutableMemTables`, while flush progress and timer controls remain runnable.

Sync mode is a per-write override of the database default (`Interval`). File creation, metadata installation, explicit flush barriers and clean shutdown always perform their required durability operations, even for `None`. Acknowledgement implies visibility. It does not imply persistence for `Interval` or `None`; an unacknowledged complete group can also survive a crash.

## 4. MemTable and WAL lifecycle

The active arena-backed skip list has one writer, concurrent lock-free readers and approximate byte accounting including nodes, trailers, keys, values and arena overhead. The default rotation threshold is 32 MiB. Arena chunks and skip-list nodes remain alive until the last read-view reference is released. No node is reclaimed individually. Allocation and growth are amortized, with no per-key managed object on a lookup.

Each MemTable owns exactly one WAL segment. Rotation seals the old table, syncs its WAL, durably creates a fresh numbered WAL, publishes a read view containing the sealed table and new active table, and schedules the sealed table. If fresh WAL creation fails, no writes enter it and the database faults. The old table remains readable and recoverable. The oldest immutable is flushed first; this ordering permits a single durable replay boundary.

Names are `NNNNNN.log` for WALs, `NNNNNN.sst` for tables, `MANIFEST-NNNNNN` for manifests, `NNNNNN.dbtmp` for temporary files, and `CURRENT` and `LOCK` for the two fixed names. Numbers have at least six zero-padded decimal digits and grow without truncation beyond that width. WAL and manifest share 32 KiB physical-block framing; see FORMAT.md sections 5-6 for fragmentation, padding, checksum coverage and WAL record encoding.

Flush replaces the immutable source with an SSTable through one atomic read-view publication. Readers that captured the old view continue to hold the arena; new readers see the table file. An immutable table can be marked installed before its arena is freed. The associated WAL becomes obsolete only after the manifest edit is durable. File numbers for WALs, SSTables, manifests and temporary files come from one counter. Existing directory entries are included when recovering the counter, including obsolete files, so a number is never reused.

LogNumber is the oldest WAL segment that may hold data not yet in tables: replay segments with number >= LogNumber; only numbers < durable LogNumber may be deleted. The initial snapshot carries the first WAL number. Flushing the MemTable owning segment n advances LogNumber to the next MemTable-owned segment. LastSequence is the monotonic high-water mark of assigned sequences defined by FORMAT 7.2, including sequences no longer present after compaction; it never decreases. The installer fills LogNumber and NextFileNumber from the latest coordinator state and LastSequence as max(previous persisted mark, current assigned-sequence high-water mark), never stale job state; all are monotonic. WAL replay checks strict increasing, non-overlapping intervals between accepted WAL records only, without rejecting records merely because they are <= LastSequence. Recovered visible sequence is max(manifest LastSequence, last accepted WAL sequence).

## 5. Tables, filters and compression

Tables are immutable and independently inspectable. Data blocks target 4 KiB before compression and use restart points every 16 entries. Oversized entries form oversized blocks. Index separators must be valid under the configured comparer; the safe fallback is the full last key. The default comparer shortens separators when possible. User-key equivalence must be consistent across comparator ordering and filters.

Every table contains an index, metaindex, properties and a footer. A whole-file key bloom is present only when `BloomBitsPerKey > 0`; a prefix bloom requires an extractor and `PrefixBloomBitsPerKey > 0`. Properties record entry and tombstone counts, internal-key bounds, sequence bounds, raw key and value sizes, comparer/extractor identities, informational compressor names and creation time in UTC. See FORMAT.md sections 8.5, 8.6/8.7, 8.8, 8.9 and 8.10.

`checksum32` is the low 32 bits of XxHash3-64 with seed 0, stored little-endian. WAL and manifest share the same block-fragment framing; see FORMAT.md sections 5-7. Block codecs are None, Deflate at fastest level and Zstd at configurable level 1 by default. Apply the exact integer compression-saving rule of FORMAT 8.3, including the uncompressed-size prefix; otherwise store None. Checksum verification precedes decompression. The reader enforces declared size and maximum expansion bounds before renting memory; see FORMAT.md section 8.3. The built-in Zstd implementation uses the runtime BCL codec, with exact runtime signatures verified during foundation work. No compression package becomes an engine dependency.

Whole-file and optional prefix blooms use FORMAT 8.8 exactly: each density accepts 0 (disabled) or 1..32, independently, default 10. For each enabled filter, bits = max(n * bpk, 64), m_bytes = (bits + 7) / 8, m = m_bytes * 8, and k = clamp((bpk * 69 + 50) / 100, 1, 30), using integer arithmetic. Hash seed-0 XxHash3-64, h1 = low 32 bits and h2 = high 32 bits; probe ((uint32)(h1 + i * h2)) mod m with wrapping arithmetic. Insert distinct user keys and distinct prefixes once, skipping consecutive duplicates and out-of-domain extractions. Missing filters mean may contain; enabled empty sets still have the 64-bit minimum.

A custom comparer must equate keys only when their bytes are equal, because the specified bloom hashes raw bytes. It must be a deterministic total ordering and its name must change whenever ordering changes. The prefix extractor must return the same bytes for the lifetime of a name and declare membership consistent with prefix ordering. Database-level comparer and prefix-extractor identities are persisted in the manifest as well as table properties; comparer mismatch always fails open. Extractor names are sticky: open fails only when both the persisted name (manifest tag 8 or table property) and configured name are non-empty and differ. Opening without an extractor is allowed, retains the recorded name and makes prefix mode unavailable. Files created without a prefix bloom remain valid and are never skipped on that basis.

## 6. Read views, lookup and iterators

A read view contains an active MemTable reference, immutable references newest first, a pinned version and its published sequence ceiling. Readers acquire it through the reference-counted volatile publication protocol in section 2 and then load its ceiling. Ordinary point reads use that ceiling. Explicit snapshots use the current view with the retained snapshot sequence ceiling. Readers ignore entries with larger sequences. The lookup result distinguishes absence from a tombstone internally, so a visible deletion stops the search rather than exposing older values.

`TryGet` validates the key, then searches:

1. Active MemTable, followed by immutable MemTables newest first.
2. L0 overlapping tables by creation file number descending. Flush FIFO and monotonically assigned files make this newest-first order valid.
3. L1 through L6, locating at most one candidate per level by binary search over disjoint user-key ranges.
4. In a table, test the whole-file bloom before reading a data block, use the resident index to select a block, acquire a pinned cache handle, validate/decompress on miss, then search restart points and entries.

The first source containing a visible version supplies the result. Compaction preserves the invariant that overlapping shallower data is newer than deeper data; L0 compaction includes its full overlap closure. A lookup writes only the visible value to the caller's `IBufferWriter<byte>`, returns false without advancing the destination on absence/deletion, and supports an empty successful value. Scratch storage is pooled; the hot path has no per-key heap allocation beyond caller destination growth. Read options and immutable reusable read-view handles do not create per-key objects.

An iterator captures one read view and one sequence for its lifetime, even without an explicit snapshot. It merges active and immutable skip lists, individual overlapping L0 tables and concatenating level iterators with a heap. Its comparator orders internal keys forward or backward as required. It collapses versions per user key at the fixed sequence and suppresses visible tombstones. A direction change rebuilds child positions strictly before or after the current user key to avoid duplicates and omissions. Reverse traversal collects the visible candidate while crossing a user-key run; reversing internal order alone is insufficient.

Bounds are `[LowerBound, UpperBound)` under the user comparer. `Seek` finds the first visible key at or after its argument within bounds. `SeekForPrev` finds the last at or before its argument and below the exclusive upper bound. `SeekToFirst` and `SeekToLast` honor bounds. `Next` and `Prev` on an invalid iterator remain invalid; a seek can restore validity. Movement after disposal fails. Key/value spans and sequence metadata remain valid until the next movement or disposal. Iterator instances are single-consumer and not thread-safe.

Prefix mode supplies extracted prefix bytes, not an arbitrary bytewise start key. It requires a configured extractor and a prefix-contiguous comparer/extractor pair. The extractor provides inclusive lower and optional exclusive upper user-key bounds for that prefix. The engine intersects these with explicit bounds and additionally checks extracted-prefix equality on every returned key. Files with a compatible prefix bloom can be rejected before index or data access; files without one still participate. Both directions and all seek methods apply the same restriction. An empty intersection yields an empty iterator. No prefix bloom is consulted for an unsupported or out-of-domain extraction.

## 7. Versions, snapshots and reclamation

A version is an immutable set of file metadata across seven levels. L0 can overlap; L1–L6 are disjoint in user-key space, including all versions of a boundary key in the same file. Versions own table-file references. Read views own versions and MemTables. The current-version reference, active readers, iterators, verification sessions and jobs all participate in reference accounting. A successful metadata edit creates a new version; it never changes one visible to readers.

Snapshots are stored in a sequence-ordered registry and pin only their sequence number, never a version or MemTable. Acquisition registers the published group boundary. Snapshot reads use the current read view with that ceiling. Iterators independently pin a version and MemTables for their lifetime and register sequence retention, including implicit snapshots. The oldest registered sequence is the compaction retention boundary; without registrations use the current visible sequence. Capture of the boundary and job inputs is atomic with registration under the metadata mutex; a later snapshot cannot request an earlier sequence.

For each user key in a compaction merge, retain every version newer than the boundary and the newest version at or below it. Older versions are redundant. A tombstone can be removed only if its sequence is at or below that boundary and a base-level check proves that no unselected deeper level contains that user key. All older input versions hidden by a removed tombstone are also removed. Iterators and other pinned views may retain obsolete physical files after logical pruning.

Disposing a snapshot removes its registry entry. An iterator created from it acquires independent references and survives snapshot disposal. Disposing either is idempotent. Iterator capture and registration are atomic with compaction retention selection; a disposed explicit snapshot cannot be reused. A snapshot from another database or a disposed snapshot is rejected on new reads. Retention can increase memory, disk occupancy and write amplification; statistics expose pinned versions, snapshots and the oldest retained sequence.

## 8. Flush, compaction and metadata installation

### 8.1 Flush and explicit barriers

The flush worker traverses the oldest sealed MemTable in internal-key order and builds an L0 table. It preserves all entries, including tombstones; pruning is reserved for compaction. It checks table ordering and properties before installation.

The durability sequence is exact:

1. Reserve an output number and register it as pending before creating `NNNNNN.sst` directly under its final name.
2. Write all table content and finish the footer; flush the file to stable storage and close the builder handle.
3. Persist the new file name through ADR 0010: Unix fsyncs its parent directory; Windows uses write-through file creation and flush. No table/WAL uses `.dbtmp`, which is reserved for CURRENT staging.
4. Append one version edit adding the table, advancing LogNumber and recording sequence and file-number watermarks. Flush the manifest to stable storage.
5. Publish the new version and read view atomically, remove the immutable from the current view, and clear the output's pending status.
6. Mark the covered WAL obsolete, close its writer handle and collect it only after the durable edit. Release the worker's MemTable pin; readers may still retain the arena.

No WAL is released after merely writing a table. If a step fails before the manifest commit, the WAL remains authoritative and the output remains unreferenced. A crash after durable edit but before in-memory publication is resolved by manifest replay.

`FlushAsync` places a writer barrier: all previously admitted requests are included, an active nonempty MemTable is rotated, and the call waits until all MemTables through that barrier have durable installed tables. Later writes proceed in the new table and are outside the barrier. A barrier over no data still syncs preceding WAL work. Cancellation cancels waiting, not an accepted write or an installation already in progress.

### 8.2 Picker and merge

There are seven levels, a default 32 MiB target output size, a 256 MiB L1 target and a factor of 10 for successive level targets. Automatic scores are L0 file count divided by 4 and Li bytes divided by its target for L1–L5. L6 is the terminal level and is not selected as an automatic source; its bytes still contribute to occupancy and amplification statistics. Eligible score must be at least one. Highest score wins; ties choose the shallower level. A persisted compact pointer records the largest internal key of the last input and rotates selection within a level; ties in key order use file number.

Select the first file after that level's pointer, wrapping at the end. For L0, expand to the complete transitive overlap closure in L0. Add all overlapping next-level files, then expand source inputs to the resulting user-key range and repeat until stable. Reserve the entire input set. Only one compaction job runs, while flush installation can continue; installation rebases the edit onto the latest version after verifying all reserved inputs still exist. This preserves unrelated flushes.

Merge input iterators in internal order, apply snapshot/tombstone retention, and split outputs near the target size without splitting a user-key run. Cut early when overlap with level `L+2` exceeds ten target file sizes; a large single-key run can exceed that bound and is never split. For L5 to L6 there are no grandparents. A single source file with no next-level overlap qualifies for a trivial move if grandparent overlap also fits the same limit. A trivial move changes only level metadata and the compact pointer, using a synced manifest edit and no table rewrite.

Manual `CompactRangeAsync` uses `[start, end)`, with null endpoints unbounded. It obtains its writer barrier and awaits the required flush before occupying the compaction worker, then queues behind current work and compacts intersecting ranges progressively toward L6, refreshing selection after each installation. Existing lower-level overlap can extend physical work beyond requested endpoints. It completes when data admitted before its writer barrier and intersecting the range has been flushed and considered through the levels; later writes are outside its completion guarantee. Automatic L0 compaction preempts queued manual steps between installations. Cancellation stops scheduling additional jobs and discards an uninstalled output safely.

### 8.3 Compaction commit and manifest rollover

Compaction writes each output directly under its final name through the same pending-output registration, file-sync and name-persistence sequence as flush. Every output name must be durable before appending a single manifest edit that adds all outputs, removes all inputs and advances the compact pointer. Sync that edit, then atomically publish the replacement version. Only then mark inputs obsolete. An edit is the indivisible metadata commit unit; a partial edit never installs a subset of its files. Output files from an interrupted pre-commit job are orphans. Input files remain live until both durable removal and reference eligibility permit deletion.

At more than 64 MiB, roll the manifest under serialized installation: reserve separate manifest and CURRENT staging numbers, write a complete snapshot edit to a new manifest, flush the file, make its directory entry durable, write the new manifest name into the separately reserved CURRENT staging `.dbtmp`, flush it, atomically replace `CURRENT`, and sync the directory on Unix. Windows uses write-through replacement. Only after this sequence can the old manifest become obsolete and new edits target the new manifest. The snapshot contains the current file set, identities, compact pointers, LogNumber and allocation/sequence watermarks. This same rollover routine runs on every writable open after recovery; the snapshot carries ComparerName, LogNumber, NextFileNumber, LastSequence, compact pointers, all live files, the sticky extractor name and SnapshotMarker. See FORMAT.md, Manifest, and FORMAT.md, CURRENT.

The diagram uses temporary outputs to mean pending files already created under their final names; its rename stage denotes name persistence. The exact I/O sequence above governs: SSTables and WALs do not undergo temporary-file renames.

```mermaid
sequenceDiagram
    participant Job
    participant FS as File system
    participant Man as Manifest installer
    participant Ver as Version coordinator
    Job->>FS: Write temporary outputs and sync files
    Job->>FS: Rename outputs and persist directory entries
    Job->>Man: Submit validated atomic edit
    Man->>FS: Append edit and sync manifest
    Man->>Ver: Publish new immutable version
    Ver-->>Job: Installation complete
    Job->>Ver: Release inputs and pending output pins
    Ver->>FS: Delete only unreferenced obsolete files
```

## 9. Open, recovery and crash contract

Open accepts a directory and acquires LOCK exclusively before reading mutable metadata. A second open fails with DatabaseLockedException, including another open in the same process. Creation requires CreateIfMissing. If CURRENT is absent and the directory contains only LOCK, recognized `.dbtmp`, manifests and empty `.log` files, with no table or nonempty log, it is an interrupted creation: when CreateIfMissing is true, remove those staging files (never LOCK), persist cleanup and initialize durably. Otherwise missing CURRENT is corruption; unrelated files are never deleted. Initialize with a synced initial manifest and durable CURRENT before traffic. ReadOnly never creates a database, repairs interrupted creation or creates LOCK; it requires an existing LOCK and holds its exclusive handle without writing it.

Recovery proceeds as follows:

1. Read and validate CURRENT and its manifest snapshot plus complete edits, identities, ranges, references and invariants. Each manifest edit is synced before the next is appended. Under FORMAT 5.4, ignore a torn tail when no complete valid logical record exists after the damage, including when valid Middle/Last fragments of the same unfinished final record follow it, without modifying the old file. All other manifest corruption fails open regardless of ParanoidChecks.
2. Enumerate recognized numbered files to recover the shared-counter high-water mark, including obsolete and staging numbers. Pin referenced tables; missing references are corruption.
3. Select WAL segments with number >= LogNumber in increasing number order. Validate framing, checksums, lengths, counts and strictly increasing non-overlapping WAL sequence intervals. Validate a whole logical record before applying it. Do not compare its first sequence against LastSequence as a replay rejection test; restore the visible sequence to max(LastSequence, last accepted WAL sequence).
4. During replay of the highest-numbered WAL, stop at the first checksum or framing defect. Discard the affected record and the entire remaining segment, even if complete records follow. Truncate at that record's start and flush the truncation before any recovery flush or LogNumber advancement. Report the exact discarded bytes through an event of kind `BackgroundError` with `Operation = "recovery"` and `DiscardedBytes` set to that count, and through VerifyReport. This is point-in-time recovery for an unsynced suffix, independent of ParanoidChecks.
5. Earlier segments were fsynced before roll: damage there is media corruption. ParanoidChecks true (default) fails open with a corruption exception; false reports the damaged range, skips the damaged logical record and continues at safe FORMAT 5.3 resynchronization boundaries. Never join fragments across gaps. The normal prefix contract excludes this opt-in salvage.
6. In writable recovery, give each recovered segment its own MemTable; never combine segments in one MemTable or split a segment across MemTables. Replay a complete segment before testing the memory threshold, allowing its MemTable to exceed that threshold during replay. Flush every non-last recovered segment and durably name its table before step 7, accumulating its edit in the recovered in-memory version. Do not append to the old manifest, especially after a torn tail; retain all replay WALs and pending outputs until the fresh snapshot and CURRENT commit in step 7. Keep the last recovered MemTable and its WAL active if below threshold, appending only after any required truncation is durable; LogNumber continues to protect it. If full, flush it and create a fresh durably named WAL. The fresh snapshot in step 7 sets LogNumber to the last recovered segment if it stays active, or to the fresh WAL otherwise. On crash, recovery can safely repeat.
7. Reserve distinct fresh manifest and CURRENT staging numbers, include both allocations in NextFileNumber, write one snapshot edit of the recovered state, flush and persist its name, then replace CURRENT using FORMAT 4.2 with a separately numbered staging file. Only after CURRENT is durable mark the old manifest obsolete, collect proven orphans and temporary files, publish the recovered view, start workers and admit traffic.

ReadOnly bypasses every write path above: replay into memory without truncation, flush, manifest switch, file deletion, WAL append, directory cleanup or background write work. It uses the same in-memory replay cutoff and identity checks; mutation APIs fail with a read-only error. Offline static VerifyAsync takes the lock and parses files without requiring a successful normal open, accumulating findings even when CURRENT, the manifest or WAL is corrupt. For untrusted lengths it uses bounded traversal and reports incomplete coverage rather than guessing. It reports both actual recovery discard counts retained by an open session and prospective discarded suffix bytes in offline mode.



For an uncorrupted storage device honoring successful durability primitives, crash recovery yields the application of a prefix of the committed batch order. That prefix includes every batch acknowledged with `Always`; no batch is partially applied. A complete WAL group can recover even if its caller never received acknowledgement. `Interval` and `None` acknowledgements can be lost only as a suffix following the last durable boundary. WAL rotation syncs the previous segment, and an `Always` group syncs its preceding record prefix, so later durable groups cannot survive while earlier groups are missing. Durable manifest edits reference only durably named tables, and retired WAL coverage is contiguous.

This contract covers abrupt process exit and power loss under those filesystem guarantees. It does not promise recovery from silent media corruption, externally modified files, unsupported filesystem durability or opt-in salvage. Successful metadata sync is the installation point, regardless of whether the process published it in memory before crashing. Explicit `FlushAsync` and clean close create durable boundaries for all included batches.

## 10. Obsolete files, verification and repair

Collection tracks the union of files in every live version, pending outputs, replay inputs, inspection sessions and current metadata. Eligible deletions are SSTables absent from the union of live versions and all other pins (a trivial move keeps its file live), WALs with number < durable LogNumber, replaced manifests after durable `CURRENT`, and unreferenced numbered temporary/orphan files after recovery. Cache entries do not make a logically obsolete file live indefinitely: remove its table-cache mapping first, wait for borrowed handles and version pins, then close handles and delete. Block-cache entries for it are invalidated lazily by file identity or removed eagerly; file numbers are never reused.

Deletion failure is reported and retried on later collections with capped exponential delay from 100 ms to 30 seconds; it does not revert the installed version. On Unix, sync the directory after a deletion batch for durable reclamation. On Windows, close every handle before deletion; a crash can leave redundant files, which recovery collects again. `LOCK`, `CURRENT`, unrelated directory files and the active manifest are never deletion candidates.

`VerifyAsync` captures and pins a live file-set boundary, including active and retained WALs and the manifest through a writer barrier. It syncs that WAL boundary to avoid racing an append and validates only complete bytes through the boundary while writes may continue. It checks every checksum and structural length in captured live tables, logs and manifest, all index handles and table ordering, properties versus contents, comparer/extractor identities, L1–L6 range disjointness, manifest references and replay sequence continuity. Validation never mutates data; the live boundary sync is an explicit durability operation and is omitted for a read-only session, which uses its fixed captured lengths. It returns a structured finding for each error and a completeness flag if canceled or an inaccessible file prevented a full traversal.

`RepairAsync` is a static offline operation, acquires the same exclusive lock and is never automatic during open. It preserves original files, reads all surviving candidate SSTables with full checksum validation, and salvages independently validated table blocks and complete WAL records. It deduplicates equal internal keys, choosing the higher file number on conflicting bytes and reporting each conflict. It never renumbers surviving sequences. Out-of-order groups, fragment gaps, unreadable blocks and uncertain coverage are reported as exact file/offset ranges with a reason; unknown operation counts remain explicitly unknown in the report rather than being estimated.

Repair keeps the database directory flat. It returns all findings and preserved-file names in RepairReport and optionally writes the report to a caller-supplied path outside the database directory. It creates no evidence subdirectory. Originals remain intact until replacement metadata is durable; their numbers are pinned during repair. The report lists files left intact at return and identifies excluded inputs; later normal orphan collection may remove excluded recognized files. A report path stores diagnostics, not copies of data.

Repair merges all salvaged sources into a single internal-key-sorted run before writing fresh L0 outputs. Cut only between distinct user keys; resulting L0 files have disjoint user-key ranges, so arbitrarily interleaved salvaged sequences cannot make file-number lookup return stale values. Verify this repair-output invariant before installation. Preserve original sequences and raise LastSequence to max(previous known high-water mark, recovered sequences); if damaged metadata makes the previous high-water mark unknowable, report the uncertainty and loss of the normal prefix guarantee. Install a fresh snapshot manifest and CURRENT through the normal durability sequence. Interrupted, uninstalled repair outputs remain orphans. Salvage cannot guarantee the normal batch-prefix contract or identify all lost bytes. Caller-supplied comparer/extractor identities must satisfy the normal identity rules.



## 11. Platform durability and I/O

All file operations pass through internal `IFileSystem`, including create, open, positional read/write, truncate, rename, delete, enumerate, lock and durable flush. Physical I/O uses `RandomAccess` and `SafeFileHandle`; pooled buffers use spans, memory and buffer writers. Hot paths use neither BinaryReader/BinaryWriter nor LINQ. The in-memory implementation models file contents separately from persisted contents and directory entries; it can lose unsynced state, tear a final write or fail at every write/sync boundary.

`PlatformDurability` is the sole native interop boundary. Tables, WALs and manifests are created directly under final names, registered pending and flushed before references or acknowledgements. Unix uses fsync on file contents and on a parent directory opened with O_RDONLY | O_DIRECTORY. Windows creates new files with CREATE_NEW and FILE_FLAG_WRITE_THROUGH, writes contents and flushes with RandomAccess.FlushToDisk or FileStream.Flush(true). CURRENT alone uses a separately numbered `.dbtmp`, flushed before MoveFileEx with MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH; Unix additionally fsyncs the directory after rename. ADR 0010 defines creation, append, truncate and delete sequences. Engine data handles use FileShare.Read | FileShare.Delete; inspection handles use FileShare.ReadWrite | FileShare.Delete.

Only these durability calls use `LibraryImport` interop, preserving AOT compatibility. All other OS access uses the BCL. Failure of a required flush or atomic replacement fail-stops writes and metadata installation; never retry a failed fsync to claim durability. Unsupported durability never silently downgrades. Windows and Linux are tested; macOS must compile and follows the Unix abstraction without a tested-platform claim. ADR 0010 records the precise platform contract. LOCK is held by a lifetime FileShare.None handle; stale file existence does not imply ownership. Unix runtime locking is advisory and can be disabled by DOTNET_SYSTEM_IO_DISABLEFILELOCKING; reject that configuration, retain a same-process canonical-directory registry, and support only local filesystems with reliable locking and durability. macOS needs F_FULLFSYNC to flush device caches beyond ordinary fsync; it remains compile-only without a tested durability claim.

## 12. Caches

The block cache is a 16-shard byte-capacity LRU, default total capacity 64 MiB. Its key includes database identity, file number and block offset; its charge includes decompressed bytes and entry overhead. Each shard owns its lock and LRU list. A hit returns a reference-counted pin; eviction removes the mapping and defers buffer return until the last pin is released. Capacity is a residency target: pinned blocks can exceed it temporarily. A block larger than its shard capacity is read into a transient pin and not inserted. Concurrent misses can read redundantly; only one validated entry is retained. Corrupt blocks never enter the cache.

The table cache defaults to 500 readers; zero disables reader retention. Entries own file handles and resident index/filter metadata, use LRU eviction and return borrow pins. Pinned readers may exceed the target temporarily; an evicted mapping closes only after its last borrow. Metadata bytes and pinned excess are separately observable. Invalidating a file prevents new borrows before collection. Data blocks use the block cache and are not retained twice in the table reader. Normal read options can bypass cache insertion for sequential scans, verification and compaction; hits can still be used. ADR 0009 records both policies.

## 13. Events, statistics and metrics

Every database instance publishes a `Meter` named `Stratum.Engine`, version `1.0.0`. Measurements carry a configured low-cardinality database label, never paths, keys, values or file names. Histograms record individual observations; gauges expose current state; counters are monotonic totals. All ratios are dimensionless and zero when their denominator is zero. `GetStats` returns one internally consistent metadata snapshot plus sampled cumulative counters. Metrics callbacks use atomics or short snapshots and perform no file I/O.

| Instrument name | Unit | Kind | Meaning |
|---|---|---|---|
| `stratum.write.latency` | `s` | Histogram<double> | Invocation to completion for accepted write requests, including queue and stalls |
| `stratum.read.latency` | `s` | Histogram<double> | Point-read duration |
| `stratum.iterator.move.latency` | `s` | Histogram<double> | Seek and move duration |
| `stratum.write.operations` | `{operation}` | Counter<long> | Successfully visible put/delete operations |
| `stratum.read.operations` | `{operation}` | Counter<long> | Completed point reads, including misses |
| `stratum.iterator.entries` | `{entry}` | Counter<long> | Visible entries returned by iterator movement |
| `stratum.write.user.bytes` | `By` | Counter<long> | Accepted key/value bytes, excluding internal metadata |
| `stratum.wal.bytes` | `By` | Counter<long> | Physical WAL bytes appended, including framing and padding |
| `stratum.flush.bytes` | `By` | Counter<long> | Physical table bytes produced by flush |
| `stratum.compaction.read.bytes` | `By` | Counter<long> | Physical table bytes read by compaction |
| `stratum.compaction.write.bytes` | `By` | Counter<long> | Physical table bytes produced by compaction |
| `stratum.write.amplification` | `1` | ObservableGauge<double> | WAL plus flush plus compaction output bytes divided by user bytes since open |
| `stratum.read.amplification` | `1` | ObservableGauge<double> | Data-block probes divided by completed point reads since open, including cached probes |
| `stratum.space.amplification` | `1` | ObservableGauge<double> | Current live SSTable bytes divided by estimated logical visible key/value bytes |
| `stratum.cache.requests` | `{request}` | Counter<long> | Block-cache lookups |
| `stratum.cache.hits` | `{hit}` | Counter<long> | Block-cache hits |
| `stratum.cache.hit.ratio` | `1` | ObservableGauge<double> | Block-cache hits divided by requests since open |
| `stratum.cache.resident.bytes` | `By` | ObservableGauge<long> | Mapped block-cache charge |
| `stratum.cache.pinned.bytes` | `By` | ObservableGauge<long> | Unique cached or transient bytes with pins |
| `stratum.table.cache.entries` | `{entry}` | ObservableGauge<long> | Mapped open table readers |
| `stratum.table.cache.metadata.bytes` | `By` | ObservableGauge<long> | Resident table index/filter metadata |
| `stratum.bloom.checks` | `{check}` | Counter<long> | Whole-key and prefix filter consultations, tagged by filter kind |
| `stratum.bloom.useful` | `{rejection}` | Counter<long> | Negative filter results avoiding a file probe |
| `stratum.bloom.useful.ratio` | `1` | ObservableGauge<double> | Useful negatives divided by checks since open |
| `stratum.stall.duration` | `s` | Counter<double> | Wall-clock time with writer slowdown or stop active; states never double-count |
| `stratum.stall.transitions` | `{transition}` | Counter<long> | Stall state changes, tagged by reason |
| `stratum.l0.files` | `{file}` | ObservableGauge<long> | Current installed L0 file count |
| `stratum.compaction.pending.bytes` | `By` | ObservableGauge<long> | Sum of bytes above L1–L5 targets plus L0 bytes at trigger |
| `stratum.memtable.bytes` | `By` | ObservableGauge<long> | Current active plus immutable arena charge |
| `stratum.memtable.immutable.count` | `{table}` | ObservableGauge<long> | Pending immutable count |
| `stratum.write.queue.requests` | `{request}` | ObservableGauge<long> | Admitted, not completed requests |
| `stratum.write.queue.bytes` | `By` | ObservableGauge<long> | Admission bytes currently reserved |
| `stratum.snapshots` | `{snapshot}` | ObservableGauge<long> | Explicit live snapshots |
| `stratum.versions.pinned` | `{version}` | ObservableGauge<long> | Distinct live pinned versions |
| `stratum.events.dropped` | `{event}` | Counter<long> | Events discarded by bounded dispatch |
| `stratum.background.errors` | `{error}` | Counter<long> | Background job or callback failures |

Space-amplification denominator is an estimate maintained from observed current-key accounting and refreshed by complete scans; `EngineStats` exposes the estimate's timestamp and validity. The estimate starts invalid after open and becomes valid after a full current-view scan; subsequent observed writes update it approximately. An invalid estimate produces a zero gauge and a false validity flag rather than an asserted measurement. It never forces a foreground full scan. Studio throughput uses counter deltas; latency percentiles use its bounded histogram aggregation window, default 60 seconds. No percentile is inferred from a mean.

Events are immutable records with monotonically increasing event ID, UTC timestamp, database label and published version ID. Flush and compaction begin/end include job ID, input/output file descriptions, byte counts, duration and terminal status. Stall events contain previous/new state and reason. WAL roll includes old/new number. Background errors contain operation, typed error code and message. Recovery and repair corruption findings also appear in their reports. A failed job emits a terminal end event followed by a background-error event.

Default dispatch capacity is 1,024, with drop-oldest behavior. One configured listener runs serially on the dispatcher task, off all storage paths. Callback exceptions are caught, counted and retained as the last listener error without recursively emitting callback-error events. Dropped IDs are detectable; Studio refreshes `DescribeCurrentVersion` and `GetStats` rather than treating events as a complete state log. Events and metrics never acknowledge writes, decide retention or control installation.

## 14. Final public API

The signatures below define the application-facing contract. Types live in namespace `Stratum`; contracts and resource base classes are in Abstractions; `WriteBatch`, `StratumDb` and `StratumInspection` are in Engine. Abstract resource classes have no public constructors and are returned only by the engine. Records contain owned immutable data; arrays and memory supplied through options are copied when opening or creating a read. Ordinary synchronous reads and movements throw typed I/O/corruption errors rather than hiding them in a false result. Optional parameters and defaults shown here are binding.

### 14.1 Database, batches and read resources

```csharp
public sealed class StratumDb : IAsyncDisposable
{
    public static ValueTask<StratumDb> OpenAsync(
        string path, StratumOptions options, CancellationToken ct = default);
    public ValueTask PutAsync(ReadOnlyMemory<byte> key, ReadOnlyMemory<byte> value,
        WriteOptions? options = null, CancellationToken ct = default);
    public ValueTask DeleteAsync(ReadOnlyMemory<byte> key,
        WriteOptions? options = null, CancellationToken ct = default);
    public ValueTask WriteAsync(WriteBatch batch,
        WriteOptions? options = null, CancellationToken ct = default);
    public bool TryGet(ReadOnlySpan<byte> key, IBufferWriter<byte> destination,
        ReadOptions? options = null);
    public StratumIterator CreateIterator(ReadOptions? options = null);
    public Snapshot AcquireSnapshot();
    public ValueTask FlushAsync(CancellationToken ct = default);
    public ValueTask CompactRangeAsync(ReadOnlyMemory<byte>? start,
        ReadOnlyMemory<byte>? end, CancellationToken ct = default);
    public ValueTask<VerifyReport> VerifyAsync(CancellationToken ct = default);
    public static ValueTask<VerifyReport> VerifyAsync(string path,
        StratumOptions options, CancellationToken ct = default);
    public static ValueTask<RepairReport> RepairAsync(string path,
        StratumOptions options, string? reportPath = null, CancellationToken ct = default);
    public ValueTask<SstInspection> OpenSstAsync(ulong fileNumber,
        InspectionOptions? options = null, CancellationToken ct = default);
    public ValueTask<LogInspection> OpenWalAsync(ulong fileNumber,
        InspectionOptions? options = null, CancellationToken ct = default);
    public ValueTask<LogInspection> OpenManifestAsync(
        InspectionOptions? options = null, CancellationToken ct = default);
    public EngineStats GetStats();
    public VersionDescription DescribeCurrentVersion();
    public ValueTask DisposeAsync();
}

public sealed class WriteBatch : IDisposable
{
    public WriteBatch(int initialCapacity = 4096);
    public int Count { get; }
    public long EncodedSize { get; }
    public WriteBatch Put(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value);
    public WriteBatch Delete(ReadOnlySpan<byte> key);
    public void Clear();
    public void Dispose();
}

public abstract class StratumIterator : IDisposable
{
    public abstract bool IsValid { get; }
    public abstract ReadOnlySpan<byte> Key { get; }
    public abstract ReadOnlySpan<byte> Value { get; }
    public abstract ulong Sequence { get; }
    public abstract ulong SnapshotSequence { get; }
    public abstract void SeekToFirst();
    public abstract void SeekToLast();
    public abstract void Seek(ReadOnlySpan<byte> target);
    public abstract void SeekForPrev(ReadOnlySpan<byte> target);
    public abstract void Next();
    public abstract void Prev();
    public abstract void Dispose();
}

public abstract class Snapshot : IDisposable
{
    public abstract ulong Sequence { get; }
    public abstract DateTimeOffset CreatedAt { get; }
    public abstract bool IsDisposed { get; }
    public abstract void Dispose();
}
```

`WriteBatch` is owned by Stratum.Engine and stores the FORMAT 6.4 representation, byte-identical to a WAL payload after assigning its sequence header, with checked size/count limits. It copies spans on insertion, owns its storage, supports clear/reuse after an operation completes, and is not safe for concurrent mutation. Invalid iterator access to `Key`, `Value` or `Sequence` throws `InvalidOperationException`. Get returns value bytes only; Studio obtains sequence metadata by a one-key iterator using the same snapshot. Maintenance cancellation affects waiting and uninstalled work; durable edits are never rolled back by cancellation.

### 14.2 Options and extension contracts

```csharp
public enum SyncMode { None, Interval, Always }
public enum BlockCompression : byte { None = 0, Deflate = 1, Zstd = 2 }

public sealed record StratumOptions
{
    public bool ReadOnly { get; init; } = false;
    public bool CreateIfMissing { get; init; } = true;
    public bool ErrorIfExists { get; init; } = false;
    public bool ParanoidChecks { get; init; } = true;
    public IKeyComparer Comparer { get; init; } = BytewiseKeyComparer.Instance;
    public IPrefixExtractor? PrefixExtractor { get; init; }
    public SyncMode SyncMode { get; init; } = SyncMode.Interval;
    public TimeSpan SyncInterval { get; init; } = TimeSpan.FromMilliseconds(100);
    public long MemTableBytes { get; init; } = 32L * 1024 * 1024;
    public int WriteQueueCapacity { get; init; } = 1024;
    public long WriteQueueBytes { get; init; } = 64L * 1024 * 1024;
    public int GroupCommitBytes { get; init; } = 1024 * 1024;
    public int MaxBatchBytes { get; init; } = 64 * 1024 * 1024;
    public int MaxBatchOperations { get; init; } = 1_000_000;
    public int MaxImmutableMemTables { get; init; } = 2;
    public int L0CompactionTrigger { get; init; } = 4;
    public int L0SlowdownTrigger { get; init; } = 8;
    public int L0StopTrigger { get; init; } = 12;
    public TimeSpan WriteSlowdown { get; init; } = TimeSpan.FromMilliseconds(1);
    public long TargetFileBytes { get; init; } = 32L * 1024 * 1024;
    public long Level1Bytes { get; init; } = 256L * 1024 * 1024;
    public int LevelSizeMultiplier { get; init; } = 10;
    public int DataBlockBytes { get; init; } = 4096;
    public int BloomBitsPerKey { get; init; } = 10;
    public int PrefixBloomBitsPerKey { get; init; } = 10;
    public BlockCompression Compression { get; init; } = BlockCompression.Zstd;
    public int ZstdLevel { get; init; } = 1;
    public long BlockCacheBytes { get; init; } = 64L * 1024 * 1024;
    public int BlockCacheShards { get; init; } = 16;
    public int TableCacheCapacity { get; init; } = 500;
    public int EventQueueCapacity { get; init; } = 1024;
    public IEngineEventListener? EventListener { get; init; }
    public string MetricsLabel { get; init; } = "default";
}

public sealed record WriteOptions
{
    public SyncMode? SyncMode { get; init; }
}

public sealed record ReadOptions
{
    public Snapshot? Snapshot { get; init; }
    public ReadOnlyMemory<byte>? LowerBound { get; init; }
    public ReadOnlyMemory<byte>? UpperBound { get; init; }
    public ReadOnlyMemory<byte>? Prefix { get; init; }
    public bool FillCache { get; init; } = true;
}

public interface IKeyComparer
{
    string Name { get; }
    int Compare(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right);
    void FindShortestSeparator(ReadOnlySpan<byte> start,
        ReadOnlySpan<byte> limit, IBufferWriter<byte> destination);
    void FindShortSuccessor(ReadOnlySpan<byte> key, IBufferWriter<byte> destination);
}

public sealed class BytewiseKeyComparer : IKeyComparer
{
    public static BytewiseKeyComparer Instance { get; }
    public string Name { get; }
    public int Compare(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right);
    public void FindShortestSeparator(ReadOnlySpan<byte> start,
        ReadOnlySpan<byte> limit, IBufferWriter<byte> destination);
    public void FindShortSuccessor(ReadOnlySpan<byte> key, IBufferWriter<byte> destination);
}

public interface IPrefixExtractor
{
    string Name { get; }
    bool InDomain(ReadOnlySpan<byte> key);
    ReadOnlySpan<byte> ExtractPrefix(ReadOnlySpan<byte> key);
    PrefixBounds GetBounds(ReadOnlySpan<byte> prefix);
}

public sealed record PrefixBounds(
    ReadOnlyMemory<byte> LowerInclusive, ReadOnlyMemory<byte>? UpperExclusive);

internal interface IBlockCompressor
{
    string Name { get; }
    BlockCompression Type { get; }
    int GetMaxCompressedLength(int inputLength);
    bool TryCompress(ReadOnlySpan<byte> source, Span<byte> destination,
        out int bytesWritten);
    bool TryDecompress(ReadOnlySpan<byte> source, Span<byte> destination,
        out int bytesWritten);
}
```

Options are validated and frozen on open. ReadOnly takes precedence over CreateIfMissing and starts no write workers; write, flush, compaction and repair-through-session calls fail with ReadOnly. Sizes and capacities are positive except block-cache bytes and table-cache capacity may be zero to disable insertion, and each bloom density accepts 0..32. Shard count is a power of two. `MaxBatchBytes` must not exceed 67108864 bytes, `GroupCommitBytes` must not exceed `MaxBatchBytes` or admission bytes, and `DataBlockBytes` must be in 1..8388608; oversized requests follow exclusive admission rules. Level multiplier exceeds one; slowdown can be zero. Zstd level must be accepted by the selected BCL codec. Data restart interval is fixed at 16 and manifest rollover at 64 MiB. BytewiseKeyComparer.Name is "stratum.bytewise". Comparer and configured extractor names are stable, non-empty 1..255-byte UTF-8 strings. Comparer mismatch always fails. Extractor mismatch fails only when configured and recorded names are both non-empty and differ; the persisted name stays sticky when opening without an extractor. Tuning changes are compatible; compressor names are informational only. There are exactly seven levels.

Comparer shortening writes a key greater than or equal to start and less than limit; writing start unchanged is valid when start < limit; equal user keys bypass shortening. Successor writes a key greater than or equal to its argument. Extension implementations must be deterministic, thread-safe and nonblocking. Extracted spans alias only their input; out-of-domain keys remain valid database keys but do not enter the prefix bloom or match prefix mode. `GetBounds` returns owned bytes and must exactly enclose all matching keys. Prefix extractors that cannot ensure contiguous ranges cannot be configured. Compressor methods return false for insufficient output space; malformed compressed bytes produce `StratumCorruptionException`. The supported compressor set is closed to the three format IDs; `IBlockCompressor` standardizes implementations and tests without admitting unknown persisted codec IDs.

Read bounds and prefix affect iterators only; `TryGet` rejects those fields instead of silently ignoring them. `TryGet` accepts snapshot and cache policy. Checksums cannot be disabled through read options. Public argument errors use standard argument exceptions. Storage errors derive from `StratumException`, with stable codes `Locked`, `Corruption`, `Io`, `IdentityMismatch`, `BackgroundFailure`, `SequenceExhausted`, `ReadOnly` and `Disposed`. `DatabaseLockedException` and `StratumCorruptionException` specialize that base. Corruption carries a relative file name and offset, not key/value content.

### 14.3 Inspection, descriptions and reports

```csharp
public static class StratumInspection
{
    public static ValueTask<SstInspection> OpenSstAsync(string path,
        InspectionOptions? options = null, CancellationToken ct = default);
    public static ValueTask<LogInspection> OpenWalAsync(string path,
        InspectionOptions? options = null, CancellationToken ct = default);
    public static ValueTask<LogInspection> OpenManifestAsync(string path,
        InspectionOptions? options = null, CancellationToken ct = default);
}

public sealed record InspectionOptions
{
    public IKeyComparer Comparer { get; init; } = BytewiseKeyComparer.Instance;
    public IPrefixExtractor? PrefixExtractor { get; init; }
}

public abstract class SstInspection : IAsyncDisposable
{
    public abstract SstFooter Footer { get; }
    public abstract SstProperties Properties { get; }
    public abstract IReadOnlyList<IndexEntry> Index { get; }
    public abstract IReadOnlyList<BlockDescription> Blocks { get; }
    public abstract BloomDescription Bloom { get; }
    public abstract IAsyncEnumerable<InspectedEntry> ReadBlockAsync(
        BlockHandle block, CancellationToken ct = default);
    public abstract ValueTask<VerifyReport> VerifyAsync(CancellationToken ct = default);
    public abstract ValueTask DisposeAsync();
}

public abstract class LogInspection : IAsyncDisposable
{
    public abstract LogKind Kind { get; }
    public abstract long CapturedLength { get; }
    public abstract IAsyncEnumerable<InspectedLogRecord> ReadRecordsAsync(
        CancellationToken ct = default);
    public abstract ValueTask<VerifyReport> VerifyAsync(CancellationToken ct = default);
    public abstract ValueTask DisposeAsync();
}

public enum BlockKind { Data, KeyFilter, PrefixFilter, Properties, Metaindex, Index }
public enum LogKind { Wal, Manifest }
public enum EntryType : byte { Delete = 0, Put = 1 }
public enum ChecksumStatus { Valid, Invalid, NotChecked }
public enum FindingSeverity { Information, Warning, Error }
public sealed record BlockHandle(ulong Offset, ulong Size);
public sealed record SstFooter(uint FormatVersion, ulong Magic,
    BlockHandle Index, BlockHandle Metaindex);
public sealed record IndexEntry(ReadOnlyMemory<byte> Separator, BlockHandle Block);
public sealed record BlockDescription(BlockHandle Handle, BlockKind Kind,
    BlockCompression Compression, long StoredBytes, long UncompressedBytes,
    ChecksumStatus Checksum);
public sealed record SstProperties(ulong Entries, ulong Tombstones,
    ReadOnlyMemory<byte> SmallestInternalKey, ReadOnlyMemory<byte> LargestInternalKey,
    ulong SmallestSequence, ulong LargestSequence, ulong RawKeyBytes,
    ulong RawValueBytes, string ComparerName, string CompressorName,
    string? PrefixExtractorName, DateTimeOffset CreatedAt, ulong DataBlocks,
    int FilterBitsPerKey, IReadOnlyDictionary<string, ReadOnlyMemory<byte>> RawProperties);
public sealed record BloomDescription(long KeyBits, int KeyProbes,
    long PrefixBits, int PrefixProbes, string? PrefixExtractorName);
public sealed record InspectedEntry(ReadOnlyMemory<byte> Key,
    ReadOnlyMemory<byte> Value, ulong Sequence, EntryType Type);
public sealed record InspectedLogRecord(long Offset, long PhysicalBytes,
    ChecksumStatus Checksum, bool TornTail, ulong? FirstSequence,
    IReadOnlyList<InspectedEntry> Entries, VersionEditDescription? VersionEdit,
    IReadOnlyList<InspectionFinding> Findings);
public sealed record FileDescription(ulong Number, int Level, long SizeBytes,
    ReadOnlyMemory<byte> SmallestKey, ReadOnlyMemory<byte> LargestKey,
    ulong SmallestSequence, ulong LargestSequence);
public sealed record VersionDescription(ulong Id, ulong VisibleSequence,
    ulong LogNumber, ulong ManifestNumber, IReadOnlyList<ulong> LiveWalNumbers,
    IReadOnlyList<FileDescription> Files,
    IReadOnlyList<CompactionPointer> CompactPointers);
public sealed record CompactionPointer(int Level, ReadOnlyMemory<byte> InternalKey);
public sealed record VersionEditDescription(bool IsSnapshot,
    IReadOnlyList<FileDescription> Added,
    IReadOnlyList<RemovedFile> Removed,
    IReadOnlyList<CompactionPointer> CompactPointers,
    ulong? LogNumber, ulong? LastSequence, ulong? NextFileNumber,
    string? ComparerName, string? PrefixExtractorName);
public sealed record RemovedFile(int Level, ulong Number);
public sealed record InspectionFinding(FindingSeverity Severity, string Code,
    string FileName, long Offset, long Length, string Message);
public sealed record VerifyReport(bool Complete, bool IsValid,
    long FilesChecked, long BytesChecked, long DiscardedWalBytes,
    IReadOnlyList<InspectionFinding> Findings);
public sealed record RepairReport(bool Installed, bool PrefixContractPreserved,
    ulong? NewManifestNumber, long RecoveredEntries,
    IReadOnlyList<string> PreservedFiles, IReadOnlyList<InspectionFinding> Findings);
public sealed record MetricSample(string Name, double Value, string Unit);
public sealed record LevelStats(int Level, int FileCount, long Bytes);
public sealed record EngineStats(DateTimeOffset CapturedAt, ulong VisibleSequence,
    StallState CurrentStall, bool IsFaulted, int L0FileCount,
    IReadOnlyList<LevelStats> Levels,
    long ActiveMemTableBytes, long ImmutableMemTableBytes, int ImmutableCount,
    int PendingWriteRequests, long PendingWriteBytes, int SnapshotCount,
    ulong? OldestRetainedSequence, int PinnedVersionCount,
    long LogicalBytesEstimate, bool LogicalBytesEstimateValid,
    DateTimeOffset? LogicalBytesEstimatedAt, string? LastBackgroundError,
    string? LastListenerError, IReadOnlyList<MetricSample> Metrics);
```

Inspection captures file length at open and never truncates, repairs or changes inspected files. Log enumeration yields valid records and structured invalid-region findings, including torn tails, without treating checksum-invalid payloads as trusted entries. WAL records have entries and no version edit; manifest records have a version edit and no entries. Decoded memories are owned copies valid after the next enumeration step. Table block handles must be present in the inspected file's block list. Unsupported format versions and structural corruption are typed errors, with verification producing findings where traversal can continue safely.

An inspector of a live local database registers a file pin with its engine session, through StratumDb.OpenSstAsync, OpenWalAsync or OpenManifestAsync, using canonical file identity; these methods atomically select the current file and register its pin under the metadata mutex, returning the same inspection types. VersionDescription lists live WAL numbers and the manifest number. Standalone inspection uses a read-only handle and captured length without taking the database lock. It cannot stabilize concurrent external modification and reports truncation or replacement. Studio opens live files through its session facade so file collection cannot race an inspector. `dump-manifest` uses the same public inspection service as other file dumps. Diagnostic APIs may allocate descriptions; they are not on the allocation-constrained lookup path.

### 14.4 Listener

```csharp
public interface IEngineEventListener
{
    void OnEvent(EngineEvent value);
}

public enum EngineEventKind
{
    FlushBegin, FlushEnd, CompactionBegin, CompactionEnd,
    StallChanged, WalRolled, BackgroundError
}
public enum StallState { Normal, Slowdown, Stopped }
public enum JobStatus { Running, Succeeded, Canceled, Failed }
public sealed record EngineEvent(ulong Id, DateTimeOffset Timestamp,
    string DatabaseLabel, ulong VersionId, EngineEventKind Kind,
    JobEventData? Job, StallEventData? Stall, WalRollEventData? WalRoll,
    ErrorEventData? Error);
public sealed record JobEventData(ulong JobId, JobStatus Status,
    IReadOnlyList<FileDescription> Inputs, IReadOnlyList<FileDescription> Outputs,
    long InputBytes, long OutputBytes, TimeSpan Duration);
public sealed record StallEventData(StallState Previous, StallState Current,
    string Reason);
public sealed record WalRollEventData(ulong PreviousNumber, ulong CurrentNumber);
public sealed record ErrorEventData(string Operation, string Code, string Message,
    string? FileName = null, long? Offset = null, long? DiscardedBytes = null);
```

Exactly the payload appropriate to the event kind is non-null. An unsynced WAL suffix discarded during recovery emits `BackgroundError` with Error populated, `Operation = "recovery"` and `DiscardedBytes` set to the exact discarded byte count; it increments `stratum.background.errors`. Flush begin has no table inputs; its input bytes describe the immutable MemTable. Begin events have Running status, no outputs and zero duration. Terminal events contain actual output descriptions only for installed files. Listener replacement is not supported during a database lifetime; Studio installs one facade listener at open and fans out presentation notifications itself.

## 15. Studio architecture

Studio uses Avalonia 12, Fluent light/dark themes, compiled bindings, CommunityToolkit.Mvvm and dependency injection. ADR 0011 records Avalonia over WPF. ScottPlot.Avalonia supplies time-series charts only after foundation work verifies compatibility with Avalonia 12; the custom LSM control does not depend on a chart package. A compatibility failure is a release gate with alternatives recorded, not a silent package substitution.

Views bind properties and commands and contain no application logic. View models contain validation, selection and presentation state. Facades own `StratumDb`, snapshots, iterators, inspectors and `MeterListener`. They convert engine records into immutable Studio models on background tasks, then marshal small updates through the Avalonia dispatcher. A service operation returns a task; the UI never waits synchronously on engine reads, disposal or maintenance. Commands carry cancellation and progress; stale results include session/request IDs and are discarded after navigation or reconnect.

| Node | View model and facade responsibility |
|---|---|
| UI-CON | Connection/session service creates or opens directories, edits frozen options before open, maintains the local recent-database list, owns the lock through the database and shows accepted pending work during clean close. Session change releases explorer/inspector/snapshot resources first. |
| UI-KEY | Explorer service owns a bounded page cache and one iterator per active paging request, supports range/prefix bounds, seek, both directions, UTF-8/hex key display and snapshot-bound explorers. The list is virtualized and only requested pages are decoded. |
| UI-EDT | Edit service validates size, hex and UTF-8 input, renders hex/text/formatted JSON, shows value size and sequence, and submits put/delete/atomic batches. JSON formatting is presentation only; bytes change only on explicit save. |
| UI-LSM | Projection service combines current version and MemTable statistics with job events. A custom-drawn control renders levels as rows, size-scaled key-range files, active MemTable and immutable queue; animations reflect jobs and refresh after event gaps. File selection opens the inspector. |
| UI-MET | Metrics service subscribes to the meter, retains bounded time-series windows, aggregates latency histograms and exposes throughput, percentiles, amplification, cache/bloom efficiency, L0 count and stall timeline. |
| UI-SST | Inspection service exposes footer, properties, index, blocks, actual compressed/uncompressed ratios, entries, bloom size/probes and checksum findings; block entry pages load on demand. |
| UI-WAL | Log inspection service lists segment files, complete records, batch entries, checksums and torn-tail findings without reopening the database for write. |
| UI-LAB | Workload service runs sequential/random fill, random/sequential reads, overwrite and mixed ratios with configurable size distributions, worker count and duration; it uses the public API, supports cancel/drain, records results and exports JSON. |
| UI-SNP | Snapshot service owns handles, labels sequence/time, releases them explicitly and creates explorer sessions bound to selected snapshots. |

The session service is scoped to one open database; shell preferences are application-scoped. No second writable session can open the same directory. Inspectors can open files without a database session. Workload lab defaults to a separately chosen database and requires the selected session to be explicit before writing. It never uses synthetic results. Disposable page sessions bound retained resources; navigating away cancels loads and closes iterators. Long-lived user snapshots remain until release or session close. No engine callback touches an Avalonia control.

## 16. CLI architecture

`stratum` uses System.CommandLine 2.x stable. Binding performs syntax/encoding validation, handlers call public engine or inspection services, and renderer services produce human output or one structured JSON result. Standard output contains data; standard error contains diagnostics. `--json` exists on every command, including failures. Exit codes are 0 success, 1 storage/verification failure, 2 invalid arguments, 3 lock contention and 130 cancellation. Ctrl+C stops admission and awaits safe disposal; it does not interrupt an in-progress durable installation.

| Commands | Handler behavior |
|---|---|
| `get`, `put`, `del` | Key/value encoding selection; get uses ReadOnly, writes use a writable session and accept sync mode; missing get returns a structured absent result. |
| `scan` | ReadOnly session, bounded/prefix iterator, seek and reverse options, streaming rows; JSON uses one result envelope containing streamed entries and a final status. |
| `stats` | ReadOnly session, statistics and current version descriptions. |
| `flush`, `compact` | Explicit barriers and awaited maintenance; compact accepts nullable range endpoints. |
| `verify` | Static offline VerifyAsync validates without normal open or mutation, even if writable open fails; an existing session uses its pinned verification boundary. Invalid report exits 1. |
| `repair` | Calls static offline repair, returns RepairReport, optionally writes it outside the database directory, and reports recovered/lost ranges; no open live session. |
| `dump-sst`, `dump-wal`, `dump-manifest` | Read-only inspection, independent of a writable database session. |
| `bench` | Public-API workload runner with repeatable seed and machine-readable results; does not embed BenchmarkDotNet in the AOT executable. |

Commands requiring a database acquire the exclusive lock and cannot operate against a directory held by Studio. File dumps remain read-only. `bench` is a bounded workload utility; the separate `Stratum.Benchmarks` project supplies statistically controlled BenchmarkDotNet measurements. Common key encodings are hex and UTF-8; value bytes can also come from a file. JSON uses an explicit JsonSerializerContext with statically registered types or Utf8JsonWriter directly, without reflection-based serialization, to satisfy Native AOT warnings-as-errors. JSON encodes opaque bytes as base64, with sequence numbers rendered as decimal strings to preserve precision. File and database paths are supplied by the caller; output defaults do not reveal keys or values beyond the selected command's data.

## 17. Quality, tooling and scope coverage

TL-CI owns the Windows and Ubuntu workflow: build with warnings as errors, Microsoft.Testing.Platform tests with coverage and format verification. CLI Native AOT publish is required from the hardening phase. Studio checks are headless only; no test opens visible windows. macOS receives compile compatibility without an execution claim. Dependency versions and SDK are centrally pinned during foundation work; package compatibility is verified rather than inferred.

| Node | Placement and required evidence |
|---|---|
| QA-UNI | `Stratum.Engine.Tests`, mirrored by component; fault-injecting file system and checked-in golden bytes for format code. |
| QA-MOD | `Stratum.Engine.IntegrationTests`; seeded SortedDictionary model with snapshot copies, write/delete/batch/get, both iterator directions, flush, compact and reopen; every failure seed becomes a regression. |
| QA-CRS | Integration crash suite at every write and sync boundary, including name persistence and manifest rollover; lose unsynced bytes/entries, tear writes and reorder page writeback in the active WAL, including a defect followed by valid records; tear a multi-fragment final manifest edit with reordered writeback or zero-filled extents followed by valid Middle/Last fragments and require successful open, but require corruption if a complete valid logical record follows the damage; assert durable batch prefix and no partial batches. |
| QA-STR | Concurrent writers/readers/iterators/snapshots/manual compaction with bounded runs and invariant checks, including manual barriers during an L0 stop stall and concurrent coalesced flush barriers at the immutable limit; 20 consecutive local passes required. |
| QA-FUZ | `Stratum.Fuzz`; SharpFuzz for data blocks, footer/properties, WAL fragments and manifest edits, checked-in seed corpus, typed corruption outcomes and permanent regression inputs. |
| QA-HDL | `Stratum.Studio.Tests`; Avalonia.Headless.XUnit for explorer paging, event projection and workload lifecycle, plus headless rendered visual checks. |
| TL-BEN | `Stratum.Benchmarks`; BenchmarkDotNet sequential/random fill, overwrite, random/sequential read and random seek with 16-byte keys/100-byte values; evidence in TUNING.md. Regressions above 10 percent from Phase 5 onward require explanation. |

Engine line coverage is at least 85 percent; Primitives, Wal and SSTable each reach at least 95 percent. Malformed parser input must cause a typed corruption result, never an unhandled exception, unbounded allocation, hang or out-of-range access. This document is a blueprint and makes no implementation, test or performance completion claim.

| Mind-map branch | Nodes covered | Sections |
|---|---|---|
| Engine Core / Write Path | SE-WB, SE-WQ, SE-WAL, SE-MT, SE-BP | 2–4, 14 |
| Table Layer | ST-BLK, ST-IDX, ST-BLM, ST-FTR, ST-CMP | 5, 14.3 |
| Read Path | RD-GET, RD-ITR, RD-SNP, RD-BC, RD-TC | 6–7, 12, 14 |
| Version Layer | VS-MAN, VS-VER, VS-FLS, VS-LCP, VS-GC | 4, 7–10 |
| Durability | DU-FS, DU-SYNC, DU-LOCK, DU-REC, DU-VFY | 8–11 |
| Public Surface | API-DB, API-OPT, API-INS, API-EVT, API-MET | 13–14 |
| Studio | UI-CON, UI-KEY, UI-EDT, UI-LSM, UI-MET, UI-SST, UI-WAL, UI-LAB, UI-SNP | 15 |
| Tooling | TL-CLI, TL-BEN, TL-CI | 16–17 |
| Quality | QA-UNI, QA-MOD, QA-CRS, QA-STR, QA-FUZ, QA-HDL | 17 |

ADR responsibilities are fixed: 0001 runtime; 0002 skip-list concurrency; 0003 queue/group commit; 0004 checksum; 0005 shared log framing; 0006 bloom sizing/prefix behavior; 0007 compression; 0008 leveled picking; 0009 caches; 0010 Unix/Windows durability; 0011 Avalonia; 0012 unsafe primitives. Those records carry rationale; this document carries component behavior and the application contract.

## 18. Decisions beyond the specification

- Interval writes acknowledge after append/publication, strongest mode governs a mixed group, WAL rotation syncs the prior segment, and clean close syncs remaining logs.
- Admission defaults to 1,024 requests and 64 MiB, with 64 MiB/1,000,000-operation batch limits, exclusive oversized admission, and cancellation only before acceptance.
- LogNumber is the inclusive first-live WAL number; replay and retain numbers >= LogNumber. LastSequence is a monotonic assigned-sequence high-water mark. Every writable open installs a fresh snapshot manifest; read-only open never writes.
- Bounds are lower-inclusive/upper-exclusive; prefix extraction supplies contiguous bounds; comparers equate only byte-identical keys; iterator sequences register retention and snapshots pin only sequences.
- Flush and manual compaction use writer barriers; L6 is terminal; overlap closure, tie-breaking and trivial-move grandparent checks finalize picking.
- Block cache uses 16 shards, transient oversized blocks and pin-aware overage; table cache is LRU with deferred closure.
- Verification captures a synchronized live boundary; offline repair returns a report outside the flat database directory, merges salvaged checked units and explicitly limits its prefix guarantee.
- Event capacity is 1,024 with a five-second shutdown drain; metric names, formulas, labels, inspection models, API signatures and CLI exit/JSON conventions are finalized here.
- Runtime codec signatures, the .NET 11 SDK and ScottPlot/Avalonia compatibility remain foundation validation gates; no additional product decision is needed before documentation acceptance.

## Appendix A. Interim behavior by delivery phase

The engine is delivered in phases. Until the full LSM is assembled in Phase 4, the following interim rules apply; each is removed by the phase named.

| Phase | Interim rule | Removed in |
|---|---|---|
| 2 | One MemTable per open database: no rotation, no immutable MemTables, no flush job. `MemTableBytes`, `MaxImmutableMemTables` and the L0 stall options are validated but have no effect. | 4 |
| 2 | No manifest and no CURRENT. A directory is an existing database if it holds at least one recognized `NNNNNN.log`. A recognized `CURRENT`, `MANIFEST-*`, `.sst` or `.dbtmp` makes open fail with a corruption error naming that file; unrecognized files are ignored. Comparer and extractor identities are not persisted. | 4 |
| 2 | Every `.log` segment is live and replayed in ascending order (rule D1 on the last segment, `ParanoidChecks` on earlier ones). A writable open flushes (and if needed truncates) the last segment, creates a fresh segment numbered one above the highest recognized file number, and syncs the directory before admitting writes. | 4 |
| 2 | Recovery findings are exposed through an internal `RecoveryFindings` list instead of engine events. | 4 |
| 2 | `FlushAsync` is a durability barrier only; snapshots, statistics, compaction, inspection, verify and repair are absent from `StratumDb`. | 3, 4, 5 |
| 2 | `PutAsync` and `DeleteAsync` are one-operation batches and are subject to `MaxBatchBytes`. A group-composition failure that never reached the WAL fails its callers with `BackgroundFailure`. | permanent |
