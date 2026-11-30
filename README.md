<div align="center">

# Stratum

**An embedded, ordered key-value storage engine for .NET 11: a log-structured merge tree written from scratch in C#, with a crash-consistency contract that tests check at every storage boundary.**

English | [Türkçe](README.tr.md)

[![CI](https://github.com/ayberkaarda/Stratum/actions/workflows/ci.yml/badge.svg)](https://github.com/ayberkaarda/Stratum/actions/workflows/ci.yml)
[![Build and test (ubuntu-latest)](https://img.shields.io/github/check-runs/ayberkaarda/Stratum/main?nameFilter=Build%20and%20test%20%28ubuntu-latest%29&label=Build%20and%20test%20%28ubuntu-latest%29)](https://github.com/ayberkaarda/Stratum/actions/workflows/ci.yml)
[![Build and test (windows-latest)](https://img.shields.io/github/check-runs/ayberkaarda/Stratum/main?nameFilter=Build%20and%20test%20%28windows-latest%29&label=Build%20and%20test%20%28windows-latest%29)](https://github.com/ayberkaarda/Stratum/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)

<img src="docs/images/studio-lsm-visualizer-dark.png" alt="Stratum Studio design preview of the LSM tree visualizer in the dark theme: levels L0 to L6 drawn as key-range lanes with a compaction from L1 to L2 highlighted, the active MemTable, immutable queue and write-stall gauge above them, and details of the selected SSTable, running jobs and engine events on the right" width="900">

</div>

**Worth a look:**

- **A crash contract checked at every storage boundary.** The crash suite records every write, flush, create, truncate and directory sync of a WAL workload, before and after each one, then crashes at each boundary under all three sync modes with ten damage variants: dropped unsynced data, torn writes of 1, 6, 19 and 32,775 bytes, a zero-filled extent, two fixed page-writeback masks and two seeded writeback reorderings. Every reopen must recover an atomic prefix of the committed batches ([`WalCrashTests`](tests/Stratum.Engine.IntegrationTests/WalCrashTests.cs), [architecture section 9](docs/ARCHITECTURE.md#9-open-recovery-and-crash-contract)).
- **Point-in-time recovery of the last WAL segment.** Replay of the newest segment stops at the first checksum or framing defect and discards everything after it, even complete records, because they may belong to unsynced writes. The cut is truncated and flushed before new writes are admitted; damage in an older, already synced segment is reported as corruption instead ([ADR 0005](docs/adr/0005-log-block-framing.md), [FORMAT 5.4](docs/FORMAT.md#54-recovery-policy-for-damaged-logs)).
- **A lock-free single-writer skip list.** Nodes are integer IDs into append-only slabs backed by an arena; links are published with `Volatile.Write` and read with `Volatile.Read`, so readers never take a lock. A group becomes visible only when its final sequence is published after every entry is linked ([ADR 0002](docs/adr/0002-skip-list-concurrency.md)).
- **Group commit that fails stop.** One writer drains a bounded queue (1,024 requests, 64 MiB) into groups of up to 1 MiB, each written as one WAL record. A mixed group honours its strongest sync mode (`Always` > `Interval` > `None`), and a failed required sync stops the write path for good instead of being retried into a false success ([ADR 0003](docs/adr/0003-write-queue-group-commit.md)).
- **Byte-level formats with golden vectors.** [docs/FORMAT.md](docs/FORMAT.md) specifies every on-disk layout down to the byte and ends with worked examples whose bytes and checksums the tests reproduce: varints, internal keys, checksums and the single-fragment WAL record ([FORMAT 9](docs/FORMAT.md#9-worked-examples-golden-vectors)).
- **No third-party dependencies.** The engine uses the base class library plus Microsoft's `System.IO.Hashing` package. Durability primitives the BCL does not expose, such as directory `fsync`, `F_FULLFSYNC` and POSIX-semantics rename on Windows, are called through `LibraryImport` interop, and both projects are marked AOT-compatible and trimmable ([ADR 0010](docs/adr/0010-platform-durability.md), [ADR 0012](docs/adr/0012-unsafe-code-policy.md)).

## Features

### Available now

Phases 0 to 2 are merged: the foundation and the complete write path.

- **Atomic write batches.** `WriteBatch` collects puts and deletes that commit together under one contiguous sequence range. Single puts and deletes are one-operation batches, and an empty value is distinct from a deletion.
- **Block-framed write-ahead log.** Records are split into fragments across 32 KiB blocks and protected by `checksum32` (truncated XxHash3, [ADR 0004](docs/adr/0004-checksum32-xxhash3.md)).
- **Skip-list MemTable** with a single writer and any number of lock-free concurrent readers.
- **Group commit with per-write sync modes.** `Always`, `Interval` (the default, synced every 100 ms) and `None`, set per database and overridable per write.
- **Database API.** `StratumDb` opens or creates a database, writes, reads into a caller-owned buffer, iterates (bounded, prefix and bidirectional, with seek) and closes. It holds an exclusive directory lock and supports a read-only mode.
- **Fault-injecting file system.** An in-memory file system can tear writes, leave zero-filled extents, drop unsynced data, reorder page writeback and lose unsynced directory operations.
- **Model-based, concurrent and crash-injection suites** that check randomized runs against a sorted reference model and every crash against the batch-prefix contract.

> Until Phase 4, a database is one MemTable backed by WAL segments. Every segment is replayed into memory on open, so the data set must fit in memory. See [Appendix A of the architecture](docs/ARCHITECTURE.md#appendix-a-interim-behavior-by-delivery-phase).

### Roadmap

Scope and phases follow [docs/MINDMAP.md](docs/MINDMAP.md), which traces every node in scope to its code, tests and ADR.

| Phase | Scope |
|---|---|
| 3 | SSTables: prefix-compressed data blocks with restart points, index and metaindex blocks, footer and properties, whole-file and prefix bloom filters, block compression (None, Deflate, Zstd), sharded LRU block cache and table cache, first file-inspection API |
| 4 | Manifest and versions, MemTable rotation and flush, leveled compaction, obsolete-file collection, merging iterator across levels, sequence-based snapshots, write stalls and backpressure, engine events, metrics through `System.Diagnostics.Metrics` |
| 5 | Offline verify and repair, the `stratum` command line tool (Native AOT), BenchmarkDotNet suite, concurrency stress tests, format fuzzing |
| 6A | Stratum Studio: connection and session, key explorer, value editor, snapshot manager |
| 6B | Stratum Studio: LSM tree visualizer, metrics dashboard, SSTable and WAL inspectors, workload lab, headless view-model tests |

Out of scope by design: SQL, a network server or replication, multi-key transactions beyond atomic batches, range deletions, merge operators, column families, encryption at rest and multi-process access.

## Architecture

```mermaid
flowchart LR
    subgraph WritePath["Write path"]
        direction TB
        W1["PutAsync, DeleteAsync, WriteAsync"] --> W2["Validate and copy the batch"]
        W2 --> W3["Bounded admission queue<br/>request count and byte budget"]
        W3 --> W4["Group commit<br/>FIFO groups, contiguous sequences"]
        W4 --> W5["Append one WAL record<br/>32 KiB blocks, checksum32"]
        W5 --> W6["Sync for the strongest mode<br/>Always, Interval, None"]
        W6 --> W7["Insert into the skip-list MemTable"]
        W7 --> W8["Publish the visible sequence<br/>then acknowledge callers"]
        W8 -.-> W9["Rotate a full MemTable, flush it<br/>to L0, leveled compaction"]
    end

    subgraph ReadPath["Read path"]
        direction TB
        R1["TryGet, CreateIterator"] --> R2["Capture the visible sequence"]
        R2 --> R3["Active MemTable<br/>lock-free reads"]
        R3 -.-> R4["Immutable MemTables"]
        R4 -.-> R5["L0 SSTables, newest first"]
        R5 -.-> R6["L1 to L6<br/>bloom filter, index, block cache"]
    end

    WritePath -- "published sequence" --> ReadPath

    classDef planned stroke-dasharray: 5 4
    class R4,R5,R6,W9 planned
```

1. A write is validated and copied into a `WriteBatch`, then waits in a bounded queue that limits both the number of requests and the bytes they hold.
2. A single writer loop drains the queue into a group, assigns each batch its own contiguous sequence range and appends the whole group as one WAL record.
3. The WAL is synced when the strongest mode in the group asks for it: at once for `Always`, by a background timer for `Interval`.
4. The group is linked into the skip-list MemTable, its final sequence is published, and only then are the callers acknowledged.
5. A read captures the published sequence and ignores anything newer, so it never sees part of a group and never takes a lock.

Dashed nodes arrive with Phases 3 and 4. The full design, including ownership and shutdown, recovery, the read path, the final public API and the Studio and CLI architecture, is in [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md); the decisions behind it are in [docs/adr/](docs/adr/README.md).

## Screenshots

These are Stratum Studio design previews, rendered headless from the design canvas, not captures of a running app: the Avalonia desktop app ships in Phase 6. The data on screen is illustrative.

### LSM tree visualizer

Levels drawn as key-range lanes, with flush and compaction inputs and outputs, the write-stall gauge, running jobs and the engine event stream.

| Light | Dark |
|---|---|
| ![LSM tree visualizer, light](docs/images/studio-lsm-visualizer-light.png) | ![LSM tree visualizer, dark](docs/images/studio-lsm-visualizer-dark.png) |

### Key explorer and value editor

Range, prefix and seek scans with paging, a hex, UTF-8 and JSON value view, and a pending batch applied atomically.

| Light | Dark |
|---|---|
| ![Key explorer and value editor, light](docs/images/studio-key-explorer-light.png) | ![Key explorer and value editor, dark](docs/images/studio-key-explorer-dark.png) |

### Metrics dashboard

Throughput, latency percentiles, engine pressure, write, read and space amplification, cache and bloom efficiency.

| Light | Dark |
|---|---|
| ![Metrics dashboard, light](docs/images/studio-metrics-light.png) | ![Metrics dashboard, dark](docs/images/studio-metrics-dark.png) |

### SSTable inspector

File layout, footer, properties and bloom filter, per-block checksums and the decoded entries of one block.

| Light | Dark |
|---|---|
| ![SSTable inspector, light](docs/images/studio-sstable-inspector-light.png) | ![SSTable inspector, dark](docs/images/studio-sstable-inspector-dark.png) |

### WAL inspector

The 32 KiB block map of a segment, its records and fragments, the contents of one batch and a torn-tail finding.

| Light | Dark |
|---|---|
| ![WAL inspector, light](docs/images/studio-wal-inspector-light.png) | ![WAL inspector, dark](docs/images/studio-wal-inspector-dark.png) |

### Workload lab

Fill, read, overwrite and mixed workloads run through the public API against a scratch database, with exportable results.

| Light | Dark |
|---|---|
| ![Workload lab, light](docs/images/studio-workload-lab-light.png) | ![Workload lab, dark](docs/images/studio-workload-lab-dark.png) |

### Design system

Colour tokens for both themes, engine state colours, type scale, spacing and controls.

![Stratum Studio design system, light](docs/images/studio-design-system-light.png)

## Tech stack

| Component | Path | Stack |
|---|---|---|
| engine | [`src/Stratum.Engine`](src/Stratum.Engine) | C# 15 on .NET 11, `System.IO.Hashing` 11.0.0, `LibraryImport` interop for durability primitives, AOT-compatible and trimmable |
| abstractions | [`src/Stratum.Abstractions`](src/Stratum.Abstractions) | Public contracts (options, comparers, iterator, errors, events, inspection models), base class library only |
| tests | [`tests`](tests) | xUnit v3 (`xunit.v3.mtp-v2` 4.0.3) on Microsoft.Testing.Platform, `Microsoft.Testing.Extensions.CodeCoverage` 18.12.0 |
| build | [`global.json`](global.json), [`Directory.Build.props`](Directory.Build.props), [`Directory.Packages.props`](Directory.Packages.props) | .NET SDK 11.0.100 (`latestFeature` roll-forward), central package management with transitive pinning, warnings as errors, `latest-recommended` analyzers, code style enforced in the build, deterministic builds |
| CI | [`.github/workflows`](.github/workflows) | GitHub Actions: one `CI` workflow, build and test on `ubuntu-latest` and `windows-latest`, actions pinned by commit SHA |
| studio | planned | Avalonia ([ADR 0011](docs/adr/0011-avalonia-over-wpf.md)), Phase 6 |

## Quick start

**Requirements:** the .NET SDK **11.0.100** or a later feature band, as pinned in `global.json`. Nothing else is needed: there are no services and no native dependencies to install.

```sh
git clone https://github.com/ayberkaarda/Stratum.git
cd Stratum
dotnet build Stratum.slnx
dotnet test --solution Stratum.slnx
```

Stratum is not published as a package yet. Reference `src/Stratum.Engine/Stratum.Engine.csproj` from your project; it brings `Stratum.Abstractions` with it.

```csharp
using System.Buffers;
using System.Text;
using Stratum;

var options = new StratumOptions { SyncMode = SyncMode.Interval };
await using StratumDb db = await StratumDb.OpenAsync("data/orders", options);

// A single put is a one-operation atomic batch.
await db.PutAsync("order:1001"u8.ToArray(), "pending"u8.ToArray());

// A batch commits atomically under one contiguous sequence range.
using (var batch = new WriteBatch())
{
    batch.Put("order:1001"u8, "shipped"u8)
         .Put("order:1002"u8, "pending"u8)
         .Delete("order:0999"u8);

    // Per-write override: sync the WAL before acknowledging.
    await db.WriteAsync(batch, new WriteOptions { SyncMode = SyncMode.Always });
}

// Point lookup into a caller-owned buffer.
var value = new ArrayBufferWriter<byte>();
if (db.TryGet("order:1001"u8, value))
{
    Console.WriteLine(Encoding.UTF8.GetString(value.WrittenSpan)); // shipped
}

// Ordered range scan over [order:, order;).
using (StratumIterator it = db.CreateIterator(new ReadOptions
{
    LowerBound = "order:"u8.ToArray(),
    UpperBound = "order;"u8.ToArray(),
}))
{
    for (it.SeekToFirst(); it.IsValid; it.Next())
    {
        Console.WriteLine($"{Encoding.UTF8.GetString(it.Key)} = {Encoding.UTF8.GetString(it.Value)}");
    }
}

// Durability barrier for everything acknowledged so far.
await db.FlushAsync();
```

Keys hold 1 to 4,096 bytes and values 0 to 4 MiB. The default comparer orders unsigned bytes lexicographically. All `StratumDb` members are thread-safe; each iterator is used by one consumer at a time.

## Testing and quality gates

| Layer | Command (from the repository root) | Notes |
|---|---|---|
| unit | `dotnet test --project tests/Stratum.Engine.Tests` | Mirrored by component: primitives against the golden vectors, WAL writer and reader, write batch and queue, MemTable including concurrency, file systems, lock and crash persistence |
| integration | `dotnet test --project tests/Stratum.Engine.IntegrationTests` | `ModelTests` (randomized runs against a sorted reference model, with fixed regression seeds), `ConcurrentModelTests` (concurrent writers and readers against a snapshot model), `WalCrashTests` (every storage boundary, ten damage variants), `RecoveryLifecycleTests` (torn tails, salvage, read-only recovery, lifetime) |
| one suite | `dotnet test --project tests/Stratum.Engine.IntegrationTests --filter-class Stratum.Engine.IntegrationTests.WalCrashTests` | Any test class can be selected this way |
| coverage | `dotnet test --solution Stratum.slnx -c Release --coverage --coverage-output-format cobertura` | The CI test step; Cobertura reports land in `TestResults` folders |
| build | `dotnet build Stratum.slnx -c Release -warnaserror` | Nullable analysis, `latest-recommended` analyzers and code style are errors |
| format | `dotnet format Stratum.slnx --verify-no-changes` | Fails on any formatting or style drift from `.editorconfig` |

### CI

Pull requests and pushes to `main` run one workflow, `CI`, as a matrix job, `Build and test`, on `ubuntu-latest` and `windows-latest`, so the Unix and Windows durability paths are both exercised. Each job restores, builds in Release with warnings as errors, runs every test with coverage, verifies formatting and uploads the Cobertura reports. Pull requests should have green CI before merge.

## Durability guarantees

Stratum assumes local storage that honours a successful flush to disk. On such storage:

- **Acknowledged means visible.** Once a write returns, every later read and iterator sees it.
- **`Always`** syncs the WAL before the write is acknowledged. The write survives a process crash or power loss.
- **`Interval`** (the default) acknowledges after the WAL append. A background timer syncs the log, every 100 ms by default.
- **`None`** schedules no sync of its own. The write becomes durable at the next `Always` write, `FlushAsync` call or clean `DisposeAsync`.
- **After a crash you get a prefix.** Recovery restores the batches in commit order up to some point. That point includes every batch acknowledged with `Always`, and no batch is ever partially applied. `Interval` and `None` writes can be lost only as a suffix after the last durable point.
- **Torn tails are cut, other damage is reported.** An incomplete record at the end of the newest WAL segment is discarded together with everything after it. Damage in an older segment is media corruption: open fails with `StratumCorruptionException`, unless `ParanoidChecks` is turned off, in which case the damaged records are skipped without the prefix guarantee.
- **A failed sync stops writes.** After a required sync fails, the database rejects further writes instead of reporting success it cannot back.
- **One process owns a directory.** A second open, even within the same process, throws `DatabaseLockedException`.

Silent media corruption, files modified outside the engine and storage that ignores flushes are outside this contract. The precise contract is in [section 9 of the architecture](docs/ARCHITECTURE.md#9-open-recovery-and-crash-contract), and how each durability step maps to Unix and Windows calls is in [ADR 0010](docs/adr/0010-platform-durability.md).

## Repository layout

```text
Stratum/
├── src/
│   ├── Stratum.Abstractions/            Public contracts: options, comparers, iterator, errors, events, inspection models
│   └── Stratum.Engine/
│       ├── StratumDb.cs                 Public entry point and lifetime coordination
│       ├── IO/                          File system contract, physical and fault-injecting implementations, lock, durability
│       ├── Primitives/                  Encodings, internal keys, arena, checksum, hashing, comparers
│       ├── Write/                       WriteBatch, admission queue, group commit
│       ├── Wal/                         Log framing, writer and reader
│       ├── MemTable/                    Skip-list MemTable and iterators
│       └── Recovery/                    WAL replay
├── tests/
│   ├── Stratum.Engine.Tests/            Unit tests mirrored by component
│   └── Stratum.Engine.IntegrationTests/ Model-based, concurrent and crash-injection suites
├── docs/                                Architecture, on-disk format, mind map, ADRs, screenshots
├── .github/workflows/                   CI
├── Stratum.slnx                         Solution
├── global.json                          SDK pin and test runner
├── Directory.Build.props                Shared build settings and quality gates
└── Directory.Packages.props             Central package versions
```

## Documentation

| Document | Contents |
|---|---|
| [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) | Components, concurrency and shutdown, write and read paths, flush and compaction, recovery and crash contract, platform durability, caches, events and metrics, the final public API, Studio and CLI design, interim behaviour by phase |
| [docs/FORMAT.md](docs/FORMAT.md) | Byte-level formats: conventions, internal keys, file naming, LOCK and CURRENT, log framing, WAL records and batches, manifest, SSTables, golden vectors, limits, compatibility |
| [docs/adr/README.md](docs/adr/README.md) | Index of ADRs 0001 to 0012: runtime, skip-list concurrency, group commit, checksum, log framing, bloom sizing, compression, compaction picking, block cache, platform durability, Avalonia, unsafe code policy |
| [docs/MINDMAP.md](docs/MINDMAP.md) | Scope contract: every node in scope with its phase, status, code path, test path and ADR |

## Contributing

This is a personal portfolio project and is not open for outside contributions at the moment; issues and suggestions are welcome. The workflow is one branch per change, small Conventional Commits (`feat`, `fix`, `docs`, `test`, `build`), the build, test and format gates above run locally before a pull request, and green CI before merge. Any change to an on-disk format updates [docs/FORMAT.md](docs/FORMAT.md) and its golden vectors in the same pull request.

## License

Released under the [MIT License](LICENSE).
