# Concurrent stress

The default duration is six seconds. `STRATUM_STRESS_SECONDS` accepts 1 through 3600;
`STRATUM_STRESS_SEED` accepts a signed 32-bit integer and otherwise defaults to a random seed.
The duration and seed appear in test output and workload failure messages.

```powershell
$env:STRATUM_STRESS_SECONDS = '30'
$env:STRATUM_STRESS_SEED = '170001'
dotnet test --project tests/Stratum.Engine.IntegrationTests --no-restore --filter-namespace Stratum.Engine.IntegrationTests.Stress
```

Run long local repetitions in a hidden background process with separate logs. The acceptance run
uses twenty consecutive seeds, 170001 through 170020, at thirty seconds each. Each invocation runs
the entire stress namespace, including the deterministic flush-stall and abrupt-crash cases.

Each task has an independent seed-derived random stream. It determines batch key order, deletes,
value bytes, durability modes, point-read keys, iterator bounds, prefixes, seek targets, snapshot
holding intervals, manual compaction bounds (including unbounded and empty ranges), and jitter.
Most writes yield without a timer delay. The seed reproduces each task's operation sequence;
thread scheduling, interleaving and the number of operations completed before the deadline remain
nondeterministic. Iterator checks include both directions and direction changes under maintenance.
Long-lived iterators retain their versions while stepping across concurrent flushes and compactions.

Three writers replace private ranges atomically, with exact acknowledged final rounds as the model.
Every apply boundary checks that the snapshot sequence accounts for exactly the complete visible
rounds. This makes premature publication observable even in the default short run. Concurrent
readers check monotonic rounds, values, atomic batches, ordering and retained deleted keys.

A separate eight-writer workload overwrites four shared keys in multi-writer groups. An independent
WAL decoder computes each key's last value and maximum sequence; both must match the live view.
Pipelined unawaited puts must leave the last submitted value. An abrupt storage crash before clean
disposal must recover exactly that WAL model. The traffic-crash case arms a seeded WAL write fault
after all four writers acknowledge an Always round, then crashes while they continue writing.
Recovery must preserve at least every Always acknowledgement and expose complete atomic rounds.

At quiescence, no snapshot or iterator may retain a sequence. After full manual compaction and an
explicit collection checkpoint, every table on disk must belong to the current version and every
referenced table must exist and remain ordered. Terminal-level files can retain historical entries
until later overlapping input reaches that level; manual compaction does not rewrite level 6 alone.

The deterministic stall cases gate table writes at the immutable limit and table reads during an
L0 stop. Twelve concurrent flush barriers must coalesce at the immutable limit while user writes
remain blocked; barriers must complete while an L0 stop continues to hold user writes. Releasing
the gate must restore writes and permit compaction without changing the retained snapshot.
All tasks are awaited, shutdown is bounded, and unexpected background failures fail the test.
