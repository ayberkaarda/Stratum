# Stratum.Abstractions

The public contracts of the Stratum LSM-tree storage engine for .NET, without the engine itself. Reference this package to configure, observe or inspect a database from code that must not depend on the implementation.

It contains:

- **Options:** `StratumOptions`, `ReadOptions`, `WriteOptions`, `SyncMode` and `BlockCompression`.
- **Key ordering:** `IKeyComparer` with the default `BytewiseKeyComparer`, and `IPrefixExtractor` for prefix iteration.
- **Errors:** `StratumException`, `StratumCorruptionException`, `DatabaseLockedException` and `StratumErrorCode`.
- **Events and diagnostics:** `IEngineEventListener`, `EngineEvent` and `EngineStats`.
- **Reading types:** the abstract `Snapshot` and `StratumIterator`.
- **Inspection models:** the table and write-ahead log inspection types and options.

```csharp
using Stratum;

var options = new StratumOptions
{
    SyncMode = SyncMode.Always,
    CreateIfMissing = true,
};
```

Opening a database (`StratumDb.OpenAsync`) requires the `Stratum.Engine` package, which depends on this one.

Architecture, file formats and recovery are documented in the repository: https://github.com/ayberkaarda/Stratum
