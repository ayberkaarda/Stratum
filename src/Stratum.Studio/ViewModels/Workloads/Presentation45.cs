using Stratum.Studio.Controls;
using Stratum.Studio.Services.Inspection;
using Stratum.Studio.Services.Lsm;
using Stratum.Studio.Services.Metrics;
using Stratum.Studio.Services.Workloads;
using Stratum.Studio.ViewModels.Shell;
namespace Stratum.Studio.ViewModels.Workloads;

internal sealed record WorkloadResultRowViewModel(WorkloadResult Model, string Run, string Workload, string Workers, string Duration,
    string OpsPerSecond, string P99, string P999, string WriteAmp, string Stall, BadgeViewModel Status);
