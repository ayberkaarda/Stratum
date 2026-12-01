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
binary, same command line, one after the other (`artifacts/benchmarks/bench-idle-1.log`, `artifacts/benchmarks/bench-idle-2.log`, engine
metrics in `artifacts/benchmarks/bench-idle-1-metrics.txt` and `-2-metrics.txt`). Mean is the time of the whole workload of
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

## Phase 7 tuning

A profiling-driven pass over the write path and the iterator seek path. Same machine, runtime, dataset sizes and
command line as the Phase 5 baseline, so that baseline stays the reference and is the "before" column below. The
"after" numbers are two complete runs of the full suite on an otherwise idle machine, one after the other, same binary
(`artifacts/benchmarks/perf-after-1.log`, `artifacts/benchmarks/perf-after-2.log`, engine metrics in `artifacts/benchmarks/perf-after-1-metrics.txt`
and `-2-metrics.txt`). The engine metrics (WAL, flush and write amplification) are identical to the baseline: the
on-disk work per write did not change.

### Profiling method

`bench/Stratum.Benchmarks` gained an allocation profile mode:

```
bench/Stratum.Benchmarks/bin/Release/net11.0/Stratum.Benchmarks --alloc-profile
```

It runs a 100,000-entry sequential fill (`SyncMode.None`, after one unmeasured warm-up fill) and 100,000 random seeks
over a flushed and compacted database through the public API. It reports operations per second, allocated bytes per
operation (`GC.GetTotalAllocatedBytes`), and generation-0 and generation-1 collections. It also attributes the bytes to
types with the runtime's sampled `GCAllocationTick` events (one sample per roughly 100 KB allocated), which an
in-process `EventListener` receives. For writes it also reports the mean of the engine's `stratum.write.latency`
histogram (admission to completion) against the wall time per operation. The profile runs were taken while other
builds were running, so only the relative numbers matter (`artifacts/benchmarks/perf-profile-before.log`,
`artifacts/benchmarks/perf-profile-after.log`).

Allocation profile before the changes (sampled shares, approximate bytes per operation):

| Workload | Total | Main contributors |
|---|---:|---|
| fill sequential | 1,776 B/op, 9 gen0 | async state machine of `SubmitCoreAsync` 198 B; stack-trace `SByte[]` 181 B, `ExceptionDispatchInfo` 150 B and `OperationCanceledException` 123 B (one canceled wait per write); `Task` 170 B; async state machine of `PutAsync` 161 B; `ValueTaskSourceAsTask` 149 B; MemTable `Byte[]` 136 B; `WriteRequest` 96 B; `TwoTaskWhenAnyPromise` 80 B; channel waiter 50 B; `Task[]` 48 B; `List<Task>` 32 B |
| seek random | 8,631 B/op, 51 gen0 | `Byte[]` 8,243 B (two 4,104-byte key buffers of new block iterators); `BlockIterator` 237 B; `TableInternalIterator` 73 B; `TableIterator` 27 B |

To split the write time, the writer loop was temporarily instrumented with timestamps (the instrumentation was removed
afterwards). Per write, the request waited 1.0 microseconds in the queue, and committing it took 65.5 microseconds. Of
that, the WAL append took 62.2 microseconds, applying to the MemTable 0.8 and publication 0.1. The engine's write
latency mean (54 to 76 microseconds across profile runs) covers almost all of the wall time per write (57 to 79
microseconds), so the hand-off between caller and writer loop is not where the time goes.

### Changes and the evidence behind each

1. **Idle writer-loop wait without allocation** (`Write/WakeSignal.cs`, `WriteQueue`). Whenever the queue ran empty
   (after every write of a single sequential caller), the loop waited on `WaitToReadAsync().AsTask()` of both channels
   through `Task.WhenAny` with a new `List<Task>`. On the unbounded control channel each new wait canceled the earlier
   pending one, so every write created and threw an `OperationCanceledException` with its stack trace. This accounts
   for the `SByte[]`, `ExceptionDispatchInfo`, `OperationCanceledException`, `ValueTaskSourceAsTask`, `WhenAny`,
   channel waiter, `Task[]` and `List<Task>` rows, about 830 B per write, plus the cost of throwing. The idle wait is
   now a single-waiter auto-reset signal built on `ManualResetValueTaskSourceCore`. Every admission and every control
   request sets it after enqueuing, and closing sets it after completing the channels. The loop checks both channels
   before every wait, so no work is missed. Continuations still never run inline on the setting thread. Waits during
   a stall keep the previous channel-based wait, which also observes the change signal.
2. **Pooled write requests as their own completion source** (`Write/WriteRequest.cs`, `WriteQueue`, `StratumDb`). A
   write request is rented from a pool that the queue capacity bounds. The request implements `IValueTaskSource`, and
   when admission completes synchronously (a free permit, free bytes and room in the channel), `PutAsync`,
   `DeleteAsync` and `WriteAsync` return a `ValueTask` over it. These three are no longer `async` methods, so there is
   no state-machine box; their signatures are unchanged. Argument and state errors are still reported through the
   returned task. Observing the outcome returns the request to the pool. The writer loop now releases a request's
   buffer, byte budget and permit before completing it, so a reused request never races with its previous use. This
   removes the `PutAsync` and `SubmitCoreAsync` boxes, the `TaskCompletionSource` task and the per-write `WriteRequest`
   allocation (about 450 B per write). Control requests (flush barriers, sync boundaries) keep a
   `TaskCompletionSource`, because their waits are cancelable.
