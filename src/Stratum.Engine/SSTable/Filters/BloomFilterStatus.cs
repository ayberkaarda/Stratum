namespace Stratum.Engine.SSTable.Filters;

/// <summary>The outcome of opening a bloom filter block (FORMAT.md 8.8 reader rules).</summary>
internal enum BloomFilterStatus
{
    /// <summary>The block is usable; a reserved probe count makes every query "may contain".</summary>
    Valid,

    /// <summary>The bit array is shorter than 8 bytes; the block is corrupt.</summary>
    BitArrayTooShort,

    /// <summary>The probe count is zero; the block is corrupt.</summary>
    ZeroProbes,
}
