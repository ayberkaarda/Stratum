using Stratum.Studio.Controls;
using Stratum.Studio.Services.Inspection;
using Stratum.Studio.Services.Lsm;
using Stratum.Studio.Services.Metrics;
using Stratum.Studio.Services.Workloads;
using Stratum.Studio.ViewModels.Shell;
namespace Stratum.Studio.ViewModels.Lsm;

internal sealed record SelectedFileViewModel(LsmFile File, string FileName, BadgeViewModel Level, string SizeText, string SizeBytesText,
    string SequenceText, string SmallestText, string LargestText,
    string? EntriesText, string? TombstonesText, string? CompressionText, string? DataBlocksText, string? BloomText, string? CreatedText);
internal sealed record RunningJobViewModel(ulong JobId, BadgeViewModel Badge, string Route, string Detail);
internal sealed record EngineEventViewModel(ulong Id, string TimeText, BadgeViewModel Kind, string IdText, string Detail);
internal sealed record TimelineSpanViewModel(JobSpanKind Kind, double Start, double End, string? Label);
