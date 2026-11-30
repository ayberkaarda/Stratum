<div align="right"><a href="README.tr.md">Türkçe</a></div>

# Stratum

**An embedded, ordered key-value storage engine built on a log-structured merge tree, written from scratch in C# for .NET 11.**

[![CI](https://github.com/ayberkaarda/Stratum/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/ayberkaarda/Stratum/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)
[![.NET 11](https://img.shields.io/badge/.NET-11-512BD4.svg)](https://dotnet.microsoft.com/)

![Stratum Studio LSM tree visualizer, dark theme](docs/images/studio-lsm-visualizer-dark.png)

<p align="center"><sub><b>Stratum Studio — design preview (the desktop app is under development)</b></sub></p>

## What it is

Stratum is a library you embed in a .NET process to store byte keys and values in sorted order inside one directory. It provides atomic write batches, a write-ahead log with crash recovery, lock-free reads and ordered iteration, and is growing into a full leveled LSM tree with SSTables, compaction, caches and snapshots. The engine depends only on the .NET base class library and `System.IO.Hashing`. Every on-disk format, from log framing to the table layout, is specified in this repository and implemented here, with no third-party storage libraries.

**Stratum Studio** is the planned desktop companion, built with Avalonia. It opens a database and shows what the engine is doing: a live LSM tree visualizer, a key explorer and value editor, a metrics dashboard, SSTable and WAL inspectors, a workload lab and a snapshot manager. The screenshots in this README are design previews. The app itself arrives in Phase 6.

## Features

### Available now

Phases 0 to 2 are merged: the foundation and the complete write path.

- **Atomic write batches.** `WriteBatch` collects puts and deletes that commit together under one contiguous sequence range. Single puts and deletes are one-operation batches. An empty value is distinct from a deletion.
- **Block-framed write-ahead log.** Records are split into fragments across 32 KiB blocks and protected by `checksum32` (truncated XxHash3). Recovery is point-in-time: a torn tail in the newest segment is cut off, and nothing after the defect is applied.
- **Lock-free skip-list MemTable.** A single writer and any number of concurrent readers share an arena-backed skip list without locks on the read path.
- **Group commit.** A bounded admission queue (by request count and by bytes) feeds one writer loop that packs waiting batches into one WAL record. Each write picks a sync mode, `Always`, `Interval` or `None`, and a group honors the strongest one it contains.
- **Crash-safe database API.** `StratumDb` opens, creates, writes, reads, iterates (bounded, prefix and bidirectional, with seek) and closes a database. It holds an exclusive directory lock and supports a read-only mode.
- **Fault-injecting file system.** An in-memory file system can tear writes, leave zero-filled extents, drop unsynced data, reorder page writeback and lose unsynced directory operations.
- **Model-based and crash-injection tests.** Randomized runs are checked against a sorted reference model, including concurrent writers and readers. Crash suites simulate a crash at every storage boundary and assert that reopening recovers a durable prefix with no partial batch.
- **CI on Windows and Ubuntu.** Warnings are errors, tests run with coverage, and formatting is verified.

> Until Phase 4, a database is one MemTable backed by WAL segments. Every segment is replayed into memory on open, so the data set must fit in memory. See [Appendix A of the architecture](docs/ARCHITECTURE.md#appendix-a-interim-behavior-by-delivery-phase).

### Roadmap

Scope and phases follow [docs/MINDMAP.md](docs/MINDMAP.md).

| Phase | Scope |
|---|---|
| 3 | SSTables: prefix-compressed data blocks with restart points, index and metaindex blocks, footer and properties, whole-file and prefix bloom filters, block compression (None, Deflate, Zstd), sharded LRU block cache and table cache, first file-inspection API |
| 4 | Manifest and versions, MemTable rotation and flush, leveled compaction, obsolete-file collection, merging iterator across levels, sequence-based snapshots, write stalls and backpressure, engine events, metrics through `System.Diagnostics.Metrics` |
| 5 | Offline verify and repair, the `stratum` command line tool (Native AOT), BenchmarkDotNet suite, concurrency stress tests, format fuzzing |
| 6A | Studio: connection and session, key explorer, value editor, snapshot manager |
| 6B | Studio: LSM tree visualizer, metrics dashboard, SSTable and WAL inspectors, workload lab, headless view-model tests |

Out of scope by design: SQL, network server or replication, multi-key transactions beyond atomic batches, range deletions, merge operators, column families, encryption at rest and multi-process access.

## Architecture

Writes pass a bounded queue and a single writer loop. Reads never take a lock: they capture the published sequence and ignore anything newer. Dashed nodes are on the roadmap.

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

The full design, including concurrency, recovery, the read path and the final public API, is in [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md). Byte-level layouts are in [docs/FORMAT.md](docs/FORMAT.md).

## Quick start

Requirements: .NET SDK 11.0.100 or a later feature band (pinned in `global.json`).

```shell
dotnet build Stratum.slnx
dotnet test --solution Stratum.slnx
```

Stratum is not published as a package yet. Reference `src/Stratum.Engine` from your project; it brings `src/Stratum.Abstractions` with it.

```csharp
using System.Buffers;
using System.Text;
using Stratum;

var options = new StratumOptions { SyncMode = SyncMode.Interval };
await using StratumDb db = await StratumDb.OpenAsync("data/orders", options);

// Single writes are one-operation atomic batches.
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
using StratumIterator it = db.CreateIterator(new ReadOptions
{
    LowerBound = "order:"u8.ToArray(),
    UpperBound = "order;"u8.ToArray(),
});
for (it.SeekToFirst(); it.IsValid; it.Next())
{
    Console.WriteLine($"{Encoding.UTF8.GetString(it.Key)} = {Encoding.UTF8.GetString(it.Value)}");
}

// Durability barrier for everything acknowledged so far.
await db.FlushAsync();
```

Keys hold 1 to 4,096 bytes and values 0 to 4 MiB. The default comparer orders unsigned bytes lexicographically. All `StratumDb` members are thread-safe; each iterator is used by one consumer at a time.

## Durability guarantees

Stratum assumes storage that honors a successful flush to disk. On such storage:

- **Acknowledged means visible.** Once a write returns, every later read and iterator sees it.
- **`Always`** syncs the WAL before the write is acknowledged. The write survives a process crash or power loss.
- **`Interval`** (the default) acknowledges after the WAL append. A background timer syncs the log, every 100 ms by default.
- **`None`** schedules no sync of its own. The write becomes durable at the next `Always` write, `FlushAsync` call or clean `DisposeAsync`.
- **After a crash you get a prefix.** Recovery restores the batches in commit order up to some point. That point includes every batch acknowledged with `Always`. No batch is ever partially applied. `Interval` and `None` writes can be lost only as a suffix after the last durable point.
- **Torn tails are cut, other damage is reported.** An incomplete record at the end of the newest WAL segment is discarded together with everything after it. Damage in an older segment is media corruption: open fails with `StratumCorruptionException`, unless `ParanoidChecks` is turned off, in which case the damaged records are skipped.
- **One process owns a directory.** A second open, even within the same process, throws `DatabaseLockedException`.

Silent media corruption, files modified outside the engine and storage that ignores flushes are outside this contract. The precise contract is in [section 9 of the architecture](docs/ARCHITECTURE.md#9-open-recovery-and-crash-contract).

## Project layout

```text
Stratum.slnx
src/
  Stratum.Abstractions/            public contracts: options, comparers, iterator, errors, events, inspection models
  Stratum.Engine/
    StratumDb.cs                   public entry point and lifetime coordination
    IO/                            file system contract, physical and fault-injecting implementations, lock, durability
    Primitives/                    encodings, internal keys, arena, checksum, hashing, comparers
    Write/                         WriteBatch, admission queue, group commit
    Wal/                           log framing, writer and reader
    MemTable/                      skip-list MemTable and iterators
    Recovery/                      WAL replay
tests/
  Stratum.Engine.Tests/            unit tests mirrored by component
  Stratum.Engine.IntegrationTests/ model-based, concurrent and crash-injection suites
docs/
  ARCHITECTURE.md, FORMAT.md, MINDMAP.md, adr/, images/
```

## Documentation

- [Architecture](docs/ARCHITECTURE.md): components, concurrency, write and read paths, recovery, public API, Studio and CLI design
- [On-disk format](docs/FORMAT.md): internal keys, log framing, WAL records, manifest, SSTables
- [Architecture decision records](docs/adr/README.md): runtime, skip-list concurrency, group commit, checksum, bloom sizing, compression, compaction, caches, platform durability, Avalonia, unsafe code policy
- [Mind map and traceability](docs/MINDMAP.md): every node in scope, its phase, status, code and tests

## Stratum Studio design previews

These are design previews of the planned desktop app, in light and dark themes.

<table>
  <tr>
    <td width="50%"><img src="docs/images/studio-key-explorer-light.png" alt="Key explorer with hex value view and pending batch, light theme"><br><sub><b>Key explorer and value editor</b>: range scans with paging, hex, UTF-8 and JSON views, atomic batch editing.</sub></td>
    <td width="50%"><img src="docs/images/studio-metrics-dark.png" alt="Metrics dashboard, dark theme"><br><sub><b>Metrics dashboard</b>: throughput, latency percentiles, amplification, cache and bloom efficiency, L0 pressure.</sub></td>
  </tr>
  <tr>
    <td width="50%"><img src="docs/images/studio-sstable-inspector-light.png" alt="SSTable inspector, light theme"><br><sub><b>SSTable inspector</b>: file layout, footer, properties, bloom filter, blocks and checksum verification.</sub></td>
    <td width="50%"><img src="docs/images/studio-wal-inspector-dark.png" alt="WAL inspector, dark theme"><br><sub><b>WAL inspector</b>: 32 KiB block map, records, batch contents and torn-tail findings.</sub></td>
  </tr>
  <tr>
    <td width="50%"><img src="docs/images/studio-workload-lab-dark.png" alt="Workload lab, dark theme"><br><sub><b>Workload lab</b>: fill, read, overwrite and mixed workloads through the public API, with exportable results.</sub></td>
    <td width="50%"><img src="docs/images/studio-design-system-light.png" alt="Stratum Studio design system, light theme"><br><sub><b>Design system</b>: colour tokens for both themes, engine state colours, type scale, spacing and controls.</sub></td>
  </tr>
</table>

## License

Stratum is released under the [MIT License](LICENSE).
