using System.Diagnostics.CodeAnalysis;
using SharpFuzz;

namespace Stratum.Fuzz;

/// <summary>Command entry point of the fuzzing harness; fuzz/README.md describes the workflow.</summary>
internal static class Program
{
    /// <summary>The usage text written for an invalid command line.</summary>
    internal const string Usage = """
        Usage:
          Stratum.Fuzz list                      List the fuzz targets.
          Stratum.Fuzz run <target> [--afl]      Fuzz one target under libFuzzer (default) or AFL.
          Stratum.Fuzz replay <root>...          Replay every corpus file under <root>/<target>/.
          Stratum.Fuzz seed <root>               Write the canonical seed inputs under <root>/<target>/.
        """;

    private static int Main(string[] args) => Run(args, Console.Out, Console.Error);

    /// <summary>Runs one harness command other than <c>run</c>, which hands the process to the fuzzer.</summary>
    /// <param name="args">The arguments.</param>
    /// <param name="output">Standard output.</param>
    /// <param name="error">Standard error.</param>
    /// <returns>The process exit code: 0 success, 1 crash found during replay, 2 invalid arguments.</returns>
    internal static int Run(string[] args, TextWriter output, TextWriter error)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        switch (args)
        {
            case ["list"]:
                foreach (FuzzTarget target in FuzzTargets.All)
                {
                    output.WriteLine($"{target.Name}\t{target.Description}");
                }

                return 0;
            case ["run", string name, .. string[] rest] when rest is [] or ["--afl"]:
                if (FuzzTargets.Find(name) is not { } selected)
                {
                    error.WriteLine($"Unknown fuzz target '{name}'.");
                    return 2;
                }

                Fuzz(selected, afl: rest is ["--afl"]);
                return 0;
            case ["replay", .. string[] roots] when roots.Length > 0:
                return FuzzRunner.Replay(roots, output, error);
            case ["seed", string root]:
                output.WriteLine($"Wrote {FuzzRunner.WriteSeeds(root)} seed files.");
                return 0;
            default:
                error.WriteLine(Usage);
                return 2;
        }
    }

    // Native fuzzer handoff is an external process loop and is excluded from deterministic unit coverage by contract.
    [ExcludeFromCodeCoverage]
    private static void Fuzz(FuzzTarget target, bool afl)
    {
        if (afl)
        {
            Fuzzer.OutOfProcess.Run(stream =>
            {
                using var buffer = new MemoryStream();
                stream.CopyTo(buffer);
                FuzzRunner.RunGuarded(target, buffer.ToArray());
            });
        }
        else
        {
            Fuzzer.LibFuzzer.Run(input => FuzzRunner.RunGuarded(target, input));
        }
    }
}
