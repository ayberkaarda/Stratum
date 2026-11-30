# SSTable golden files

The checked-in `.sst` files are read directly by `GoldenTableTests`. The test suite never updates them during an ordinary run.

To intentionally regenerate the fixtures after a format change, run the golden tests with `STRATUM_REGENERATE_GOLDEN=1`, then review the binary changes and run the tests again without the variable. From the repository root in PowerShell:

```powershell
$env:STRATUM_REGENERATE_GOLDEN = '1'
dotnet test --solution Stratum.slnx --no-restore --filter FullyQualifiedName~GoldenTableTests
Remove-Item Env:STRATUM_REGENERATE_GOLDEN
dotnet test --solution Stratum.slnx --no-restore --filter FullyQualifiedName~GoldenTableTests
```

Fixtures use uncompressed blocks, a fixed creation time of 2026-01-01T00:00:00Z, bytewise ordering, and fixed bloom settings. The two-entry fixture pins FORMAT 9.1 and 9.4 vectors; the footer assertion pins FORMAT 9.5.
