namespace Stratum.Studio.Controls;

/// <summary>
/// Colour role of a <see cref="StateBadge"/>. Engine-state kinds map to the <c>Brush.State.*</c>
/// tokens and are reserved for engine states; <see cref="Neutral"/> and <see cref="Accent"/> cover
/// everything else.
/// </summary>
internal enum BadgeKind
{
    /// <summary>Normal or unchecked state, drawn on Sunken in Secondary text.</summary>
    Neutral,

    /// <summary>Selection or the current item.</summary>
    Accent,

    /// <summary>Flush jobs, immutable MemTables and flush outputs.</summary>
    Flush,

    /// <summary>Compaction jobs, their inputs and outputs.</summary>
    Compaction,

    /// <summary>Write slowdown, warnings and torn tails.</summary>
    Slowdown,

    /// <summary>Writes stopped.</summary>
    Stopped,

    /// <summary>Deletes and tombstone density.</summary>
    Tombstone,

    /// <summary>Invalid checksums, errors and background failures.</summary>
    Corruption,

    /// <summary>Valid checksums, passed verification and healthy open sessions.</summary>
    Valid,
}
