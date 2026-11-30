using Avalonia.Controls;

namespace Stratum.Studio.Views;

/// <summary>Acquire and release snapshots, see the sequences they pin, open an explorer bound to one.</summary>
internal sealed partial class SnapshotsView : UserControl
{
    /// <summary>Creates the view.</summary>
    public SnapshotsView() => InitializeComponent();
}
