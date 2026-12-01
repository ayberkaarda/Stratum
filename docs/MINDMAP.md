# Stratum Mind Map and Traceability

This document is the scope contract of the project. It defines every node that is in scope, the phase in which it lands, the area that owns it, and where its code, tests and design decisions live. Anything not on the map is out of scope.

## Mind map

```mermaid
mindmap
  root((Stratum))
    Engine Core
      Write Path
        SE-WB WriteBatch and sequence numbers
        SE-WQ Group commit write queue
        SE-WAL Write-ahead log segments
        SE-MT Skip list MemTable
        SE-BP Backpressure and write stalls
      Table Layer
        ST-BLK Prefix-compressed data blocks
        ST-IDX Index and metaindex blocks
        ST-BLM Whole-file key and optional prefix bloom filters
        ST-FTR Footer and properties block
        ST-CMP Block compression codecs None, Deflate, Zstd
      Read Path
        RD-GET Point lookup pipeline
        RD-ITR Merging bidirectional iterator
        RD-SNP Sequence-based snapshots
        RD-BC Sharded block cache
        RD-TC Table cache
      Version Layer
        VS-MAN Manifest and version edits
        VS-VER Immutable versions with refcounts
        VS-FLS MemTable flush job
        VS-LCP Leveled compaction picker and job
        VS-GC Obsolete file collection
      Durability
        DU-FS IFileSystem abstraction
        DU-SYNC Fsync discipline and directory sync
        DU-LOCK Single-process LOCK file
        DU-REC Crash recovery
        DU-VFY Verify and repair
    Public Surface
      API-DB StratumDb open, read, write, iterate
      API-OPT Options and tuning knobs
      API-INS Inspection API for files and versions
      API-EVT Engine event listener
      API-MET Metrics via System.Diagnostics.Metrics
    Studio
      UI-CON Database connection and session
      UI-KEY Key explorer with range and prefix scans
      UI-EDT Value editor with hex, UTF-8, JSON views
      UI-LSM Live LSM tree visualizer
      UI-MET Metrics dashboard
      UI-SST SSTable inspector
      UI-WAL WAL inspector
      UI-LAB Workload lab
      UI-SNP Snapshot manager
    Tooling
      TL-CLI stratum command line tool
      TL-BEN BenchmarkDotNet suite
      TL-CI CI workflow definition
    Quality
      QA-UNI Unit tests per component
      QA-MOD Model-based randomized tests
      QA-CRS Crash injection tests
      QA-STR Concurrency stress tests
      QA-FUZ Format parser fuzzing
      QA-HDL Headless Studio view model tests
    Non-Goals
      SQL or query language
      Network server or replication
      Multi-key transactions beyond atomic batches
      Range deletions DeleteRange
      Merge operators
      Column families
      Encryption at rest
      Multi-process access
```

## Protocol

- The traceability table below has one row per node, with the columns `Node ID | Phase | Owner | Status | Code path | Test path | ADR`.
- Owner holds the name of the owning area: `core` (root files, `docs/`, CI, Abstractions, Primitives, IO, Diagnostics, `StratumDb.cs`), `write-path`, `table`, `version`, `qa-tooling` or `studio`.
- Status values are `planned`, `in-progress`, `done` and `verified`.
  - A node is `done` only when its code compiles with zero warnings and its tests pass.
  - A node is `verified` only after the project owner approves the phase gate.
- Every source file maps to exactly one node. A file with no node is a scope violation.
- A node with no tests cannot leave `in-progress`.
- The table is updated at the end of every phase, and the delta is included in the gate report.
- The Non-Goals branch is binding. Nothing from it is implemented, and no hooks are prepared for it.

Attribution notes:

- Every file under `src/Stratum.Engine/Primitives/` stays owned by `core` and is fully delivered in Phase 1, regardless of the phase or owner of its consuming node. Attribute varint and fixed-width codecs to SE-WAL (`Varint.cs`, `FixedWidth.cs`), checksum to ST-FTR (`Checksum.cs`), comparers to API-OPT (`Comparers/`), internal-key encoding and ordering to SE-MT (`InternalKey.cs`), arena storage and the Volatile link-slot helper to SE-MT (`Arena.cs`, `VolatileLinks.cs`), and bloom hashing to ST-BLM (`Hashing.cs`). These paths are relative to `src/Stratum.Engine/Primitives/`; their tests mirror them under `tests/Stratum.Engine.Tests/Primitives/`. Path-qualified phase and owner entries in the table override the consuming node's phase and owner for those files. ADR 0012 covers all primitive groups; ADR 0004 also covers checksum.
- `src/Stratum.Engine/StratumDb.cs` belongs only to API-DB. API-INS owns `src/Stratum.Engine/Diagnostics/Inspection/` and the corresponding inspection models; API-DB delegates inspection calls to API-INS. API-EVT and API-MET attribution under Diagnostics excludes the Inspection subtree.
- Source under `src/Stratum.Abstractions/` is attributed to the API node whose contract it defines (options to API-OPT, inspection models to API-INS, event models to API-EVT, public database contracts to API-DB).
- QA-UNI has no code of its own. Its tests are the mirrored unit-test folders of every area, and its Owner is `all` because each area writes the unit tests for its own code.

