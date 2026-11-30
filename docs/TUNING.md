# Tuning and performance baseline

This file holds the first benchmark baseline of Stratum (Phase 5) and the rule that later phases are measured against
it. All numbers below were copied from one BenchmarkDotNet run; nothing is estimated.

## Machine and runtime

| Item | Value |
|---|---|
| CPU | AMD Ryzen 5 7600 3.80GHz, 1 CPU, 12 logical and 6 physical cores |
| RAM | 31 GiB |
| OS | Windows 11 (10.0.26300.9974) |
| .NET SDK / runtime | .NET SDK 11.0.100, .NET 11.0.0 (11.0.0, 11.0.26.53018), X64 RyuJIT x86-64-v4 |
| Disk | NVMe SSD (PCIe 4.0); the temporary directory is on the system drive, physical file system |
| BenchmarkDotNet | 0.15.8 |
| Build | Release |

## Method

- Project: `bench/Stratum.Benchmarks`, public API only. Every database lives in a fresh directory under the temporary
  path, on the physical file system, and is deleted after the iteration or run.
- Keys: 16 bytes, an 8-byte fixed prefix plus a big-endian counter. Values: 100 seeded random bytes. Seed `20240611`.
  Random orders are one seeded permutation of the keys, so every key is touched exactly once per invocation.
- Options: defaults (32 MiB MemTable, Zstd level 1, 64 MiB block cache, 4 KiB data blocks, 10 bloom bits per key)
  except `SyncMode`, which every workload states explicitly (column `Sync`).
- Dataset: 100,000 entries (11.6 MB of user bytes) for every workload run with `SyncMode.None`; 5,000 entries
  (0.58 MB) for the workload with `SyncMode.Always`, because each write waits for a log sync.
- One invocation is one whole workload of `Count` operations (`InvocationCount=1`), so `Mean`, `Error` and `StdDev`
  describe the whole workload. `Ops/s` is `Count` divided by the mean, `Alloc B/op` is the allocation of one
  invocation divided by `Count`, and `Gen0/1k ops` is the number of generation-0 collections per 1000 entries. The
  `Allocated` column of BenchmarkDotNet is per invocation; its own `Gen0` column (per 1000 invocations) is hidden
  because an invocation is a whole workload.
- Job: in-process emit toolchain (the out-of-process project generator of BenchmarkDotNet 0.15.8 does not recognize
  the `net11.0` moniker), 1 launch, no overhead evaluation, `MemoryDiagnoser`. Write workloads: 2 warmup and 10 measured
  iterations. Read workloads: three unmeasured passes of every read workload in the global setup, then 6 warmup and 30
  measured iterations (an earlier run with 2 warmups showed a slower first regime of 44 ms per scan against 13-17 ms
  afterwards, which is why the read warmup was lengthened). In-process execution shares JIT and GC state across the
  workloads of one class, so small differences between runs of the same class are expected.
- Fills open a fresh database in the iteration setup. The measured region is the acknowledged writes only; the flush
  that follows and the database deletion are in the iteration cleanup and are not measured. `Overwrite` loads and
  compacts the 100,000 keys in its (unmeasured) setup, then replaces every key in random order.
- Reads share one database that is filled, flushed and fully compacted in the global setup, so every read is served from
  one table in the last level. The block cache warms during the run.

Command line (from the repository root):

```
dotnet build bench/Stratum.Benchmarks -c Release
bench/Stratum.Benchmarks/bin/Release/net11.0/Stratum.Benchmarks --filter '*' --artifacts <output directory>
```

Smoke run (in-process, 2,000 entries, 1 warmup and 2 iterations, exits non-zero when a benchmark fails):

```
dotnet run -c Release --project bench/Stratum.Benchmarks -- --smoke
```

Setting `STRATUM_BENCH_METRICS=<file>` makes every database append one line of engine metrics (amplification, byte
counters, files per level) before it is deleted; `STRATUM_BENCH_COUNT` overrides every dataset size.

## Baseline results (Phase 5)

Reference baseline for the regression policy: two complete runs of the full suite on an otherwise idle machine, same
binary, same command line, one after the other (`.orchestra/bench-idle-1.log`, `.orchestra/bench-idle-2.log`, engine
metrics in `.orchestra/bench-idle-1-metrics.txt` and `-2-metrics.txt`). Mean is the time of the whole workload of
`Count` operations. `Alloc B/op` and `Gen0/1k ops` were identical between the runs except where shown.

| Workload | Count | Sync | Run 1 mean (error) | Run 2 mean (error) | Run 1 ops/s | Run 2 ops/s | Average ops/s | Spread | Alloc B/op | Gen0/1k ops | Allocated (run 1) |
|---|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| fill sequential | 100000 | None | 10.66 s (1.459 s) | 11.20 s (2.904 s) | 9,381 | 8,931 | 9,156 | 4.8 % | 1,792.0 | 0.090 | 170.9 MB |
| fill sequential, synced | 5000 | Always | 3.659 s (1.630 s) | 2.654 s (0.0989 s) | 1,366 | 1,884 | 1,625 | 38 % | 1,859.7 | 0.000 | 8.87 MB |
| fill random | 100000 | None | 12.01 s (3.341 s) | 9.977 s (1.334 s) | 8,325 | 10,023 | 9,174 | 20 % | 1,791.8 | 0.090 | 170.88 MB |
| overwrite | 100000 | None | 10.51 s (1.551 s) | 11.82 s (2.852 s) | 9,512 | 8,462 | 8,987 | 11 % | 1,792.4 | 0.090 | 170.93 MB |
| read random | 100000 | None | 106.68 ms (0.983 ms) | 121.77 ms (2.811 ms) | 937,398 | 821,231 | 879,315 | 12 % | 0.0 | 0.000 | 0 |
| read sequential | 100000 | None | 12.86 ms (0.045 ms) | 13.55 ms (0.259 ms) | 7,774,168 | 7,380,790 | 7,577,479 | 5.1 % | 0.2 | 0.000 | 22,536 B |
| seek random | 100000 | None | 160.29 ms (10.567 ms) | 239.37 ms (15.721 ms) | 623,886 | 417,769 | 520,828 | 33 % | 8,584.1 | 0.510 | 858,413,952 B |

