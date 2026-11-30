using System.Globalization;

namespace Stratum.Fuzz;

/// <summary>The outcome of one input.</summary>
internal enum FuzzOutcome
{
    /// <summary>The parser accepted the input.</summary>
    Accepted,

    /// <summary>The parser rejected the input with <see cref="StratumCorruptionException"/>.</summary>
    Rejected,

    /// <summary>The parser threw another exception or exceeded the time limit: a defect.</summary>
    Crashed,
}

/// <summary>Executes targets over single inputs and replays corpus directories deterministically.</summary>
internal static class FuzzRunner
{
    /// <summary>The time one input may take during replay before it counts as a hang.</summary>
    public static readonly TimeSpan InputTimeLimit = TimeSpan.FromSeconds(10);
    private const long InputAllocationLimit = 128L * 1024 * 1024;

    /// <summary>Runs <paramref name="target"/> over <paramref name="input"/> and classifies the result.</summary>
    /// <param name="target">The target.</param>
    /// <param name="input">The input bytes.</param>
    /// <param name="failure">The exception of a crash, otherwise null.</param>
    /// <returns>The outcome.</returns>
    public static FuzzOutcome Execute(FuzzTarget target, byte[] input, out Exception? failure)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(input);
        long allocated = 0;
        Task<Exception?> run = Task.Factory.StartNew(() => Capture(target, input, out allocated), CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
        if (!run.Wait(InputTimeLimit))
        {
            failure = new TimeoutException(string.Create(CultureInfo.InvariantCulture,
                $"The input did not complete within {InputTimeLimit.TotalSeconds} seconds."));
            return FuzzOutcome.Crashed;
        }

        Exception? error = run.Result;
        if (allocated > InputAllocationLimit)
        {
            failure = new InvalidOperationException($"The input allocated {allocated} bytes, above the {InputAllocationLimit}-byte replay limit.");
            return FuzzOutcome.Crashed;
        }
        if (error is null)
        {
            failure = null;
            return FuzzOutcome.Accepted;
        }

        if (error is StratumCorruptionException)
        {
            failure = null;
            return FuzzOutcome.Rejected;
        }

        failure = error;
        return FuzzOutcome.Crashed;
    }

    /// <summary>Lets a corruption rejection pass and every other exception escape to the fuzzer as a crash.</summary>
    /// <param name="target">The target.</param>
    /// <param name="input">The input bytes.</param>
    public static void RunGuarded(FuzzTarget target, ReadOnlySpan<byte> input)
    {
        ArgumentNullException.ThrowIfNull(target);
        try
        {
            target.Run(input);
        }
        catch (StratumCorruptionException)
        {
            // A typed rejection is the required outcome for malformed input; anything else reaches the fuzzer.
            return;
        }
    }

    /// <summary>
    /// Replays every file under <c>root/target-name/</c> for each root. Files directly inside a root are ignored, so
    /// a root can hold a README.
    /// </summary>
    /// <param name="roots">The corpus roots.</param>
    /// <param name="output">Receives one summary line per target and root.</param>
    /// <param name="error">Receives one line per crash and per layout problem.</param>
    /// <returns>0 when nothing crashed, 1 when an input crashed, 2 when a root is missing or a directory names an
    /// unknown target.</returns>
    public static int Replay(IReadOnlyList<string> roots, TextWriter output, TextWriter error)
    {
        ArgumentNullException.ThrowIfNull(roots);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        if (roots.Count == 0)
        {
            error.WriteLine("No corpus root was given.");
            return 2;
        }

        int crashes = 0;
        foreach (string root in roots)
        {
            if (!Directory.Exists(root))
            {
                error.WriteLine($"Corpus root '{root}' does not exist.");
                return 2;
            }

            string[] directories = Directory.GetDirectories(root);
            Array.Sort(directories, StringComparer.Ordinal);
            foreach (string directory in directories)
            {
                string name = Path.GetFileName(directory);
                if (FuzzTargets.Find(name) is not { } target)
                {
                    error.WriteLine($"Corpus directory '{directory}' does not name a fuzz target.");
                    return 2;
                }

                crashes += ReplayDirectory(target, root, directory, output, error);
            }
        }

        return crashes == 0 ? 0 : 1;
    }

    /// <summary>Writes the canonical seeds of every target to <c>root/target-name/seed-name</c>, replacing files of
    /// the same name.</summary>
    /// <param name="root">The corpus root.</param>
    /// <returns>The number of files written.</returns>
    public static int WriteSeeds(string root)
    {
        ArgumentException.ThrowIfNullOrEmpty(root);
        int written = 0;
        foreach (FuzzTarget target in FuzzTargets.All)
        {
            string directory = Path.Combine(root, target.Name);
            Directory.CreateDirectory(directory);
            foreach (KeyValuePair<string, byte[]> seed in target.CreateSeeds())
            {
                File.WriteAllBytes(Path.Combine(directory, seed.Key), seed.Value);
                written++;
            }
        }

        return written;
    }

    private static Exception? Capture(FuzzTarget target, byte[] input, out long allocated)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        try
        {
            target.Run(input);
            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            return null;
        }
        catch (Exception error)
        {
            return error;
        }
        finally
        {
            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        }
    }

    private static int ReplayDirectory(FuzzTarget target, string root, string directory, TextWriter output,
        TextWriter error)
    {
        int accepted = 0;
        int rejected = 0;
        int crashes = 0;
        string[] files = Directory.GetFiles(directory, "*", SearchOption.AllDirectories);
        Array.Sort(files, StringComparer.Ordinal);
        foreach (string file in files)
        {
            switch (Execute(target, File.ReadAllBytes(file), out Exception? failure))
            {
                case FuzzOutcome.Accepted:
                    accepted++;
                    break;
                case FuzzOutcome.Rejected:
                    rejected++;
                    break;
                default:
                    crashes++;
                    error.WriteLine($"CRASH {target.Name} {file}: {failure}");
                    if (failure is TimeoutException)
                    {
                        output.WriteLine($"{target.Name} {root}: stopped after timeout to avoid accumulating runaway inputs");
                        return crashes;
                    }
                    break;
            }
        }

        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{target.Name} {root}: {files.Length} inputs, {accepted} accepted, {rejected} rejected, {crashes} crashed"));
        return crashes;
    }
}
