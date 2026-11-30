namespace Stratum.Engine.MemTable;

/// <summary>
/// The outcome of a point lookup in a <see cref="SkipListMemTable"/>.
/// </summary>
internal enum MemTableLookupResult
{
    /// <summary>No version of the user key is visible at the lookup sequence.</summary>
    NotFound,

    /// <summary>The newest visible version is a value.</summary>
    Found,

    /// <summary>The newest visible version is a deletion tombstone; older sources must not be consulted.</summary>
    Deleted,
}
