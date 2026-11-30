namespace Stratum;

/// <summary>
/// Kind of a block inside a table file.
/// </summary>
public enum BlockKind
{
    /// <summary>A data block holding internal keys and values.</summary>
    Data,

    /// <summary>The bloom filter over user keys.</summary>
    KeyFilter,

    /// <summary>The bloom filter over extracted prefixes.</summary>
    PrefixFilter,

    /// <summary>The properties block.</summary>
    Properties,

    /// <summary>The metaindex block that locates the filter and properties blocks.</summary>
    Metaindex,

    /// <summary>The index block that locates the data blocks.</summary>
    Index,
}

/// <summary>
/// Outcome of checking the checksum of a persisted unit.
/// </summary>
public enum ChecksumStatus
{
    /// <summary>The stored checksum matches the stored bytes.</summary>
    Valid,

    /// <summary>The stored checksum does not match, the unit is truncated, or its trailer is malformed.</summary>
    Invalid,

    /// <summary>The checksum was not checked.</summary>
    NotChecked,
}
