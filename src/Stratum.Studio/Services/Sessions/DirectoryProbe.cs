namespace Stratum.Studio.Services.Sessions;

/// <summary>What a directory holds, as far as it can be told without opening it.</summary>
internal enum DirectoryProbeKind
{
    /// <summary>The directory does not exist.</summary>
    Missing,

    /// <summary>The directory exists and is empty.</summary>
    Empty,

    /// <summary>The directory holds a Stratum database.</summary>
    Database,

    /// <summary>The directory holds files but no Stratum database.</summary>
    NotADatabase,
}

/// <summary>
/// Read-only description of a database directory gathered from its file listing and the public
/// manifest inspection API, without taking the database lock.
/// </summary>
internal sealed record DirectoryProbe(
    string DirectoryPath,
    DirectoryProbeKind Kind,
    string? ManifestFileName,
    string? ComparerName,
    string? PrefixExtractorName,
    int TableFileCount,
    long TableBytes,
    IReadOnlyList<string> WalFileNames,
    long WalBytes);
