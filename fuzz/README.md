# Fuzzing persisted formats

The checked-in corpus is replayed by `dotnet test --project fuzz/Stratum.Fuzz.Tests --no-restore` and by the harness:

```powershell
dotnet run --project fuzz/Stratum.Fuzz --no-restore -- replay fuzz/Stratum.Fuzz/Corpus fuzz/Stratum.Fuzz/Regressions
dotnet run --project fuzz/Stratum.Fuzz --no-restore -- list
```

Targets are `data-block`, `manifest-edit`, `table-footer`, `table-properties`, `wal-fragments`, and `wal-batch` (the
last target accepts raw WriteBatch payloads without WAL framing). To refresh canonical
encoder seeds, run `dotnet run --project fuzz/Stratum.Fuzz --no-restore -- seed fuzz/Stratum.Fuzz/Corpus`.

Only deterministic corpus replay and a fixed-seed in-process mutation loop have run. No coverage-guided campaign has
been run yet. Run each target for at least ten minutes on Linux with the commands below, retaining the output and any
crash corpus as the campaign log.

Install the command line instrumenter with `dotnet tool install SharpFuzz.CommandLine`. Build the harness in Release,
then instrument the engine assembly. This writes the instrumented assembly alongside the original:

```powershell
dotnet build fuzz/Stratum.Fuzz -c Release --no-restore
sharpfuzz fuzz/Stratum.Fuzz/bin/Release/net11.0/Stratum.Engine.dll
```

Install and configure the .NET `libfuzzer-dotnet` driver for the installed runtime. The driver, not the application,
starts the libFuzzer campaign. From the repository root run:

```powershell
libfuzzer-dotnet --target_path=fuzz/Stratum.Fuzz/bin/Release/net11.0/Stratum.Fuzz --target_arg="run data-block" fuzz/Stratum.Fuzz/Corpus/data-block
```

On Linux, install AFL++ and launch the harness in its AFL stdin mode:

```sh
AFL_SKIP_BIN_CHECK=1 afl-fuzz -t 10000 -i fuzz/Stratum.Fuzz/Corpus/data-block -o findings -- dotnet fuzz/Stratum.Fuzz/bin/Release/net11.0/Stratum.Fuzz.dll run data-block --afl
```

Keep minimized crashing inputs in `fuzz/Stratum.Fuzz/Regressions/<target>/` and add a focused engine regression test.
Run the replay command above before submitting. AFL++ can minimize a reproducer with `afl-tmin -i crash -o minimized
-- dotnet fuzz/Stratum.Fuzz/bin/Release/net11.0/Stratum.Fuzz.dll run data-block --afl`.
