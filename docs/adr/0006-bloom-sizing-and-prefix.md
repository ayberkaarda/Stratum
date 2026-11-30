# 0006. Bloom Sizing and Prefix Filters

Status: Accepted
Date: 2026-11-30

## Context

Point reads consult filters before reading candidate data blocks. Prefix-mode iterators can skip whole tables only when each table carries a compatible prefix filter.

## Decision

Follow FORMAT 8.8 exactly. BloomBitsPerKey and independent PrefixBloomBitsPerKey each default to 10 and accept 0..32; 0 disables that filter. Build the prefix filter only with an extractor. For each enabled filter: bits = max(n * bpk, 64), m_bytes = (bits + 7) / 8, m = m_bytes * 8, k = clamp((bpk * 69 + 50) / 100, 1, 30), integer arithmetic. Add distinct user keys or distinct extracted prefixes once, skipping consecutive duplicates; out-of-domain keys add no prefix. Seed-0 XxHash3-64 supplies low32 h1 and high32 h2; probe ((uint32)(h1 + i * h2)) mod m with wrapping arithmetic.

Persist the sticky extractor name in manifest tag 8 and in table properties when a prefix filter exists. Open fails only when configured and recorded names are both non-empty and differ. Opening without an extractor retains the recorded name and disables prefix mode. Files without a prefix filter remain valid and are never skipped. Missing filters mean may contain. Comparer names remain strict; both names are 1..255 UTF-8 bytes when non-empty. Prefix mode also checks actual extracted-prefix equality on returned keys.

## Alternatives considered

- Bloom only on internal keys: rejected because reads and prefix scans query user keys or extracted prefixes, and sequence/type suffixes do not improve those queries.
- A fixed single-hash probe: rejected because double hashing generates multiple probe positions from one 64-bit hash with less per-key work.
- Treat a missing prefix filter as a negative result: rejected because that would incorrectly skip tables that were written without prefix-filter metadata.

- Blocked blooms and per-block filters: rejected for format version 1 because whole-file filters provide one deterministic compact encoding and prefix rejection before data-block selection.

## Consequences

Positive: 10 bits and 7 probes provide the specification's default space/lookup tradeoff, and optional prefix filters can avoid whole-table reads safely. Negative: filters consume memory and can produce false positives; prefix-filter usefulness depends on extractor consistency and its persisted identity.