## Traceability table

| Node ID | Phase | Owner | Status | Code path | Test path | ADR |
|---|---|---|---|---|---|---|
| SE-WB | 2 | write-path | verified | `src/Stratum.Engine/Write/` | `tests/Stratum.Engine.Tests/Write/` | 0004, 0012 |
| SE-WQ | 2 | write-path | verified | `src/Stratum.Engine/Write/` | `tests/Stratum.Engine.Tests/Write/` | 0003 |
| SE-WAL | 1 (Primitives), 2 (Wal) | core (Primitives), write-path (Wal) | verified | `src/Stratum.Engine/Wal/`, `src/Stratum.Engine/Primitives/Varint.cs`, `src/Stratum.Engine/Primitives/FixedWidth.cs` | `tests/Stratum.Engine.Tests/Wal/`, `tests/Stratum.Engine.Tests/Primitives/VarintTests.cs`, `tests/Stratum.Engine.Tests/Primitives/FixedWidthTests.cs` | 0004, 0005, 0012 |
| SE-MT | 1 (Primitives), 2 (MemTable) | core (Primitives), write-path (MemTable) | verified | `src/Stratum.Engine/MemTable/`, `src/Stratum.Engine/Primitives/Arena.cs`, `src/Stratum.Engine/Primitives/InternalKey.cs`, `src/Stratum.Engine/Primitives/VolatileLinks.cs` | `tests/Stratum.Engine.Tests/MemTable/`, `tests/Stratum.Engine.Tests/Primitives/ArenaTests.cs`, `tests/Stratum.Engine.Tests/Primitives/InternalKeyTests.cs`, `tests/Stratum.Engine.Tests/Primitives/VolatileLinksTests.cs` | 0002, 0012 |
| SE-BP | 4 | write-path | verified | `src/Stratum.Engine/Write/` | `tests/Stratum.Engine.Tests/Write/` | 0003 |
| ST-BLK | 3 | table | verified | `src/Stratum.Engine/SSTable/` | `tests/Stratum.Engine.Tests/SSTable/` | 0004 |
| ST-IDX | 3 | table | verified | `src/Stratum.Engine/SSTable/` | `tests/Stratum.Engine.Tests/SSTable/` | — |
| ST-BLM | 1 (Primitives), 3 (SSTable) | core (Primitives), table (SSTable) | verified | `src/Stratum.Engine/SSTable/`, `src/Stratum.Engine/Primitives/Hashing.cs` | `tests/Stratum.Engine.Tests/SSTable/`, `tests/Stratum.Engine.Tests/Primitives/HashingTests.cs` | 0006, 0012 |
| ST-FTR | 1 (Primitives), 3 (SSTable) | core (Primitives), table (SSTable) | verified | `src/Stratum.Engine/SSTable/`, `src/Stratum.Engine/Primitives/Checksum.cs` | `tests/Stratum.Engine.Tests/SSTable/`, `tests/Stratum.Engine.Tests/Primitives/ChecksumTests.cs` | 0004, 0012 |
| ST-CMP | 3 | table | verified | `src/Stratum.Engine/SSTable/` | `tests/Stratum.Engine.Tests/SSTable/` | 0007 |
| RD-GET | 4 | version | verified | `src/Stratum.Engine/Read/` | `tests/Stratum.Engine.Tests/Read/` | — |
| RD-ITR | 4 | version | verified | `src/Stratum.Engine/Read/` | `tests/Stratum.Engine.Tests/Read/` | — |
| RD-SNP | 4 | version | verified | `src/Stratum.Engine/Read/` | `tests/Stratum.Engine.Tests/Read/` | — |
| RD-BC | 3 | table | verified | `src/Stratum.Engine/Cache/` | `tests/Stratum.Engine.Tests/Cache/` | 0009 |
| RD-TC | 3 | table | verified | `src/Stratum.Engine/Cache/` | `tests/Stratum.Engine.Tests/Cache/` | 0009 |
| VS-MAN | 4 | version | verified | `src/Stratum.Engine/Version/` | `tests/Stratum.Engine.Tests/Version/` | 0005 |
| VS-VER | 4 | version | verified | `src/Stratum.Engine/Version/` | `tests/Stratum.Engine.Tests/Version/` | — |
| VS-FLS | 4 | version | verified | `src/Stratum.Engine/Compaction/` | `tests/Stratum.Engine.Tests/Compaction/` | — |
| VS-LCP | 4 | version | verified | `src/Stratum.Engine/Compaction/` | `tests/Stratum.Engine.Tests/Compaction/` | 0008 |
| VS-GC | 4 | version | verified | `src/Stratum.Engine/Version/` | `tests/Stratum.Engine.Tests/Version/` | — |
| DU-FS | 1 | core | verified | `src/Stratum.Engine/IO/` | `tests/Stratum.Engine.Tests/IO/` | 0010 |
| DU-SYNC | 1 | core | verified | `src/Stratum.Engine/IO/` | `tests/Stratum.Engine.Tests/IO/` | 0010 |
| DU-LOCK | 1 | core | verified | `src/Stratum.Engine/IO/` | `tests/Stratum.Engine.Tests/IO/` | — |
| DU-REC | 2, 4 | version | verified | `src/Stratum.Engine/Recovery/` | `tests/Stratum.Engine.Tests/Recovery/` | 0005 |
| DU-VFY | 5 | version | verified | `src/Stratum.Engine/Recovery/`, `src/Stratum.Engine/StratumDb.Verification.cs`, `src/Stratum.Engine/Write/WalBoundary.cs` | `tests/Stratum.Engine.Tests/Recovery/` | — |
| API-DB | 2, 4 | core | verified | `src/Stratum.Engine/StratumDb.cs`, `src/Stratum.Abstractions/` | `tests/Stratum.Engine.Tests/`, `tests/Stratum.Engine.IntegrationTests/` | — |
| API-OPT | 1 | core | verified | `src/Stratum.Abstractions/`, `src/Stratum.Engine/Primitives/Comparers/` | `tests/Stratum.Engine.Tests/`, `tests/Stratum.Engine.Tests/Primitives/Comparers/` | 0012 |
| API-INS | 3, 5 | core | verified | `src/Stratum.Abstractions/`, `src/Stratum.Engine/Diagnostics/Inspection/`, `src/Stratum.Engine/StratumDb.Inspection.cs` | `tests/Stratum.Engine.Tests/Diagnostics/Inspection/`, `tests/Stratum.Engine.IntegrationTests/` | — |
| API-EVT | 4 | core | verified | `src/Stratum.Abstractions/`, `src/Stratum.Engine/Diagnostics/` | `tests/Stratum.Engine.Tests/Diagnostics/` | — |
| API-MET | 4 | core | verified | `src/Stratum.Engine/Diagnostics/` | `tests/Stratum.Engine.Tests/Diagnostics/` | — |
| UI-CON | 6A | studio | verified | `src/Stratum.Studio/` | `tests/Stratum.Studio.Tests/` | 0011 |
| UI-KEY | 6A | studio | verified | `src/Stratum.Studio/` | `tests/Stratum.Studio.Tests/` | — |
| UI-EDT | 6A | studio | verified | `src/Stratum.Studio/` | `tests/Stratum.Studio.Tests/` | — |
| UI-LSM | 6B | studio | verified | `src/Stratum.Studio/` | `tests/Stratum.Studio.Tests/` | — |
| UI-MET | 6B | studio | verified | `src/Stratum.Studio/` | `tests/Stratum.Studio.Tests/` | — |
| UI-SST | 6B | studio | verified | `src/Stratum.Studio/` | `tests/Stratum.Studio.Tests/` | — |
| UI-WAL | 6B | studio | verified | `src/Stratum.Studio/` | `tests/Stratum.Studio.Tests/` | — |
| UI-LAB | 6B | studio | verified | `src/Stratum.Studio/` | `tests/Stratum.Studio.Tests/` | — |
| UI-SNP | 6A | studio | verified | `src/Stratum.Studio/` | `tests/Stratum.Studio.Tests/` | — |
| TL-CLI | 5 | qa-tooling | verified | `src/Stratum.Cli/` | `tests/Stratum.Cli.Tests/` | — |
| TL-BEN | 5 | qa-tooling | verified | `bench/Stratum.Benchmarks/` | `bench/Stratum.Benchmarks/` | — |
| TL-CI | 1 | core | verified | `.github/workflows/ci.yml` | `.github/workflows/ci.yml` | — |
| QA-UNI | 1–6 | all | verified | — | `tests/Stratum.Engine.Tests/`, `tests/Stratum.Studio.Tests/` | — |
| QA-MOD | 2, 4, 5 | qa-tooling | verified | `tests/Stratum.Engine.IntegrationTests/` | `tests/Stratum.Engine.IntegrationTests/` | — |
| QA-CRS | 2, 4, 5 | qa-tooling | verified | `tests/Stratum.Engine.IntegrationTests/` | `tests/Stratum.Engine.IntegrationTests/` | — |
| QA-STR | 5 | qa-tooling | verified | `tests/Stratum.Engine.IntegrationTests/` | `tests/Stratum.Engine.IntegrationTests/` | — |
| QA-FUZ | 5 | qa-tooling | verified | `fuzz/Stratum.Fuzz/` | `fuzz/Stratum.Fuzz.Tests/`, `tests/Stratum.Engine.Tests/SSTable/` | — |
| QA-HDL | 6B | studio | verified | `tests/Stratum.Studio.Tests/` | `tests/Stratum.Studio.Tests/` | — |