Spread is the difference between the two runs relative to run 1. The fills and the synced fill are bound by the
per-write hand-off and the log sync and vary the most; the scan is the most stable workload. Run 2 also shows the
seek-random bimodality in its error (15.7 ms) and run 1 shows the synced fill's high error (1.630 ms) from a few slow
iterations. Block cache hit ratio at the end of the read workloads: 0.9994 (the earlier fill-only databases report 0).
The machine was idle for these runs apart from resident build servers.

How to apply the policy to these numbers: a later measurement is a regression only when it is worse than the slower of
the two baseline runs by more than 10 percent (for example read sequential below 6.6 million entries per second, read
random below 740,000 reads per second) and the difference exceeds the error of both measurements. Workloads whose own
run-to-run spread is above 10 percent (fills, synced fill, seek random) must be compared on the average of at least two
runs of the new build against the average above.

### History

Earlier measurements of the same code, kept for context only (not the baseline): a first run with 2 read warmups gave a
scan mean of 23.64 ms because the first three iterations were in a slower regime (44 ms); after the read warmup was
lengthened, runs made while other builds and tests were active gave read random 405,000 to 891,000, seek random
473,000 to 635,000 and fills 6,700 to 10,800 operations per second, which is why the idle-machine runs above replace
them.

## Engine metrics of the runs

Taken from `EngineStats.Metrics` after the iteration (the fills after a final flush):

| Workload | User bytes | WAL bytes | Flush bytes | Compaction bytes | Write amplification | Files per level |
|---|---:|---:|---:|---:|---:|---|
| fill sequential / random | 11,600,000 | 13,802,863 | 11,603,810 | 0 read, 0 written | 2.19 | L0: 1 |
| fill sequential, synced | 580,000 | 690,143 | 580,654 | 0 read, 0 written | 2.19 | L0: 1 |
| overwrite (setup load included) | 23,200,000 | 25,707,304 | 23,207,622 | 0 read, 0 written | 2.11 | L0: 1, L6: 1 |
| read workloads | 11,600,000 | 13,802,863 | 11,603,810 | 0 read, 0 written | 2.19 | L6: 1 |

Read workloads: the block cache hit ratio at the end of the read run was 0.9994 (0.9962 in the full run), and the bloom
filter useful ratio stayed at 0 (the data lives in a single table, so no filter ever rejected a file).

## Observations

- Write amplification of the fills is 2.19: the WAL carries 1.19 times the user bytes (the record framing and the batch
  headers add 19 percent over 16 + 100 byte entries) and the flush writes the table once (1.0). No compaction ran in
  any fill, because 11.6 MB stays below the 32 MiB MemTable, so these runs do not exercise the leveled write cost. A
  later phase that wants a compaction-heavy baseline needs a dataset above the L0 trigger (a larger `Count`).
- The `SyncMode.None` fills reach roughly 9,000 writes per second on average (about 110 microseconds per acknowledged
  write) and allocate about 1.8 KB per write. Each write is an awaited `PutAsync` handed to the writer loop, so this is
  the per-request latency of the single-writer queue, not the throughput of batched writes; the group commit path is
  not exercised by a single sequential caller. Fill sequential, fill random and overwrite are within 2 percent of each
  other on average, as expected because the MemTable absorbs all of them before any table exists.
- `SyncMode.Always` averages 1,625 writes per second (about 615 microseconds per write): the NVMe log sync dominates,
  a factor of 5.6 below `SyncMode.None` on the averages. Run 1 had a few slow iterations (error 1.630 s).
- Point reads from one fully compacted table average 879,315 reads per second (about 1.1 microseconds each) and do not
  allocate. A full forward scan averages 7.6 million entries per second.
- `SeekRandom` allocates 8,584 bytes per seek (858 MB for 100,000 seeks) and triggers 0.51 generation-0 collections
  per 1000 seeks, which is 51 collections per invocation of 100,000 seeks; point reads and scans trigger none.
  Positioning an iterator is the one workload with a clear allocation cost and is the first candidate for tuning; the
  cost is per seek, not per entry scanned.
- Compression, block size and filter settings were not varied in this baseline.

## Regression policy

This baseline is the reference. From Phase 5 on, every phase reruns the six workloads (and the synced fill) with the
same command line on comparable hardware and compares mean time, operations per second and allocated bytes per
operation with the table above. A regression above 10 percent in any of these between two phases must be explained in
the pull request that causes it (cause, why it is accepted, and whether it is recoverable); an unexplained regression
blocks the merge. A result inside the reported error interval of the baseline is not a regression. When the machine,
runtime version or dataset sizes change, the baseline is re-measured first and this file is updated with the new header
and numbers.
