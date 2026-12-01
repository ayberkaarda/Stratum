using Avalonia.Controls;

namespace Stratum.Studio.Views;

/// <summary>Live charts from the engine meter: throughput, latency percentiles, pressure, amplification, cache and bloom.</summary>
internal sealed partial class MetricsView : UserControl
{
    /// <summary>Creates the view.</summary>
    public MetricsView() => InitializeComponent();
}
