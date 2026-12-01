# Fuzzing persisted formats

Use an uninstrumented build for replay; after instrumentation, rebuild the harness with
`dotnet build fuzz/Stratum.Fuzz -c Release --no-restore --no-incremental` before replaying.
The checked-in corpus is replayed by `dotnet test --project fuzz/Stratum.Fuzz.Tests --no-restore` and by the harness:

```powershell
dotnet run --project fuzz/Stratum.Fuzz --no-restore -- replay fuzz/Stratum.Fuzz/Corpus fuzz/Stratum.Fuzz/Regressions
dotnet run --project fuzz/Stratum.Fuzz --no-restore -- list
```

Targets are `data-block`, `manifest-edit`, `table-footer`, `table-properties`, `wal-fragments`, and `wal-batch` (the
last target accepts raw WriteBatch payloads without WAL framing). To refresh canonical
encoder seeds, run `dotnet run --project fuzz/Stratum.Fuzz --no-restore -- seed fuzz/Stratum.Fuzz/Corpus`.

Only deterministic corpus replay and a fixed-seed in-process mutation loop have run. No coverage-guided campaign has
been recorded locally yet. The coverage-guided CI workflow described below schedules future campaigns. For a longer
local campaign, run each target for at least ten minutes on Linux with the commands below, retaining the output and
any crash corpus as the campaign log.

Install the command line instrumenter with `dotnet tool install SharpFuzz.CommandLine --version 2.3.0`.
This version matches the SharpFuzz library version in `Directory.Packages.props`; the command line tool requires
the .NET 10 runtime in addition to the SDK required by the repository. Build the harness in Release,
then instrument the engine assembly. This rewrites the assembly in place:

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

The `--afl` mode speaks only the AFL fork server protocol. Tools that execute a single input without the fork
server, such as `afl-showmap -o file < input`, set the shared memory variable but do not open the fork server
pipes, and the harness aborts. Give `afl-showmap` an input directory instead (`-i <dir> -o <out>`, optionally with
`-C` for combined coverage); it then runs every file through the fork server.

Keep minimized crashing inputs in `fuzz/Stratum.Fuzz/Regressions/<target>/` and add a focused engine regression test.
Before running replay after a campaign, rebuild the harness WITHOUT instrumentation using
`dotnet build fuzz/Stratum.Fuzz -c Release --no-restore --no-incremental`. Instrumented builds crash replay by design.
Run the replay command above before submitting. AFL++ can minimize a reproducer with `afl-tmin -i crash -o minimized
-- dotnet fuzz/Stratum.Fuzz/bin/Release/net11.0/Stratum.Fuzz.dll run data-block --afl`.

## Weekly and manual CI campaigns

The [coverage-guided fuzzing workflow](../.github/workflows/fuzz.yml) runs on Ubuntu every Monday at 03:23 UTC.
It can also be started from the Actions page with `workflow_dispatch`. The `duration_minutes` input defaults to
`5` and accepts whole minutes from `1` through `30` per target. All six targets run in separate matrix jobs,
so a crash in one target does not cancel the other campaigns.

Each job installs AFL++ through apt, pins SharpFuzz.CommandLine to the SharpFuzz library version from
`Directory.Packages.props`, and records that version in the job summary. It installs the .NET 10 runtime required
by the tool, builds the harness in Release and instruments `Stratum.Engine.dll`, where the persisted-format parsers
reside, using the same command shown above. Before the campaign, an `afl-showmap` smoke step replays the
target's corpus directory and checks that the combined coverage map is nonempty. AFL++ runs
the harness with `--afl`, reads the checked-in corpus for that target and stops after the selected duration.
The workflow checks that AFL++ wrote campaign statistics with a nonzero `execs_done`, so a startup failure
cannot pass as a completed campaign.

Campaign artifacts named `fuzz-<target>-<attempt>` hold a `fuzz-<target>.tar.gz` archive of the AFL++ findings and console logs for 14 days (AFL++ file names contain colons, which artifact uploads reject), including
crashing inputs under `crashes/` and timeouts under `hangs/`. Artifacts are uploaded even when the campaign fails.
A saved crash or hang fails the job. Download the artifact, reproduce and minimize the input, then retain it in
the regression directory and add a focused test as described above. A short campaign is a recurring check rather
than exhaustive parser validation.
