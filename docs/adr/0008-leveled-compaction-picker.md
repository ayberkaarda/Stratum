# 0008. Leveled Compaction Picking

Status: Accepted
Date: 2026-11-30

## Context

The engine has seven levels. L0 files may overlap; L1 and deeper files are sorted and disjoint. Compaction must bound read amplification, avoid repeatedly selecting the same range, and limit output overlap with the next level.

## Decision

Use seven levels, target outputs 32 MiB, L1 target 256 MiB and tenfold targets thereafter. L0 score is file count / 4; L1..L5 scores are bytes / target. L6 is terminal, contributes occupancy statistics and is never an automatic source. Eligible score is >= 1. Select highest score, ties toward the shallower level. Within a level select the first file after its persisted compact pointer, wrapping at the end; equal key order ties use file number. The pointer stores the largest internal key of the last input, committed with the edit.

For L0 take the full transitive user-key overlap closure. Add all overlapping files from the next level, re-expand the source to the resulting range, and repeat until stable. Reserve inputs for one compaction job at a time; flushes may install concurrently. Rebase a completed edit onto the latest version after checking all reserved inputs remain present. The installer fills LogNumber, NextFileNumber and monotonic LastSequence from current state, never a stale job copy.

Merge in internal-key order. Retain versions above the oldest registered sequence and the newest version at or below it. Drop a tombstone only at or below that boundary and only when no unselected deeper level can contain its key; also drop hidden older input versions. Split outputs near target size and early when grandparent overlap exceeds ten target output sizes, always deferring a cut until the user-key run ends. L5-to-L6 has no grandparents. Trivial move requires exactly one source input, no next-level overlap and grandparent overlap within the same bound; commit level removal/addition and pointer together, without making the file obsolete.

Manual compaction obtains its writer barrier and waits for flush before joining the worker queue. Compact the requested half-open range progressively toward L6, allowing overlap expansion outside it and refreshing inputs after installation. Automatic L0 work preempts queued manual steps between jobs; controls remain runnable during user-write stalls. Cancellation stops future steps, without undoing installed edits.

## Alternatives considered

- Fixed-priority L0-first selection: rejected because it can starve deeper levels while their size scores grow.
- Select the first file in key order on every run: rejected because low-key ranges would be repeatedly favored.
- Compact every selected file into one output: rejected because it can create excessive grandparent overlap and undermine read costs.

- Score L6 as a source: rejected because no next level exists; terminal occupancy alone cannot define an output destination.
- Concurrent compactions: rejected to keep reservations, retention and edit rebasing deterministic while permitting parallel flush work.

## Consequences

Positive: score-based selection balances L0 pressure and level size, while pointer rotation distributes work across ranges. Negative: picker state and overlap calculations add metadata and planning work; ties, terminal-level behavior and edit rebasing follow explicit rules.
