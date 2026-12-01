using Stratum.Studio.Controls;
using Stratum.Studio.Services.Inspection;
using Stratum.Studio.Services.Lsm;
using Stratum.Studio.Services.Metrics;
using Stratum.Studio.Services.Workloads;
using Stratum.Studio.ViewModels.Shell;
namespace Stratum.Studio.ViewModels.Metrics;

internal enum LatencyKind { Write, Read, Iterator }
internal sealed record MetricTileViewModel(string Title, string Value, string Unit, string Detail);
internal sealed record AmplificationViewModel(string Title, string Value, string Note, MetricSeries Series);
internal sealed record RatioViewModel(string Title, string Value, double Ratio, string Detail);
