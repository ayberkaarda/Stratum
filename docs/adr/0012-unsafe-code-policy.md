# 0012. Unsafe Code in Primitives

Status: Accepted
Date: 2026-11-30

## Context

The engine uses spans and fixed-width codecs on hot paths and requires AOT compatibility. The project specification permits unsafe code only in `Stratum.Engine/Primitives` and requires an ADR to justify it.

## Decision

Permit unsafe code only under `Stratum.Engine/Primitives`. Its allowed purposes are arena allocation and unaligned fixed-width reads only when benchmarks show a repeatable improvement over the corresponding `BinaryPrimitives` implementation. All other code remains safe. Every unsafe block must have a nearby explanation of its memory-safety invariant and bounds/alignment assumptions, and a benchmark result must accompany any unaligned-read optimization. Reviewers must verify the invariant, bounds, lifetime, and benchmark evidence; unsafe code outside the permitted directory or without that evidence is rejected.

## Alternatives considered

- Prohibit unsafe code entirely: rejected because the specification allows arena implementation in Primitives and permits benchmark-justified unaligned reads.
- Allow unsafe code throughout the engine: rejected because it broadens the audit surface beyond the permitted low-level primitives.
- Use unaligned reads without comparative benchmarks: rejected because the extra memory-safety risk has no established performance benefit.

## Consequences

Positive: low-level optimization and arena work have a narrow, reviewable boundary, while the rest of the engine benefits from safe language checks. Negative: benchmark-backed unsafe changes require extra review and can be sensitive to target architecture and runtime version.
