namespace Stratum.Fuzz.Tests;

public sealed class CorpusReplayTests
{
    private static readonly string[] Roots = ["Corpus", "Regressions"];

    public static TheoryData<string, string> Inputs()
    {
        var data = new TheoryData<string, string>();
        foreach (string root in Roots)
        {
            string path = Path.Combine(AppContext.BaseDirectory, root);
            if (!Directory.Exists(path))
            {
                continue;
            }

            foreach (string directory in Directory.GetDirectories(path))
            {
                foreach (string file in Directory.GetFiles(directory, "*", SearchOption.AllDirectories))
                {
                    data.Add(Path.GetFileName(directory), Path.GetRelativePath(AppContext.BaseDirectory, file));
                }
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Inputs))]
    public void Input_IsAcceptedOrRejectedWithCorruption(string targetName, string relativePath)
    {
        FuzzTarget? target = FuzzTargets.Find(targetName);
        Assert.NotNull(target);

        FuzzOutcome outcome = FuzzRunner.Execute(target, File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,
            relativePath)), out Exception? failure);

        Assert.True(outcome != FuzzOutcome.Crashed, $"{relativePath}: {failure}");
    }

    [Fact]
    public void EveryTarget_HasCheckedInSeeds()
    {
        foreach (FuzzTarget target in FuzzTargets.All)
        {
            string directory = Path.Combine(AppContext.BaseDirectory, "Corpus", target.Name);
            Assert.True(Directory.Exists(directory), target.Name);
            foreach (KeyValuePair<string, byte[]> seed in target.CreateSeeds())
            {
                Assert.Equal(seed.Value, File.ReadAllBytes(Path.Combine(directory, seed.Key)));
            }
        }
    }

    [Fact]
    public void Replay_OfCheckedInRoots_Succeeds()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        string[] roots = [.. Roots.Select(root => Path.Combine(AppContext.BaseDirectory, root))];

        int exitCode = Program.Run(["replay", .. roots], output, error);

        Assert.Equal(0, exitCode);
        Assert.Empty(error.ToString());
    }

    [Fact]
    public void FixedSeedMutations_AreTypedRejectionsOrAccepted()
    {
        var random = new Random(0x5A17);
        foreach (FuzzTarget target in FuzzTargets.All)
        {
            IReadOnlyList<KeyValuePair<string, byte[]>> seeds = target.CreateSeeds();
            for (int iteration = 0; iteration < 20_000; iteration++)
            {
                byte[] input;
                if (iteration % 3 == 0)
                {
                    input = new byte[random.Next(0, 256)];
                    random.NextBytes(input);
                }
                else
                {
                    byte[] seed = seeds[random.Next(seeds.Count)].Value;
                    input = seed.ToArray();
                    int edits = random.Next(1, 5);
                    for (int edit = 0; edit < edits && input.Length > 0; edit++)
                    {
                        int position = random.Next(input.Length);
                        input[position] ^= (byte)(1 << random.Next(8));
                    }
                }

                FuzzOutcome outcome = FuzzRunner.Execute(target, input, out Exception? failure);
                Assert.True(outcome != FuzzOutcome.Crashed,
                    $"target={target.Name}; seed=0x5A17; iteration={iteration}; input={Convert.ToHexString(input)}; failure={failure}");
            }
        }
    }

    [Fact]
    public void Replay_CountsCrashesRejectionsAndUnknownTargets()
    {
        string root = Path.Combine(Path.GetTempPath(), "stratum-fuzz-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "manifest-edit"));
            File.WriteAllBytes(Path.Combine(root, "manifest-edit", "truncated"), [0xFF]);
            using var output = new StringWriter();
            using var error = new StringWriter();

            Assert.Equal(0, FuzzRunner.Replay([root], output, error));
            Assert.Contains("1 rejected", output.ToString(), StringComparison.Ordinal);

            Directory.CreateDirectory(Path.Combine(root, "no-such-target"));
            Assert.Equal(2, FuzzRunner.Replay([root], output, error));
            Assert.Equal(2, FuzzRunner.Replay([Path.Combine(root, "missing")], output, error));
            Assert.Equal(2, FuzzRunner.Replay([], output, error));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Execute_ClassifiesUntypedExceptionsAsCrashes()
    {
        var target = new FuzzTarget("throws", "Throws an untyped exception.",
            static _ => throw new InvalidOperationException("defect"), static () => []);

        Assert.Equal(FuzzOutcome.Crashed, FuzzRunner.Execute(target, [], out Exception? failure));
        Assert.IsType<InvalidOperationException>(failure);
        Assert.Throws<InvalidOperationException>(() => FuzzRunner.RunGuarded(target, []));
    }

    [Fact]
    public void Runner_RejectsInvalidArguments()
    {
        FuzzTarget target = FuzzTargets.All[0];
        Assert.Throws<ArgumentNullException>(() => FuzzRunner.Execute(null!, [], out _));
        Assert.Throws<ArgumentNullException>(() => FuzzRunner.Execute(target, null!, out _));
        Assert.Throws<ArgumentNullException>(() => FuzzRunner.RunGuarded(null!, []));
        Assert.Throws<ArgumentNullException>(() => FuzzRunner.Replay(null!, TextWriter.Null, TextWriter.Null));
        Assert.Throws<ArgumentNullException>(() => FuzzRunner.Replay([], null!, TextWriter.Null));
        Assert.Throws<ArgumentNullException>(() => FuzzRunner.Replay([], TextWriter.Null, null!));
        Assert.Throws<ArgumentException>(() => FuzzRunner.WriteSeeds(string.Empty));
    }

    [Fact]
    public void Execute_ClassifiesTimeoutAndRunGuardedAllowsTypedCorruption()
    {
        var delayed = new FuzzTarget("delayed", "Delays an input.",
            static _ => Thread.Sleep(FuzzRunner.InputTimeLimit + TimeSpan.FromSeconds(1)), static () => []);
        var corrupt = new FuzzTarget("corrupt", "Rejects an input.",
            static _ => throw new StratumCorruptionException("malformed", "fuzz", 0), static () => []);

        Assert.Equal(FuzzOutcome.Crashed, FuzzRunner.Execute(delayed, [], out Exception? failure));
        Assert.IsType<TimeoutException>(failure);
        FuzzRunner.RunGuarded(corrupt, []);
    }

    [Fact]
    public void Commands_ListSeedAndRejectInvalidArguments()
    {
        string root = Path.Combine(Path.GetTempPath(), "stratum-fuzz-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var output = new StringWriter();
            using var error = new StringWriter();

            Assert.Equal(0, Program.Run(["list"], output, error));
            Assert.Contains("manifest-edit", output.ToString(), StringComparison.Ordinal);
            Assert.Equal(0, Program.Run(["seed", root], output, error));
            Assert.True(File.Exists(Path.Combine(root, "manifest-edit", "snapshot-edit")));
            Assert.Equal(2, Program.Run(["run", "no-such-target"], output, error));
            Assert.Equal(2, Program.Run([], output, error));
            Assert.Contains("Usage", error.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
