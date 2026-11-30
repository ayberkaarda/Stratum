namespace Stratum;

/// <summary>
/// Description of one live table file.
/// </summary>
/// <param name="Number">The file number.</param>
/// <param name="Level">The level, 0..6.</param>
/// <param name="SizeBytes">The file size in bytes.</param>
/// <param name="SmallestKey">The smallest internal key.</param>
/// <param name="LargestKey">The largest internal key.</param>
/// <param name="SmallestSequence">The smallest entry sequence.</param>
/// <param name="LargestSequence">The largest entry sequence.</param>
public sealed record FileDescription(
    ulong Number,
    int Level,
    long SizeBytes,
    ReadOnlyMemory<byte> SmallestKey,
    ReadOnlyMemory<byte> LargestKey,
    ulong SmallestSequence,
    ulong LargestSequence);

/// <summary>
/// Description of a published version.
/// </summary>
/// <param name="Id">The version identifier.</param>
/// <param name="VisibleSequence">The visible sequence of the version.</param>
/// <param name="LogNumber">The first live write-ahead log number.</param>
/// <param name="ManifestNumber">The current manifest number.</param>
/// <param name="LiveWalNumbers">The live write-ahead log numbers.</param>
/// <param name="Files">The live table files.</param>
/// <param name="CompactPointers">The per-level compaction pointers.</param>
public sealed record VersionDescription(
    ulong Id,
    ulong VisibleSequence,
    ulong LogNumber,
    ulong ManifestNumber,
    IReadOnlyList<ulong> LiveWalNumbers,
    IReadOnlyList<FileDescription> Files,
    IReadOnlyList<CompactionPointer> CompactPointers);

/// <summary>
/// The internal key at which the next compaction of a level resumes.
/// </summary>
/// <param name="Level">The level.</param>
/// <param name="InternalKey">The internal key.</param>
public sealed record CompactionPointer(int Level, ReadOnlyMemory<byte> InternalKey);

/// <summary>
/// A structured inspection, verification or repair finding.
/// </summary>
/// <param name="Severity">The severity.</param>
/// <param name="Code">The stable finding code.</param>
/// <param name="FileName">The file name relative to the database directory.</param>
/// <param name="Offset">The byte offset of the affected region.</param>
/// <param name="Length">The length of the affected region in bytes.</param>
/// <param name="Message">A description that contains no key or value content.</param>
public sealed record InspectionFinding(
    FindingSeverity Severity,
    string Code,
    string FileName,
    long Offset,
    long Length,
    string Message);

/// <summary>
/// Result of a verification.
/// </summary>
/// <param name="Complete">Whether every unit in scope was checked.</param>
/// <param name="IsValid">Whether no error finding was produced.</param>
/// <param name="FilesChecked">The number of files checked.</param>
/// <param name="BytesChecked">The number of bytes checked.</param>
/// <param name="DiscardedWalBytes">The unsynced write-ahead log bytes that recovery would discard.</param>
/// <param name="Findings">The findings.</param>
public sealed record VerifyReport(
    bool Complete,
    bool IsValid,
    long FilesChecked,
    long BytesChecked,
    long DiscardedWalBytes,
    IReadOnlyList<InspectionFinding> Findings);

/// <summary>
/// Result of an offline repair.
/// </summary>
/// <param name="Installed">Whether a repaired manifest was installed.</param>
/// <param name="PrefixContractPreserved">Whether the batch-prefix guarantee still holds.</param>
/// <param name="NewManifestNumber">The installed manifest number, if any.</param>
/// <param name="RecoveredEntries">The number of salvaged entries.</param>
/// <param name="PreservedFiles">Files kept aside for manual examination.</param>
/// <param name="Findings">The findings.</param>
public sealed record RepairReport(
    bool Installed,
    bool PrefixContractPreserved,
    ulong? NewManifestNumber,
    long RecoveredEntries,
    IReadOnlyList<string> PreservedFiles,
    IReadOnlyList<InspectionFinding> Findings);