3. **Change signal task created on demand** (`Version/ChangeSignal.cs`, `WriteQueue.AdmitHeadAsync`). The publication
   of every group pulsed the version change signal, which allocated a new `TaskCompletionSource` each time, and the
   writer loop read the signal for every request even when nothing was stalled. The signal's task is now created only
   when something observes it, and the writer loop reads it only when the stall controller asks for a wait or a delay.
   It then evaluates again after reading it, so a pulse in between still ends the wait. This was about 90 B per write
   (`Task` and `TaskCompletionSource` in the intermediate profile).
4. **Level cursor reuse across seeks** (`Read/LevelIterator.cs`). Every `Seek` disposed the table cursor of the level
   and borrowed the table again. That built a new `TableInternalIterator`, `TableIterator` and two `BlockIterator`s
   with a 4,104-byte key buffer each, which is the whole 8.6 KB per seek. The level iterator now keeps the cursor of the
   current file open and reuses it when a seek lands in the same file. The version is pinned for the iterator's
   lifetime, so the same index is the same file. It still holds at most one table lease per level.

What remains on the write path: 169 B per write, all of it `Byte[]` (MemTable arena chunks) and `Int32[]` (skip-list
node slabs). That is the storage of the entries themselves, not per-request overhead. The synced fill shows 237 B per
write, because its fixed per-iteration costs are spread over only 5,000 writes. The write time is now dominated by the
positional WAL write system call. For `SyncMode.None` that write is the point at which an acknowledged write survives a
process crash, so it was left as it is. Buffering it in the process or preallocating the segment would weaken the
durability contract or change the recovery format. Durability and crash ordering are unchanged: append, sync when
required, apply, publish, then acknowledge, and a failed group is never published. The engine unit and integration
suites (crash, model and stress) pass unchanged, and new tests cover the wake signal, pooled request reuse and
failure, the on-demand change signal, and cursor reuse across seeks within and across level files (including an
allocation-free assertion for repeated seeks).

### Before and after

Before is the Phase 5 idle baseline (average of its two runs); after is the average of the two runs above. Spread is
the difference between the two after runs relative to run 1.

| Workload | Count | Sync | After run 1 mean (error) | After run 2 mean (error) | After run 1 ops/s | After run 2 ops/s | Before avg ops/s | After avg ops/s | Change | Spread | Before B/op | After B/op | Before gen0/1k | After gen0/1k |
|---|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| fill sequential | 100000 | None | 7.196 s (2.438 s) | 7.535 s (2.941 s) | 13,896 | 13,271 | 9,156 | 13,584 | +48 % | 4.5 % | 1,792.0 | 169.1 | 0.090 | 0.000 |
| fill sequential, synced | 5000 | Always | 2.488 s (0.0479 s) | 2.490 s (0.0735 s) | 2,010 | 2,008 | 1,625 | 2,009 | +24 % | 0.1 % | 1,859.7 | 237.0 | 0.000 | 0.000 |
| fill random | 100000 | None | 6.728 s (1.275 s) | 6.768 s (1.291 s) | 14,862 | 14,775 | 9,174 | 14,819 | +62 % | 0.6 % | 1,791.8 | 169.1 | 0.090 | 0.000 |
| overwrite | 100000 | None | 7.377 s (2.176 s) | 7.306 s (2.381 s) | 13,556 | 13,687 | 8,987 | 13,622 | +52 % | 1.0 % | 1,792.4 | 169.1 | 0.090 | 0.000 |
| read random | 100000 | None | 108.51 ms (1.459 ms) | 107.52 ms (1.500 ms) | 921,616 | 930,060 | 879,315 | 925,838 | +5.3 % | 0.9 % | 0.0 | 0.0 | 0.000 | 0.000 |
| read sequential | 100000 | None | 13.22 ms (0.117 ms) | 12.80 ms (0.175 ms) | 7,561,633 | 7,810,375 | 7,577,479 | 7,686,004 | +1.4 % | 3.3 % | 0.2 | 0.2 | 0.000 | 0.000 |
| seek random | 100000 | None | 106.01 ms (2.502 ms) | 108.19 ms (3.260 ms) | 943,296 | 924,342 | 520,828 | 933,819 | +79 % | 2.0 % | 8,584.1 | 0.2 | 0.510 | 0.000 |

Allocated per invocation: 16.13 MB for each 100,000-entry fill (170.9 MB before), 1.13 MB for the synced fill (8.87 MB
before) and 20.5 to 22.5 KB for a whole run of 100,000 seeks (858 MB before; the remainder is the iterator itself).

Variance: seek random no longer shows the bimodality of the baseline (33 percent spread between runs before, 2.0
percent now), and without per-seek garbage it triggers no collections. The synced fill's run-to-run spread dropped from
38 to 0.1 percent. The `SyncMode.None` fills still have a large error within a run (1.3 to 2.9 s on a 6.7 to 7.5 s
mean), which comes from the variable latency of the WAL write system call. Between the two runs they agree within 4.5
percent.

### Regression-policy verdict

Every workload is compared on the average of two runs against the baseline average, which the policy requires for
the high-variance workloads and which is applied to the stable ones too. The table above gives the numbers.

- **Fills, synced fill, overwrite, seek random:** faster, with fewer allocated bytes per operation. Each result is also
  better than the faster of the two baseline runs.
- **Read random:** above the slower baseline run (821,231) and its 10 percent threshold (739,000), and 5.3 percent
  above the baseline average.
- **Read sequential:** within 1.4 percent of the baseline average, inside the run-to-run spread of both measurements,
  and far above the 6.6 million threshold.

No workload regresses, and no allocation per operation increased.