Notes on the table:

- Phases follow the phase plan of the project specification. Nodes that span several phases (SE-WAL, SE-MT, ST-BLM, ST-FTR, DU-REC, API-DB, API-INS, QA-MOD, QA-CRS) list each phase in which they land; the node reaches `done` only after its last phase.
- For test-only nodes (QA-MOD, QA-CRS, QA-STR, QA-FUZ, QA-HDL, QA-UNI) and for TL-BEN and TL-CI, the code and test paths coincide because the artifact is itself the verification asset. They satisfy the "node with tests" rule by running in CI.

## Non-Goals

The following are binding. They are not implemented, no extension points or hooks are prepared for them, and no format field is reserved for them.

- SQL or query language
- Network server or replication
- Multi-key transactions beyond atomic batches
- Range deletions (`DeleteRange`)
- Merge operators
- Column families
- Encryption at rest
- Multi-process access (a single-process `LOCK` file is the only cross-process mechanism, and it exists to reject a second opener)

## Change log

| Phase | Change |
|---|---|
| 0 | Initial mind map and traceability table written. All 48 nodes set to `planned`. |
| 1 | DU-FS, DU-SYNC, DU-LOCK, API-OPT and TL-CI set to `done`; QA-UNI set to `in-progress`. Primitives delivered with 100 percent line coverage. |
| 2 | Phase 1 nodes set to `verified`. SE-WB, SE-WQ, SE-WAL and SE-MT set to `done`. DU-REC, API-DB, QA-MOD and QA-CRS set to `in-progress` (WAL part delivered; completed in Phases 4 and 5). Interim Phase 2 rules recorded in ARCHITECTURE Appendix A. |
| 3 | Phase 2 nodes SE-WB, SE-WQ, SE-WAL and SE-MT set to `verified`. ST-BLK, ST-IDX, ST-BLM, ST-FTR, ST-CMP, RD-BC and RD-TC set to `done`. API-INS set to `in-progress` (SSTable part delivered; WAL and manifest inspection in Phase 5). Tables are not yet wired into the database. |
| 4 | Phase 3 nodes set to `verified`. VS-MAN, VS-VER, VS-FLS, VS-LCP, VS-GC, RD-GET, RD-ITR, RD-SNP, SE-BP, API-EVT, API-MET and DU-REC set to `done`. API-DB stays `in-progress` until verify and repair land in Phase 5. VS-GC code moved to `Version/` (obsolete file collection needs live-version tracking private to the version set). Attribution: shared read types to RD-GET/RD-ITR, shared version types to VS-MAN/VS-VER, metrics types and `DatabaseMetricsSource` to API-MET, event sink to API-EVT, table lookup tracing to ST-BLM, write stall controller to SE-BP. |
| 5 | Phase 4 nodes set to `verified`. QA-MOD, QA-CRS, QA-STR, QA-FUZ, DU-VFY, API-INS, API-DB, TL-CLI and TL-BEN set to `done`. Paths updated: verification and inspection partials of `StratumDb`, the WAL boundary, the CLI test project and the fuzz test project. File pins in the version set serve DU-VFY and API-INS jointly and are honored by VS-GC. |
| 6A | Phase 5 nodes set to `verified`. UI-CON, UI-KEY, UI-EDT and UI-SNP set to `done`: Studio shell, theme from the design tokens (light and dark), connection, key explorer with value editor and pending batch, snapshot manager; verified headless only. The snapshot manager shows a pinned-version count instead of a per-version table because the public API exposes only the count. |
| 6B | 6A nodes set to `verified`. UI-LSM, UI-MET, UI-SST, UI-WAL, UI-LAB, QA-HDL and QA-UNI set to `done`: LSM tree visualizer, metrics dashboard with custom-drawn charts (ADR 0013), SSTable and WAL inspectors, workload lab; headless view, control and view-model tests in both themes and under non-English cultures. |
| 7 | Release readiness: profiling-driven tuning (writes +48 to +62 percent with 169 B/op instead of 1,792 B/op; seek random +79 percent with no allocation; see docs/TUNING.md), XML documentation on the public surface, NuGet package metadata (packed in CI, not published), self-contained Studio publish profiles, release and weekly fuzzing workflows, README with real Studio screenshots. All nodes `verified`. |
