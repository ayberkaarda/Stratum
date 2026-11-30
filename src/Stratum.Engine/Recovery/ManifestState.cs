using System.Globalization;
using Stratum.Engine.IO;
using Stratum.Engine.Primitives;
using Stratum.Engine.Primitives.Comparers;
using Stratum.Engine.Version;

namespace Stratum.Engine.Recovery;

/// <summary>
/// A lenient replay of manifest edits for verification and repair: every rule that a normal open enforces by failing
/// (FORMAT 7.3, ARCHITECTURE 9 step 1) becomes a finding, and replay continues with the parts of an edit that can be
/// applied. Unlike <see cref="LsmVersion"/> it accepts overlapping deeper levels so they can be reported.
/// </summary>
internal sealed class ManifestState
{
    private readonly Dictionary<ulong, LeveledFile> _files = [];
    private readonly byte[]?[] _pointers = new byte[]?[LsmVersion.LevelCount];
    private readonly StratumOptions _options;
    private readonly InternalKeyComparer _comparer;
    private readonly string _name;
    private readonly FindingList _findings;
    private bool _identityReported;
    private string? _recordedExtractor;

    /// <summary>Initializes an empty state.</summary>
    /// <param name="options">The configured identities.</param>
    /// <param name="name">The relative manifest name used in findings.</param>
    /// <param name="findings">Receives the findings.</param>
    public ManifestState(StratumOptions options, string name, FindingList findings)
    {
        _options = options;
        _comparer = new InternalKeyComparer(options.Comparer);
        _name = name;
        _findings = findings;
    }

    /// <summary>Gets the number of applied edits.</summary>
    public int EditCount { get; private set; }

    /// <summary>Gets the replayed log number, if any edit set it.</summary>
    public ulong? LogNumber { get; private set; }

    /// <summary>Gets the replayed next file number, if any edit set it.</summary>
    public ulong? NextFileNumber { get; private set; }

    /// <summary>Gets the replayed sequence high-water mark, if any edit set it.</summary>
    public ulong? LastSequence { get; private set; }

    /// <summary>Gets or sets a value indicating whether every complete record of the manifest was decoded and
    /// applied: false after a framing defect other than a torn tail, an undecodable edit or a read failure, when the
    /// replayed references may miss files.</summary>
    public bool ReferencesComplete { get; set; } = true;

    /// <summary>Gets a value indicating whether a recorded identity differs from the configured one.</summary>
    public bool IdentityMismatch { get; private set; }

    /// <summary>Gets a value indicating whether the state names a log number, a next file number and a sequence
    /// high-water mark, so its references can be checked.</summary>
    public bool IsUsable => EditCount != 0 && LogNumber.HasValue && NextFileNumber.HasValue && LastSequence.HasValue;

    /// <summary>Gets the files of the replayed version in file-number order.</summary>
    /// <returns>The files and their levels.</returns>
    public List<LeveledFile> GetFiles()
    {
        var files = new List<LeveledFile>(_files.Values);
        files.Sort(static (left, right) => left.File.Number.CompareTo(right.File.Number));
        return files;
    }

    /// <summary>Applies one decoded edit.</summary>
    /// <param name="edit">The edit.</param>
    /// <param name="offset">The record offset, used in findings.</param>
    public void Apply(VersionEdit edit, long offset)
    {
        if (edit.IsSnapshot != (EditCount == 0))
        {
            Invalid(offset, EditCount == 0 ? "The first edit of the manifest is not a snapshot edit."
                : "An edit after the first one carries the snapshot marker.");
        }

        EditCount++;
        if (edit.ComparerName is { } comparer && comparer != _options.Comparer.Name)
        {
            Identity(offset, "The recorded comparer differs from the configured comparer.");
        }

        string? recorded = string.IsNullOrEmpty(edit.PrefixExtractorName) ? _recordedExtractor ?? edit.PrefixExtractorName
            : edit.PrefixExtractorName;
        if (!string.IsNullOrEmpty(recorded) && _options.PrefixExtractor is { } configured && recorded != configured.Name)
        {
            Identity(offset, "The recorded prefix extractor differs from the configured prefix extractor.");
        }

        _recordedExtractor = recorded;
        if (edit.LogNumber < LogNumber || edit.NextFileNumber < NextFileNumber || edit.LastSequence < LastSequence)
        {
            Invalid(offset, "The edit decreases the log number, the next file number or the sequence high-water mark.");
        }

        try
        {
            edit.ValidateKeyOrder(_comparer, _name, offset);
        }
        catch (StratumCorruptionException error)
        {
            Invalid(offset, error.Message);
        }

        foreach (DeletedFileEntry deleted in edit.DeletedFiles)
        {
            if (_files.TryGetValue(deleted.Number, out LeveledFile present) && present.Level == deleted.Level)
            {
                _files.Remove(deleted.Number);
            }
            else
            {
                Invalid(offset, string.Create(CultureInfo.InvariantCulture,
                    $"The edit deletes file {deleted.Number} at level {deleted.Level}, which is not present there."));
            }
        }

        foreach (NewFileEntry added in edit.NewFiles)
        {
            if (!_files.TryAdd(added.File.Number, new LeveledFile(added.Level, added.File)))
            {
                Invalid(offset, string.Create(CultureInfo.InvariantCulture,
                    $"The edit adds file {added.File.Number}, which is already present."));
            }
        }

        ulong? limit = edit.NextFileNumber ?? NextFileNumber;
        if (limit is { } next)
        {
            bool beyond = (edit.LogNumber ?? LogNumber) >= next;
            foreach (NewFileEntry added in edit.NewFiles)
            {
                beyond |= added.File.Number >= next;
            }

            foreach (DeletedFileEntry deleted in edit.DeletedFiles)
            {
                beyond |= deleted.Number >= next;
            }

            if (beyond)
            {
                Invalid(offset, "The edit references a file number at or above the next file number.");
            }
        }

        foreach (CompactPointerEntry pointer in edit.CompactPointers)
        {
            _pointers[pointer.Level] = pointer.InternalKey.ToArray();
        }

        LogNumber = Max(LogNumber, edit.LogNumber);
        NextFileNumber = Max(NextFileNumber, edit.NextFileNumber);
        LastSequence = Max(LastSequence, edit.LastSequence);
    }

