namespace Stratum;

/// <summary>
/// Persisted value type of an entry. The numeric values match the on-disk encoding.
/// </summary>
public enum EntryType : byte
{
    /// <summary>A deletion tombstone.</summary>
    Delete = 0,

    /// <summary>A value, possibly empty.</summary>
    Put = 1,
}

/// <summary>
/// Severity of an <see cref="InspectionFinding"/>.
/// </summary>
public enum FindingSeverity
{
    /// <summary>An informational observation.</summary>
    Information,

    /// <summary>A condition that does not invalidate the inspected data.</summary>
    Warning,

    /// <summary>Damage or an invariant violation.</summary>
    Error,
}
