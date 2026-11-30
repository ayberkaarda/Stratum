using System.Reflection;

namespace Stratum.Studio.Services.Runtime;

/// <summary><see cref="IStudioInfo"/> read from assembly attributes.</summary>
internal sealed class StudioInfo : IStudioInfo
{
    /// <summary>Reads the versions of the engine and Studio assemblies.</summary>
    public StudioInfo()
    {
        EngineVersion = ReadVersion(typeof(StratumDb).Assembly);
        StudioVersion = ReadVersion(typeof(StudioInfo).Assembly);
    }

    /// <inheritdoc />
    public string EngineVersion { get; }

    /// <inheritdoc />
    public string StudioVersion { get; }

    private static string ReadVersion(Assembly assembly)
    {
        string? informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (string.IsNullOrEmpty(informational))
        {
            return assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        }

        int metadata = informational.IndexOf('+', StringComparison.Ordinal);
        return metadata < 0 ? informational : informational[..metadata];
    }
}
