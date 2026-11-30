namespace Stratum.Engine.SSTable;

/// <summary>
/// Fixed sizes, limits and names of the SSTable format version 1 (FORMAT.md 8 and 10).
/// </summary>
internal static class TableFormat
{
    /// <summary>The table format version written in the footer.</summary>
    public const uint FormatVersion = 1;

    /// <summary>The footer magic, stored as the bytes of ASCII <c>STRATSST</c>.</summary>
    public const ulong Magic = 0x5453535441525453;

    /// <summary>The footer length in bytes.</summary>
    public const int FooterSize = 52;

    /// <summary>The length of the footer region that holds the two handles and their zero padding.</summary>
    public const int FooterHandlesSize = 40;

    /// <summary>The length of the trailer that follows every block: compression type and checksum.</summary>
    public const int BlockTrailerSize = 5;

    /// <summary>The largest uncompressed data block, including restarts and the restart count: 8 MiB.</summary>
    public const int MaxDataBlockContents = 8 * 1024 * 1024;

    /// <summary>The largest index, metaindex or properties block contents, including restarts and count: 1 GiB.</summary>
    public const int MaxMetaBlockContents = 1024 * 1024 * 1024;

    /// <summary>The largest filter block contents, including the probe-count byte: 1 GiB.</summary>
    public const int MaxFilterBlockContents = 1024 * 1024 * 1024;

    /// <summary>The restart interval of data blocks.</summary>
    public const int DataRestartInterval = 16;

    /// <summary>The restart interval of index, metaindex and properties blocks.</summary>
    public const int MetaRestartInterval = 1;

    /// <summary>Gets the metaindex name of the whole-key bloom filter block.</summary>
    public static ReadOnlySpan<byte> KeyFilterName => "filter.key.xxh3"u8;

    /// <summary>Gets the metaindex name of the prefix bloom filter block.</summary>
    public static ReadOnlySpan<byte> PrefixFilterName => "filter.prefix.xxh3"u8;

    /// <summary>Gets the metaindex name of the properties block.</summary>
    public static ReadOnlySpan<byte> PropertiesName => "properties"u8;
}
