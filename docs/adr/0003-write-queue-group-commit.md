# 0003. Write Queue and Group Commit

Status: Accepted
Date: 2026-11-30

## Context

Every mutation is an atomic WriteBatch with a contiguous sequence range. WAL append precedes visibility; acknowledgement semantics depend on the requested sync mode.

## Decision

Use one writer and FIFO admission with 1,024 request permits and a separate 64 MiB copied-byte budget, including queued and in-flight work. Obtain permits before copying; an oversized request obtains exclusive byte admission after previous work drains. Reject batches above 64 MiB encoded or 1,000,000 operations. Cancellation is honored only before admission; accepted writes report their actual outcome. Empty batches succeed without sequences, WAL or sync.

Check stalls before dequeueing user work: at 8 L0 files delay each request once by 1 ms; at 12 files or MaxImmutableMemTables block user dequeueing. Controls (flush barriers and timer sync requests) still run while stalled. Coalesce flush barriers and rotate only when an immutable slot is available. Manual compaction obtains its barrier and awaits flush before occupying the compaction worker; automatic L0 work can preempt queued manual steps.

Drain immediately available FIFO requests into a group up to 1 MiB, without intentional latency; a larger single request stands alone. Preserve batch order and boundaries in memory, reserve contiguous sequence subranges and encode the operations as one FORMAT 6.4 representation, one atomic WAL logical record. Exhausting 56-bit sequences rejects further writes without wraparound. Reserve MemTable capacity before append; rotate after a whole group, never inside it.

The strongest request mode governs a mixed group: Always > Interval > None. Always appends and fsyncs before MemTable publication and acknowledgement. Interval is acknowledged after append and MemTable publication; durability is targeted within one timer period (default 100 ms), subject to scheduling and I/O stalls. None requests no scheduled sync of its own. Timer controls capture the appended offset and pass it to one sync task so append can continue. Track completion only through that captured offset; Always joins outstanding sync and flushes its own required prefix. Rotation waits for the old segment's sync before new-segment appends. Flush barriers and clean shutdown also sync regardless of mode.

Link all group entries, Volatile.Write the view's final sequence ceiling, then complete callers and release permits. Append or unexpected apply failure faults writes; never publish a partial group. Any required fsync failure fail-stops writes and metadata installation, fails dependent waiters and is never retried to claim success. Reopen recovers complete records; uncertain I/O can leave a recoverable group whose caller saw failure.

## Alternatives considered

- One WAL append and sync per caller: rejected because it forfeits group commit and increases write overhead under concurrent load.
- Unbounded pending queue: rejected because it permits unbounded memory growth when producers exceed the writer's throughput.
- Apply to MemTable before WAL append: rejected because a failed append could expose a mutation that recovery cannot reproduce.
- Wait for timer sync before acknowledging Interval writes: rejected because it adds up to 100 ms latency per write without strengthening Always durability.

## Consequences

Positive: one serialized path preserves sequence order and batch atomicity while grouping amortizes WAL and sync costs. Negative: queue capacity and the 1 MiB group limit affect throughput and backpressure; interval durability targets one configured period but can take longer under scheduling or I/O stalls.
