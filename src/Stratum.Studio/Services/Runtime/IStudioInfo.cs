namespace Stratum.Studio.Services.Runtime;

/// <summary>Version information shown by the shell.</summary>
internal interface IStudioInfo
{
    /// <summary>Gets the informational version of the Stratum.Engine assembly, without build metadata.</summary>
    string EngineVersion { get; }

    /// <summary>Gets the informational version of the Studio, without build metadata.</summary>
    string StudioVersion { get; }
}
