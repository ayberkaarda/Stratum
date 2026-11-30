namespace Stratum.Engine.Recovery;

/// <summary>The finding codes that verification and repair produce in addition to the table codes of
/// <see cref="Diagnostics.Inspection.TableVerifier"/> (shared by string value with log inspection).</summary>
internal static class FindingCodes
{
    public const string LogChecksumMismatch = "log-checksum-mismatch";
    public const string LogFramingInvalid = "log-framing-invalid";
    public const string LogTornTail = "log-torn-tail";
    public const string LogRecordTooLarge = "log-record-too-large";
    public const string WalBatchInvalid = "wal-batch-invalid";
    public const string WalSequenceRegression = "wal-sequence-regression";
    public const string ManifestEditInvalid = "manifest-edit-invalid";
    public const string FileLengthChanged = "file-length-changed";
    public const string WalSequenceGap = "wal-sequence-gap";
    public const string CurrentInvalid = "current-invalid";
    public const string ManifestStateInvalid = "manifest-state-invalid";
    public const string IdentityMismatch = "identity-mismatch";
    public const string MissingFile = "missing-file";
    public const string TableMetadataMismatch = "table-metadata-mismatch";
    public const string LevelOverlap = "level-overlap";
    public const string LockMissing = "lock-missing";
    public const string TraversalIncomplete = "traversal-incomplete";
    public const string RecoveryDiscarded = "recovery-discarded";
    public const string RepairBlockUnreadable = "repair-block-unreadable";
    public const string RepairWalGap = "repair-wal-gap";
    public const string RepairKeyConflict = "repair-key-conflict";
    public const string RepairSequenceUncertain = "repair-sequence-uncertain";
    public const string RepairExcludedFile = "repair-excluded-file";
    public const string RepairNothingToSalvage = "repair-nothing-to-salvage";

    // Table codes of the table verifier, used when a table cannot even be opened.
    public const string BlockChecksumMismatch = "block-checksum-mismatch";
    public const string BlockUnknownCompression = "block-unknown-compression";
    public const string BlockStructureInvalid = "block-structure-invalid";
    public const string BlockSizeExceedsLimit = "block-size-exceeds-limit";
}

/// <summary>Accumulates the findings of one verification or repair; single-threaded.</summary>
internal sealed class FindingList
{
    private readonly List<InspectionFinding> _items = [];

    /// <summary>Gets a value indicating whether an <see cref="FindingSeverity.Error"/> finding was added.</summary>
    public bool HasErrors { get; private set; }

    /// <summary>Gets the number of findings.</summary>
    public int Count => _items.Count;

    public void Error(string code, string fileName, long offset, long length, string message) =>
        Add(new InspectionFinding(FindingSeverity.Error, code, fileName, offset, length, message));

    public void Warning(string code, string fileName, long offset, long length, string message) =>
        Add(new InspectionFinding(FindingSeverity.Warning, code, fileName, offset, length, message));

    public void Information(string code, string fileName, long offset, long length, string message) =>
        Add(new InspectionFinding(FindingSeverity.Information, code, fileName, offset, length, message));

    public void Add(FindingSeverity severity, string code, string fileName, long offset, long length, string message) =>
        Add(new InspectionFinding(severity, code, fileName, offset, length, message));

    public void Add(InspectionFinding finding)
    {
        _items.Add(finding);
        HasErrors |= finding.Severity == FindingSeverity.Error;
    }

    /// <summary>Returns the findings ordered by file name (ordinal), then offset, keeping insertion order for
    /// ties.</summary>
    /// <returns>A read-only list.</returns>
    public IReadOnlyList<InspectionFinding> ToSortedList()
    {
        int[] order = new int[_items.Count];
        for (int i = 0; i < order.Length; i++)
        {
            order[i] = i;
        }

        Array.Sort(order, (left, right) =>
        {
            InspectionFinding a = _items[left];
            InspectionFinding b = _items[right];
            int result = string.CompareOrdinal(a.FileName, b.FileName);
            if (result == 0)
            {
                result = a.Offset.CompareTo(b.Offset);
            }

            return result != 0 ? result : left.CompareTo(right);
        });
        var sorted = new InspectionFinding[order.Length];
        for (int i = 0; i < order.Length; i++)
        {
            sorted[i] = _items[order[i]];
        }

        return Array.AsReadOnly(sorted);
    }
}
