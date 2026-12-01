using Stratum.Studio.Controls;
using Stratum.Studio.Services.Inspection;
using Stratum.Studio.Services.Lsm;
using Stratum.Studio.Services.Metrics;
using Stratum.Studio.Services.Workloads;
using Stratum.Studio.ViewModels.Shell;
namespace Stratum.Studio.ViewModels.Inspection;

internal sealed record LogFileItemViewModel(LogFileItem Model, string Name, string Detail, string SizeText, BadgeViewModel State);
internal sealed record LogRecordRowViewModel(LogRecordInfo Model, string Offset, string Bytes, string Fragments, string FirstSequence,
    string Operations, BadgeViewModel Checksum);
internal sealed record BatchViewModel(string Title, BadgeViewModel Badge, string Detail, IReadOnlyList<BatchEntryRowViewModel> Entries);
internal sealed record BatchEntryRowViewModel(string Ordinal, BadgeViewModel Op, string KeyText, string ValueText, bool IsDelete);
internal sealed record VersionEditViewModel(string Title, IReadOnlyList<KeyValueRowViewModel> Fields, IReadOnlyList<string> Added, IReadOnlyList<string> Removed);
