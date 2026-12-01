namespace Stratum.Studio.Services.Inspection;

internal static class InspectionMapping
{
    public static ByteRange Range(BlockHandle handle) => new(checked((long)handle.Offset), checked((long)handle.Size));
    public static FindingInfo Finding(InspectionFinding finding) => new(finding.Severity, finding.Code, Path.GetFileName(finding.FileName), finding.Offset, finding.Length, finding.Message);
    public static VerifyResult Verify(VerifyReport report) => new(report.Complete, report.IsValid, report.FilesChecked, report.BytesChecked, report.DiscardedWalBytes, report.Findings.Take(10000).Select(Finding).ToArray());
    public static InspectionFailure Failure(Exception error) => new(error switch
    {
        OperationCanceledException => InspectionFailureKind.Canceled,
        Sessions.SessionClosedException => InspectionFailureKind.NoSession,
        FileNotFoundException or DirectoryNotFoundException or ArgumentOutOfRangeException => InspectionFailureKind.NotFound,
        UnauthorizedAccessException or System.Security.SecurityException => InspectionFailureKind.Io,
        StratumCorruptionException => InspectionFailureKind.Corruption,
        StratumException { Code: StratumErrorCode.IdentityMismatch } or NotSupportedException => InspectionFailureKind.Unsupported,
        _ => InspectionFailureKind.Io,
    }, error.Message);
}
