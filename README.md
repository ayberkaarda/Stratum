<div align="center">

# Stratum

**An embedded, ordered key-value storage engine for .NET 11: a log-structured merge tree written from scratch in C#, with a crash-consistency contract that tests check at every storage boundary, a Native AOT command line tool and a desktop studio that shows the tree at work.**

English | [Türkçe](README.tr.md)

[![CI](https://github.com/ayberkaarda/Stratum/actions/workflows/ci.yml/badge.svg)](https://github.com/ayberkaarda/Stratum/actions/workflows/ci.yml)
[![Build and test (ubuntu-latest)](https://img.shields.io/github/check-runs/ayberkaarda/Stratum/main?nameFilter=Build%20and%20test%20%28ubuntu-latest%29&label=Build%20and%20test%20%28ubuntu-latest%29)](https://github.com/ayberkaarda/Stratum/actions/workflows/ci.yml)
[![Build and test (windows-latest)](https://img.shields.io/github/check-runs/ayberkaarda/Stratum/main?nameFilter=Build%20and%20test%20%28windows-latest%29&label=Build%20and%20test%20%28windows-latest%29)](https://github.com/ayberkaarda/Stratum/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)

<img src="docs/images/studio-lsm-dark.png" alt="Stratum Studio LSM tree page in the dark theme, captured from a running database under a telemetry ingest: the active MemTable and immutable queue with the write-stall gauge on top, levels L0 to L3 drawn as key-range lanes, details of the selected SSTable, running jobs and the engine event stream on the right" width="900">

</div>

**Worth a look:**

- **A crash contract checked at every storage boundary.** The crash suite records every write, flush, create, truncate and directory sync of a WAL workload, before and after each one, then crashes at each boundary under all three sync modes with ten damage variants: dropped unsynced data, torn writes of 1, 6, 19 and 32,775 bytes, a zero-filled extent, two fixed page-writeback masks and two seeded writeback reorderings. Every reopen must recover an atomic prefix of the committed batches ([`WalCrashTests`](tests/Stratum.Engine.IntegrationTests/WalCrashTests.cs)). The same contract is checked across MemTable rotation, flush, compaction, recovery and WAL deletion ([`LsmCrashTests`](tests/Stratum.Engine.IntegrationTests/LsmCrashTests.cs)) and across torn manifest tails ([`FragmentCrashTests`](tests/Stratum.Engine.IntegrationTests/FragmentCrashTests.cs), [architecture section 9](docs/ARCHITECTURE.md#9-open-recovery-and-crash-contract)).
- **Point-in-time recovery of the last WAL segment.** Replay of the newest segment stops at the first checksum or framing defect and discards everything after it, even complete records, because they may belong to unsynced writes. The cut is truncated and flushed before new writes are admitted; damage in an older, already synced segment is reported as corruption instead ([ADR 0005](docs/adr/0005-log-block-framing.md), [FORMAT 5.4](docs/FORMAT.md#54-recovery-policy-for-damaged-logs)).
- **A lock-free single-writer skip list.** Nodes are integer IDs into append-only slabs backed by an arena; links are published with `Volatile.Write` and read with `Volatile.Read`, so MemTable readers never take a lock. A group becomes visible only when its final sequence is published after every entry is linked ([ADR 0002](docs/adr/0002-skip-list-concurrency.md)).
- **Group commit that fails stop.** One writer drains a bounded queue (1,024 requests, 64 MiB) into groups of up to 1 MiB, each written as one WAL record. A mixed group honours its strongest sync mode (`Always` > `Interval` > `None`), and a failed required sync stops the write path for good instead of being retried into a false success ([ADR 0003](docs/adr/0003-write-queue-group-commit.md)).
- **Byte-level formats with golden vectors, fuzzed weekly.** [docs/FORMAT.md](docs/FORMAT.md) specifies every on-disk layout down to the byte and ends with worked examples whose bytes and checksums the tests reproduce ([FORMAT 9](docs/FORMAT.md#9-worked-examples-golden-vectors)). The parsers of data blocks, table footers and properties, WAL fragments and batches and manifest edits are fuzzed with SharpFuzz and AFL++ every week, and the checked-in corpus is replayed on every CI run ([fuzz/README.md](fuzz/README.md)).
- **A studio that draws the engine, not a mock of it.** Stratum Studio renders the live LSM tree, metrics from the engine's own `System.Diagnostics.Metrics` meter, and byte-level views of SSTables and logs through the public inspection API. Its charts are drawn by hand on the Avalonia render context ([ADR 0013](docs/adr/0013-custom-studio-charts.md)), and every page is rendered headless in both themes by the test suite.
- **No third-party dependencies in the engine.** The engine uses the base class library plus Microsoft's `System.IO.Hashing` package; Zstandard and Deflate come from `System.IO.Compression`. Durability primitives the BCL does not expose, such as directory `fsync`, `F_FULLFSYNC` and POSIX-semantics rename on Windows, are called through `LibraryImport` interop, and both library projects are marked AOT-compatible and trimmable ([ADR 0010](docs/adr/0010-platform-durability.md), [ADR 0012](docs/adr/0012-unsafe-code-policy.md)).

## Features

### Available now

Every node of the scope contract in [docs/MINDMAP.md](docs/MINDMAP.md) is implemented: the engine, the command line tool, the studio and the tooling around them.

**Engine** (`Stratum.Engine`, `Stratum.Abstractions`)

- **Atomic write batches.** `WriteBatch` collects puts and deletes that commit together under one contiguous sequence range. Single puts and deletes are one-operation batches, and an empty value is distinct from a deletion.
- **Block-framed write-ahead log** with 32 KiB blocks and `checksum32` (truncated XxHash3, [ADR 0004](docs/adr/0004-checksum32-xxhash3.md)), group commit and per-write sync modes: `Always`, `Interval` (the default, synced every 100 ms) and `None`.
- **Skip-list MemTable** with a single writer and any number of lock-free readers; a full MemTable is sealed, queued as immutable and flushed to an L0 table in the background.
- **SSTables** with prefix-compressed data blocks and restart points, index and metaindex blocks, properties and a checksummed footer, per-block compression with Zstandard (the default, level 1), Deflate or none ([ADR 0007](docs/adr/0007-block-compression-codecs.md)).
- **Bloom filters** per table for whole keys and, with a configured `IPrefixExtractor`, for key prefixes, so prefix scans skip tables that cannot match ([ADR 0006](docs/adr/0006-bloom-sizing-and-prefix.md)).
- **Leveled compaction** over L0 to L6 with score-based picking, a size multiplier per level, `CompactRangeAsync` for manual compaction and collection of obsolete files ([ADR 0008](docs/adr/0008-leveled-compaction-picker.md)).
- **Write stalls and backpressure.** L0 file counts and the immutable queue slow writes down and then stop them until flush and compaction catch up.
- **Caches:** a sharded LRU block cache with pinned-byte accounting and a table cache of open readers ([ADR 0009](docs/adr/0009-cache-eviction.md)).
- **Reads:** point lookups into a caller-owned buffer, merging iterators across the MemTables and every level with bounds, prefix mode, seek, `SeekForPrev` and both directions, and sequence-based snapshots.
- **Observability:** engine events through `IEngineEventListener` (flush and compaction begin and end, stall changes, WAL rolls, background errors), `GetStats` and `DescribeCurrentVersion`, and a `System.Diagnostics.Metrics` meter named `Stratum.Engine` with throughput, latency, amplification, cache, bloom and pressure instruments.
- **Verify and repair:** `VerifyAsync` checks every live table, log segment and the manifest of an open or a closed database without changing a file; the offline `RepairAsync` salvages valid blocks and records, preserves the originals and reports what it could not recover.
- **Inspection API:** `OpenSstAsync`, `OpenWalAsync` and `OpenManifestAsync` decode tables and logs block by block and record by record, with findings for every defect. The Studio and the CLI build on it; neither parses engine bytes itself.
- **One process per directory** through an exclusive lock, and a read-only mode that never writes.

**Stratum Studio** (Avalonia desktop app, Windows and Linux)

- **Connection:** open, create or reopen a database with every engine option validated, a recent-database list with clean-shutdown state, and a probe that reads `CURRENT`, the manifest and the WAL to replay before opening.
- **Key explorer and value editor:** range, prefix and seek scans with paging over a live iterator or a snapshot, keys as UTF-8 or hex, values as a hex dump, UTF-8 or formatted JSON, and a pending batch of puts and deletes applied atomically.
- **Snapshots:** acquire, label and release snapshots, see where each sits on the sequence line and how many versions they keep pinned.
- **LSM tree:** the MemTables and levels drawn as key-range lanes, running flushes and compactions with their inputs, a job timeline, the event stream and manual flush and compaction.
- **Metrics:** throughput, latency percentiles, L0 and pending-compaction pressure with the stall band, write, read and space amplification, cache hit and bloom useful ratios over 5, 15 or 60 minutes.
- **SSTable inspector:** file layout, footer, properties and filters, every block with its checksum and compression ratio, and the decoded entries of any block.
- **WAL inspector:** the 32 KiB block map of a segment or the manifest, records with their fragments, the operations of one batch or the files of one version edit, and torn-tail findings.
- **Workload lab:** fill, read, overwrite and mixed workloads through the public API with live throughput and latency, run history, comparison and JSON export.

**Command line tool** (`stratum`, Native AOT)

- `get`, `put`, `del` and `scan` with UTF-8, hex or base64 keys and values; `stats`, `flush` and `compact`; `verify` and `repair`; `dump-sst`, `dump-wal` and `dump-manifest`; and a seeded `bench`.
- Human output by default, one JSON document with `--json`, and exit codes 0 (success), 1 (storage or verification failure), 2 (invalid arguments), 3 (database locked) and 130 (cancelled).

**Tooling**

- **Benchmarks:** a BenchmarkDotNet suite over the public API (sequential and random fill, overwrite, random and sequential reads, random seeks) with a smoke mode for CI-sized runs; the baseline and the regression rule are in [docs/TUNING.md](docs/TUNING.md).
- **Fuzzing:** six SharpFuzz targets for the persisted formats with a checked-in corpus and regression inputs, replayed on every CI run, and a weekly coverage-guided AFL++ campaign in CI ([`fuzz.yml`](.github/workflows/fuzz.yml)).
- **Model, crash and stress suites:** randomized runs against a sorted reference model, crash injection on an in-memory file system that tears writes, drops unsynced data and reorders writeback, and seeded concurrent stress runs with writers, readers, iterators, snapshots and manual compaction.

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
        W8 --> W9["Seal a full MemTable, flush it<br/>to L0, leveled compaction"]
    end

    subgraph ReadPath["Read path"]
        direction TB
        R1["TryGet, CreateIterator"] --> R2["Capture the visible sequence<br/>or a snapshot"]
        R2 --> R3["Active MemTable<br/>lock-free reads"]
        R3 --> R4["Immutable MemTables"]
        R4 --> R5["L0 SSTables, newest first"]
        R5 --> R6["L1 to L6<br/>bloom filter, index, block cache"]
    end

    WritePath -- "published sequence" --> ReadPath
```

1. A write is validated and copied into a `WriteBatch`, then waits in a bounded queue that limits both the number of requests and the bytes they hold.
2. A single writer loop drains the queue into a group, assigns each batch its own contiguous sequence range and appends the whole group as one WAL record.
3. The WAL is synced when the strongest mode in the group asks for it: at once for `Always`, by a background timer for `Interval`.
4. The group is linked into the skip-list MemTable, its final sequence is published, and only then are the callers acknowledged.
5. A full MemTable is sealed and flushed to an L0 table in the background; leveled compaction merges tables down the levels and installs each result through the manifest. Too many L0 files or immutable MemTables slow writes and then stop them.
6. A read captures the published sequence, or a snapshot's, and ignores anything newer, so it never sees part of a group. Searching the MemTables takes no lock; taking a view or a snapshot briefly takes the metadata lock. It consults the MemTables, then L0 newest first, then one table per level, skipping tables through their bloom filters.

The full design, including ownership and shutdown, recovery, versions and reclamation, the public API and the Studio and CLI architecture, is in [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md); the decisions behind it are in the 13 ADRs of [docs/adr/](docs/adr/README.md).

## Screenshots

Every image below is a capture of the real Studio, rendered headless at 1440 x 900 by [`ReadmeScreenshotTests`](tests/Stratum.Studio.Tests/Docs/ReadmeScreenshotTests.cs). The test opens a real database with small level targets and runs a telemetry ingest against it for about five minutes, so the flushes, compactions, snapshots and metric history on screen are what the engine actually did. Directory paths are shown under a neutral `D:\data` root, so `D:\data\telemetry-db` on screen is an example location, not a required one.

### LSM tree

The MemTables and levels as key-range lanes, the selected table with its key range and sequences, running jobs, the job timeline and the engine event stream.

| Light | Dark |
|---|---|
| ![LSM tree, light](docs/images/studio-lsm-light.png) | ![LSM tree, dark](docs/images/studio-lsm-dark.png) |

### Key explorer and value editor

A range scan with paging, a value formatted as JSON, and a pending batch with one put and one delete.

| Light | Dark |
|---|---|
| ![Key explorer and value editor, light](docs/images/studio-key-explorer-light.png) | ![Key explorer and value editor, dark](docs/images/studio-key-explorer-dark.png) |

### Metrics

Throughput, latency percentiles, L0 and pending-compaction pressure, amplification, cache and bloom efficiency over the last five minutes.

| Light | Dark |
|---|---|
| ![Metrics, light](docs/images/studio-metrics-light.png) | ![Metrics, dark](docs/images/studio-metrics-dark.png) |

### SSTable inspector

File layout, footer, properties and filters, the blocks of a table and the decoded entries of one block.

| Light | Dark |
|---|---|
| ![SSTable inspector, light](docs/images/studio-sstable-inspector-light.png) | ![SSTable inspector, dark](docs/images/studio-sstable-inspector-dark.png) |

### WAL inspector

The block map of the active segment, its records and fragments, and the operations of one batch.

| Light | Dark |
|---|---|
| ![WAL inspector, light](docs/images/studio-wal-inspector-light.png) | ![WAL inspector, dark](docs/images/studio-wal-inspector-dark.png) |

### Workload lab

A mixed workload in progress against the open database, with the results of two earlier runs and their comparison.

| Light | Dark |
|---|---|
| ![Workload lab, light](docs/images/studio-workload-lab-light.png) | ![Workload lab, dark](docs/images/studio-workload-lab-dark.png) |

### Snapshots

Three labelled snapshots on the sequence line and the details of the selected one.

| Light | Dark |
|---|---|
| ![Snapshots, light](docs/images/studio-snapshots-light.png) | ![Snapshots, dark](docs/images/studio-snapshots-dark.png) |

### Connection

The recent databases (two smaller databases the test created, filled and closed before the telemetry run), the probe of the selected directory and the options editor.

| Light | Dark |
|---|---|
| ![Connection, light](docs/images/studio-connection-light.png) | ![Connection, dark](docs/images/studio-connection-dark.png) |

## Tech stack

| Component | Path | Stack |
|---|---|---|
| engine | [`src/Stratum.Engine`](src/Stratum.Engine) | C# 15 on .NET 11, `System.IO.Hashing` 11.0.0, Zstandard and Deflate from `System.IO.Compression`, `LibraryImport` interop for durability primitives, AOT-compatible and trimmable |
| abstractions | [`src/Stratum.Abstractions`](src/Stratum.Abstractions) | Public contracts (options, comparers, prefix extractors, iterator, snapshots, errors, events, statistics, inspection models), base class library only |
| CLI | [`src/Stratum.Cli`](src/Stratum.Cli) | System.CommandLine 3.0.0, Native AOT with invariant globalization, reflection-free JSON through `JsonSerializerContext` |
| studio | [`src/Stratum.Studio`](src/Stratum.Studio) | Avalonia 12.2.0 with the Fluent theme and Skia ([ADR 0011](docs/adr/0011-avalonia-over-wpf.md)), CommunityToolkit.Mvvm 8.4.2, Microsoft.Extensions.DependencyInjection 11.0.0, custom-drawn charts ([ADR 0013](docs/adr/0013-custom-studio-charts.md)), Inter and JetBrains Mono |
| tests | [`tests`](tests), [`fuzz/Stratum.Fuzz.Tests`](fuzz/Stratum.Fuzz.Tests) | xUnit v3 (`xunit.v3.mtp-v2` 4.0.3) on Microsoft.Testing.Platform, `Microsoft.Testing.Extensions.CodeCoverage` 18.12.0, Avalonia.Headless 12.2.0 with Skia rendering |
| benchmarks | [`bench/Stratum.Benchmarks`](bench/Stratum.Benchmarks) | BenchmarkDotNet 0.15.8 |
| fuzzing | [`fuzz/Stratum.Fuzz`](fuzz/Stratum.Fuzz) | SharpFuzz 2.3.0, AFL++ in the weekly CI campaign |
| build | [`global.json`](global.json), [`Directory.Build.props`](Directory.Build.props), [`Directory.Packages.props`](Directory.Packages.props) | .NET SDK 11.0.100 (`latestFeature` roll-forward), central package management with transitive pinning, warnings as errors, `latest-recommended` analyzers, code style enforced in the build, deterministic builds |
| CI | [`.github/workflows`](.github/workflows) | GitHub Actions: `CI` (build and test on `ubuntu-latest` and `windows-latest`), `Coverage-guided fuzzing` (weekly and manual) and `Release` (tag-triggered), actions pinned by commit SHA |

## Quick start

### Download

The [Releases](https://github.com/ayberkaarda/Stratum/releases) page carries, for `win-x64` and `linux-x64`:

- `stratum-studio-v1.0.0-<rid>`: Stratum Studio, self-contained, so no .NET install is needed. Extract it and run `Stratum.Studio.exe` on Windows or `./Stratum.Studio` on Linux.
- `stratum-cli-v1.0.0-<rid>`: the `stratum` command line tool as a Native AOT executable.

The release also attaches the `Stratum.Engine` and `Stratum.Abstractions` NuGet packages with their symbol packages (`.nupkg`, `.snupkg`; not published to nuget.org) and a `SHA256SUMS` file covering every asset.

Windows assets are `.zip` files and Linux assets `.tar.gz` files. What changed in the release is in [docs/releases/v1.0.0.md](docs/releases/v1.0.0.md).

### Command line tool

```sh
stratum put data/orders order:1001 pending --sync always
stratum get data/orders order:1001
stratum scan data/orders --prefix order: --limit 20
stratum scan data/orders --from order:1000 --to order:2000 --reverse --keys-only
stratum stats data/orders
stratum flush data/orders
stratum compact data/orders --start order:0000 --end order:5000
stratum verify data/orders
stratum dump-sst data/orders/000005.sst --entries --verify
stratum dump-wal data/orders/000004.log --verify
stratum dump-manifest data/orders
stratum bench data/bench --workload fill-random --count 100000
stratum --json get data/orders order:1001
```

Keys and values are UTF-8 unless `--key-encoding` or `--value-encoding` says `hex` or `base64`; `put --value-file` reads the value from a file. `repair` runs offline on a closed database and can write its report outside the database directory with `--report`. Every command that names a database takes the directory lock, so it cannot run against a database the Studio holds open.

### Library

**Requirements:** the .NET SDK **11.0.100** or a later feature band, as pinned in `global.json`. There are no services and no native dependencies to install.

```sh
git clone https://github.com/ayberkaarda/Stratum.git
cd Stratum
dotnet build Stratum.slnx
dotnet test --solution Stratum.slnx
```

The packages are not published to NuGet. Reference `src/Stratum.Engine/Stratum.Engine.csproj` from your project (it brings `Stratum.Abstractions` with it), or pack both projects into a local feed with `dotnet pack src/Stratum.Abstractions -c Release -o artifacts/packages` and the same for `src/Stratum.Engine`.

```csharp
using System.Buffers;
using System.Text;
using Stratum;

var options = new StratumOptions
{
    SyncMode = SyncMode.Interval,         // the default: the WAL is synced every 100 ms
    Compression = BlockCompression.Zstd,  // or Deflate, or None
    BloomBitsPerKey = 10,
};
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

// A snapshot keeps reading the sequence it was taken at.
using (Snapshot snapshot = db.AcquireSnapshot())
{
    await db.PutAsync("order:1001"u8.ToArray(), "delivered"u8.ToArray());
    value.Clear();
    db.TryGet("order:1001"u8, value, new ReadOptions { Snapshot = snapshot });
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

// Seal the MemTable and flush it to an L0 table, then compact the whole key range.
await db.FlushAsync();
await db.CompactRangeAsync(null, null);

// Check every live table, WAL segment and the manifest.
VerifyReport report = await db.VerifyAsync();
Console.WriteLine($"{report.FilesChecked} files checked, valid: {report.IsValid}");
```

Keys hold 1 to 4,096 bytes and values 0 to 4 MiB. The default comparer orders unsigned bytes lexicographically. All `StratumDb` members are thread-safe; each iterator is used by one consumer at a time. Every option, its default and its bounds are documented on `StratumOptions` and in [section 14 of the architecture](docs/ARCHITECTURE.md#14-final-public-api).

### Studio from source

```sh
dotnet run --project src/Stratum.Studio -c Release
```

## Testing and quality gates

| Layer | Command (from the repository root) | Notes |
|---|---|---|
| unit | `dotnet test --project tests/Stratum.Engine.Tests` | Mirrored by component: primitives against the golden vectors, WAL, write path, MemTable, SSTables, caches, versions, flush and compaction, reads, recovery, diagnostics and inspection, file systems and the database facade |
| integration | `dotnet test --project tests/Stratum.Engine.IntegrationTests` | `ModelTests` and `ConcurrentModelTests` against a sorted reference model, `WalCrashTests`, `LsmCrashTests` and `FragmentCrashTests` for crash injection, `RecoveryLifecycleTests`, and the six-second default run of the stress suite |
| stress | `dotnet test --project tests/Stratum.Engine.IntegrationTests --filter-namespace Stratum.Engine.IntegrationTests.Stress` | `STRATUM_STRESS_SECONDS` (1 to 3600) and `STRATUM_STRESS_SEED` lengthen and reproduce a run; see [the stress README](tests/Stratum.Engine.IntegrationTests/Stress/README.md) |
| CLI | `dotnet test --project tests/Stratum.Cli.Tests` | Commands with human and JSON output, encodings, exit codes, maintenance and file dumps |
| Studio headless | `dotnet test --project tests/Stratum.Studio.Tests` | Avalonia.Headless with Skia rendering: services and view models over real databases, every page rendered in both themes with no binding errors, input driven through the headless platform; no window is shown |
| fuzz replay | `dotnet test --project fuzz/Stratum.Fuzz.Tests` | Replays the corpus and the regression inputs of every target; CI also runs the harness's `replay` command |
| coverage | `dotnet test --solution Stratum.slnx -c Release --coverage --coverage-output-format cobertura --coverage-settings coverage.settings.xml` | The CI test step; [`coverage.settings.xml`](coverage.settings.xml) leaves out compiled XAML and compiler-emitted code |
| build | `dotnet build Stratum.slnx -c Release -warnaserror` | Nullable analysis, `latest-recommended` analyzers and code style are errors |
| format | `dotnet format Stratum.slnx --verify-no-changes` | Fails on any formatting or style drift from `.editorconfig` |
| AOT publish | `dotnet publish src/Stratum.Cli -c Release -r linux-x64 -p:PublishAot=true -warnaserror` | Native AOT with warnings as errors; use `win-x64` on Windows |
| pack check | `dotnet pack src/Stratum.Engine -c Release -o artifacts/packages` | Builds the NuGet package with its readme and symbols; the same for `src/Stratum.Abstractions` |
| benchmarks | `dotnet run -c Release --project bench/Stratum.Benchmarks -- --smoke` | Every workload in-process on a tiny data set; without `--smoke` it is the full BenchmarkDotNet run behind [docs/TUNING.md](docs/TUNING.md) |
| screenshots | `STRATUM_CAPTURE_DOCS=1 dotnet test --project tests/Stratum.Studio.Tests --filter-class Stratum.Studio.Tests.Docs.ReadmeScreenshotTests` | Refreshes the images in `docs/images`; skipped unless the variable is set |

### CI

Pull requests and pushes to `main` run the `CI` workflow as a matrix job, `Build and test`, on `ubuntu-latest` and `windows-latest`, so the Unix and Windows durability paths are both exercised. Each job restores, builds in Release with warnings as errors, runs every test with coverage, verifies formatting, replays the fuzz corpus and regression inputs, publishes the CLI with Native AOT, packs the library packages and uploads the Cobertura reports. The `Coverage-guided fuzzing` workflow runs every target under AFL++ on Ubuntu every Monday, and on demand for 1 to 30 minutes per target; a saved crash or hang fails the job. The `Release` workflow runs on version tags, repeats the gates and attaches the Studio and CLI archives to the GitHub Release. Pull requests should have green CI before merge.

## Durability guarantees

Stratum assumes local storage that honours a successful flush to disk. On such storage:

- **Acknowledged means visible.** A read without a snapshot sees every write acknowledged before the read started. A read or iterator that uses a snapshot sees exactly the state at the snapshot's sequence. An iterator created without a snapshot sees the state as of its creation for its whole lifetime, so writes, overwrites and deletions acknowledged after that are not visible to it.
- **`Always`** syncs the WAL before the write is acknowledged. The write survives a process crash or power loss.
- **`Interval`** (the default) acknowledges after the WAL append. A background timer syncs the log, every 100 ms by default.
- **`None`** schedules no sync of its own. The write becomes durable at the next `Always` write, `FlushAsync` call or clean `DisposeAsync`.
- **After a crash you get a prefix.** Recovery restores the batches in commit order up to some point. That point includes every batch acknowledged with `Always`, and no batch is ever partially applied. `Interval` and `None` writes can be lost only as a suffix after the last durable point.
- **Torn tails are cut, other damage is reported.** An incomplete record at the end of the newest WAL segment is discarded together with everything after it. Damage in an older segment is media corruption: open fails with `StratumCorruptionException`, unless `ParanoidChecks` is turned off, in which case the damaged records are skipped without the prefix guarantee.
- **A failed sync stops writes.** After a required sync fails, or an I/O error leaves WAL or manifest progress uncertain, the database rejects further writes and metadata installation instead of reporting success it cannot back; reopening runs recovery.
- **One process owns a directory.** A second open, even within the same process, throws `DatabaseLockedException`.

Silent media corruption, files modified outside the engine and storage that ignores flushes are outside this contract; `VerifyAsync` finds damage and the offline `RepairAsync` salvages what is still valid, without the prefix guarantee. The precise contract is in [section 9 of the architecture](docs/ARCHITECTURE.md#9-open-recovery-and-crash-contract), and how each durability step maps to Unix and Windows calls is in [ADR 0010](docs/adr/0010-platform-durability.md).

## Project status

Stratum 1.0.0 is the first release; its notes are in [docs/releases/v1.0.0.md](docs/releases/v1.0.0.md). The scope, phase by phase, with the code, tests and ADR behind every node, is traced in [docs/MINDMAP.md](docs/MINDMAP.md).

### Known limitations

- **Metric listeners run on engine threads.** `System.Diagnostics.Metrics` calls a `MeterListener` synchronously on the thread that records the measurement: the writer loop, a flush or compaction job, or the thread of a read. A listener that blocks stalls that thread; keep callbacks short and non-blocking.
- **The snapshot manager shows a count of pinned versions.** The public API exposes how many versions are pinned, not which ones, so the Studio cannot list the versions each snapshot keeps alive.
- **The Studio is verified headless.** Every page is rendered and driven through Avalonia.Headless with Skia in both themes; there is no automated test against a real desktop window manager.
- **Short fuzz campaigns.** The weekly campaign gives each target a few minutes, which makes it a recurring check rather than an exhaustive search.
- **No NuGet publication.** The library packages are built and checked in CI but not published; reference the projects or pack them locally.
- **Windows and Linux only.** Release assets exist for `win-x64` and `linux-x64`. The code compiles for macOS, including the `F_FULLFSYNC` path, but nothing is run there.

## Repository layout

```text
Stratum/
├── src/
│   ├── Stratum.Abstractions/            Public contracts: options, comparers, iterator, snapshots, errors, events, statistics, inspection models
│   ├── Stratum.Engine/
│   │   ├── StratumDb*.cs                Public entry point, lifetime coordination, inspection, verify and repair
│   │   ├── IO/                          File system contract, physical and fault-injecting implementations, lock, durability
│   │   ├── Primitives/                  Encodings, internal keys, arena, checksum, hashing, comparers
│   │   ├── Write/                       WriteBatch, admission queue, group commit
│   │   ├── Wal/                         Log framing, writer and reader
│   │   ├── MemTable/                    Skip-list MemTable and iterators
│   │   ├── SSTable/                     Blocks, filters, compression, table builder and reader
│   │   ├── Cache/                       Block cache and table cache
│   │   ├── Version/                     Manifest, versions, publication and reference accounting
│   │   ├── Compaction/                  Flush, leveled picking, merging and file collection
│   │   ├── Read/                        Read views, point lookups, merging iterators, snapshots
│   │   ├── Recovery/                    Open, WAL replay, verification and repair
│   │   └── Diagnostics/                 Events, statistics, metrics and file inspection
│   ├── Stratum.Cli/                     The stratum command line tool
│   └── Stratum.Studio/                  Avalonia desktop app: shell, services, view models, views, custom controls
├── tests/
│   ├── Stratum.Engine.Tests/            Unit tests mirrored by component
│   ├── Stratum.Engine.IntegrationTests/ Model-based, crash-injection and stress suites
│   ├── Stratum.Cli.Tests/               Command, rendering and exit-code tests
│   └── Stratum.Studio.Tests/            Headless view, view-model and service tests, README screenshots
├── bench/Stratum.Benchmarks/            BenchmarkDotNet suite
├── fuzz/                                SharpFuzz harness, corpus, regression inputs and replay tests
├── docs/                                Architecture, on-disk format, mind map, tuning, ADRs, release notes, screenshots
├── .github/workflows/                   CI, fuzzing and release
├── Stratum.slnx                         Solution
├── global.json                          SDK pin and test runner
├── coverage.settings.xml                Coverage exclusions used by CI
├── Directory.Build.props                Shared build settings, quality gates and package metadata
└── Directory.Packages.props             Central package versions
```

## Documentation

| Document | Contents |
|---|---|
| [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) | Components, concurrency and shutdown, write and read paths, flush and compaction, recovery and crash contract, platform durability, caches, events and metrics, the public API, Studio and CLI design |
| [docs/FORMAT.md](docs/FORMAT.md) | Byte-level formats: conventions, internal keys, file naming, LOCK and CURRENT, log framing, WAL records and batches, manifest, SSTables, golden vectors, limits, compatibility |
| [docs/adr/README.md](docs/adr/README.md) | Index of ADRs 0001 to 0013: runtime, skip-list concurrency, group commit, checksum, log framing, bloom sizing, compression, compaction picking, block cache, platform durability, Avalonia, unsafe code policy, custom Studio charts |
| [docs/TUNING.md](docs/TUNING.md) | Benchmark method, machine, baseline results, engine metrics of the runs and the regression policy |
| [docs/MINDMAP.md](docs/MINDMAP.md) | Scope contract: every node in scope with its phase, status, code path, test path and ADR |
| [docs/releases/v1.0.0.md](docs/releases/v1.0.0.md) | Release notes of 1.0.0 |
| [fuzz/README.md](fuzz/README.md) | Fuzz targets, corpus replay, local campaigns and the weekly CI campaign |

## Contributing

This is a personal portfolio project and is not open for outside contributions at the moment; issues and suggestions are welcome. The workflow is one branch per change, small Conventional Commits (`feat`, `fix`, `docs`, `test`, `build`), the build, test and format gates above run locally before a pull request, and green CI before merge. Any change to an on-disk format updates [docs/FORMAT.md](docs/FORMAT.md) and its golden vectors in the same pull request.

## License

Released under the [MIT License](LICENSE). Stratum Studio bundles the Inter and JetBrains Mono fonts under the SIL Open Font License; see [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