    /// <summary>Checks the rules that hold after the last edit.</summary>
    public void Finish()
    {
        if (EditCount == 0)
        {
            Invalid(0, "The manifest holds no complete edit.");
            return;
        }

        if (!LogNumber.HasValue || !NextFileNumber.HasValue || !LastSequence.HasValue)
        {
            Invalid(0, "The replayed manifest does not record the log number, the next file number and the sequence high-water mark.");
        }

        if (NextFileNumber is { } next && ParseManifestNumber(_name) is { } number && number >= next)
        {
            Invalid(0, "The manifest number is not below the next file number.");
        }

        for (int level = 0; level < _pointers.Length; level++)
        {
            if (_pointers[level] is { } pointer && InternalKey.TryParse(pointer, out _, out _, out _) != InternalKeyStatus.Valid)
            {
                Invalid(0, string.Create(CultureInfo.InvariantCulture,
                    $"The compact pointer of level {level} is not a valid internal key."));
            }
        }

        LevelChecker.Check(GetFiles(), _comparer, presorted: false, _name, _findings);
    }

    private static ulong? Max(ulong? current, ulong? value) =>
        value is { } v ? (current is { } c ? Math.Max(c, v) : v) : current;

    private static ulong? ParseManifestNumber(string name) =>
        DatabaseFileNames.TryParse(name, out DatabaseFileKind kind, out long number)
        && kind == DatabaseFileKind.Manifest ? (ulong)number : null;

    private void Invalid(long offset, string message) =>
        _findings.Error(FindingCodes.ManifestStateInvalid, _name, offset, 0, message);

    private void Identity(long offset, string message)
    {
        IdentityMismatch = true;
        if (!_identityReported)
        {
            _identityReported = true;
            _findings.Error(FindingCodes.IdentityMismatch, _name, offset, 0, message);
        }
    }
}

/// <summary>A table file and the level that holds it.</summary>
/// <param name="Level">The level, 0 to 6.</param>
/// <param name="File">The file metadata.</param>
internal readonly record struct LeveledFile(int Level, FileMetadata File);

/// <summary>Checks the per-level ordering invariants of a version (FORMAT 7.3).</summary>
internal static class LevelChecker
{
    /// <summary>
    /// Reports every adjacent pair of files at levels 1 to 6 that is out of key order or overlaps in user-key space.
    /// </summary>
    /// <param name="files">The files of the version.</param>
    /// <param name="comparer">The database comparer.</param>
    /// <param name="presorted">True when each level is given in its stored order, which must already be sorted by
    /// smallest key; false to sort a set of files first.</param>
    /// <param name="fileName">The relative manifest name used in findings.</param>
    /// <param name="findings">Receives <c>level-overlap</c> findings.</param>
    public static void Check(IReadOnlyList<LeveledFile> files, InternalKeyComparer comparer, bool presorted,
        string fileName, FindingList findings)
    {
        for (int level = 1; level < LsmVersion.LevelCount; level++)
        {
            var at = new List<FileMetadata>();
            foreach (LeveledFile file in files)
            {
                if (file.Level == level)
                {
                    at.Add(file.File);
                }
            }

            if (!presorted)
            {
                at.Sort((left, right) =>
                {
                    int order = comparer.Compare(left.Smallest, right.Smallest);
                    return order != 0 ? order : left.Number.CompareTo(right.Number);
                });
            }

            for (int i = 1; i < at.Count; i++)
            {
                FileMetadata left = at[i - 1];
                FileMetadata right = at[i];
                if (comparer.Compare(left.Smallest, right.Smallest) > 0)
                {
                    findings.Error(FindingCodes.LevelOverlap, fileName, 0, 0, string.Create(CultureInfo.InvariantCulture,
                        $"Files {left.Number} and {right.Number} at level {level} are out of key order."));
                }
                else if (comparer.UserComparer.Compare(left.LargestUserKey, right.SmallestUserKey) >= 0)
                {
                    findings.Error(FindingCodes.LevelOverlap, fileName, 0, 0, string.Create(CultureInfo.InvariantCulture,
                        $"Files {left.Number} and {right.Number} overlap at level {level}."));
                }
            }
        }
    }
}
