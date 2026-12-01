using Stratum.Studio.Controls;
using Stratum.Studio.Services.Inspection;
using Stratum.Studio.Services.Lsm;
using Stratum.Studio.Services.Metrics;
using Stratum.Studio.Services.Workloads;
using Stratum.Studio.ViewModels.Shell;
namespace Stratum.Studio.ViewModels.Inspection;

internal enum InspectorState { Empty, Loading, Loaded, Failed }
internal enum SstTab { Blocks, Index, Findings }
internal enum FileLayoutKind { Data, KeyFilter, PrefixFilter, Properties, Metaindex, Index, Footer }
internal sealed record FileLayoutSegment(FileLayoutKind Kind, long Offset, long Length, string Label, bool IsSelected);
internal sealed record KeyValueRowViewModel(string Key, string Value, string? Note);
internal sealed record SstBlockRowViewModel(SstBlockInfo Model, string Ordinal, string Kind, string Offset, string Stored,
    string Uncompressed, string Ratio, string Codec, BadgeViewModel Checksum);
internal sealed record SstEntryRowViewModel(SstEntryInfo Model, string Ordinal, string KeyText, string SequenceText, BadgeViewModel Type,
    string ValueText, bool IsDelete);
internal sealed record SstIndexRowViewModel(SstIndexEntryInfo Model, string Ordinal, string SeparatorText, string BlockText);
internal sealed record FindingRowViewModel(FindingInfo Model, BadgeViewModel Severity, string Location, string Message);
