# 0001. Runtime: .NET 11 STS

Status: Accepted
Date: 2026-11-30

## Context

Stratum targets C# 15 and requires an AOT-compatible engine with Zstandard block compression supplied by the BCL. The project specification also requires deterministic builds, nullable analysis, warnings as errors, and Windows and Linux support.

## Decision

Target .NET 11 STS and C# 15. Use the BCL `ZstandardEncoder` and `ZstandardDecoder` for the Zstd table codec. Pin the selected SDK in `global.json` and confirm actual SDK and API availability during foundation work. Keep the engine runtime dependencies to the BCL and `System.IO.Hashing`.

## Alternatives considered

- .NET 10 LTS: its mature deployment base lowers rollout cost, but it does not provide the selected .NET 11 BCL Zstandard surface, requiring a codec dependency or a different compression default. The chosen runtime keeps codec ownership and AOT validation within the BCL. Under the current [support policy](https://dotnet.microsoft.com/en-us/platform/support/policy), .NET 10 (released November 11, 2025) and .NET 11 (released November 10, 2026) both end support on November 14, 2028; the STS label does not give this pair different end dates. Plan runtime upgrades before that date.
- .NET 11 with an external Zstandard package: rejected because the engine's runtime dependency policy limits dependencies to the BCL and `System.IO.Hashing`.

## Consequences

Positive: the selected runtime provides the specified codec without an additional engine dependency and enables C# 15 features. Negative: adopting the newer runtime adds deployment and codec API validation work; SDK and codec availability must be verified and pinned before implementation, with runtime upgrades scheduled before the documented end of support.
