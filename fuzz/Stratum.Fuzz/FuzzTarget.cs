namespace Stratum.Fuzz;

/// <summary>Runs one parser over one input. Malformed input must end in <see cref="StratumCorruptionException"/>;
/// any other exception, a hang or an out-of-range access is a defect.</summary>
/// <param name="input">The raw input bytes.</param>
internal delegate void FuzzAction(ReadOnlySpan<byte> input);

/// <summary>One named fuzz target: the parser entry point and its canonical seed inputs.</summary>
/// <param name="Name">The stable target name; also the corpus subdirectory name.</param>
/// <param name="Description">A one-line description for the target list.</param>
/// <param name="Run">The parser entry point.</param>
/// <param name="CreateSeeds">Builds the canonical seed inputs (file name and bytes) with the engine encoders; the
/// result is deterministic.</param>
internal sealed record FuzzTarget(string Name, string Description, FuzzAction Run,
    Func<IReadOnlyList<KeyValuePair<string, byte[]>>> CreateSeeds);
