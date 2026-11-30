using Stratum.Engine.Version;

namespace Stratum.Engine.Compaction;

/// <summary>Builds the event payloads of flush and compaction jobs (ARCHITECTURE.md 14.4).</summary>
internal static class JobEvents
{
    /// <summary>The operation name of flush failures.</summary>
    internal const string FlushOperation = "flush";

    /// <summary>The operation name of compaction failures.</summary>
    internal const string CompactionOperation = "compaction";

    /// <summary>Describes files at one level.</summary>
    /// <param name="files">The files.</param>
    /// <param name="level">Their level.</param>
    /// <param name="destination">Receives the descriptions.</param>
    /// <returns>The total size of the files.</returns>
    internal static long Describe(IReadOnlyList<FileMetadata> files, int level, List<FileDescription> destination)
    {
        long bytes = 0;
        foreach (FileMetadata file in files)
        {
            destination.Add(file.Describe(level));
            bytes += file.Size;
        }

        return bytes;
    }

    /// <summary>Builds the <see cref="EngineEventKind.BackgroundError"/> payload of a failed job.</summary>
    /// <param name="operation">The operation name.</param>
    /// <param name="error">The failure.</param>
    /// <returns>The payload; the code is the <see cref="StratumErrorCode"/> name.</returns>
    internal static ErrorEventData Error(string operation, Exception error)
    {
        string code = error switch
        {
            StratumException stratum => stratum.Code.ToString(),
            IOException => nameof(StratumErrorCode.Io),
            _ => nameof(StratumErrorCode.BackgroundFailure),
        };
        var corruption = error as StratumCorruptionException;
        return new ErrorEventData(operation, code, error.Message, corruption?.FileName, corruption?.Offset);
    }
}
