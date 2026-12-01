using Avalonia.Controls;

namespace Stratum.Studio.Views;

/// <summary>WAL segments and manifests: block map, records, batch contents, checksums and torn tails.</summary>
internal sealed partial class WalInspectorView : UserControl
{
    /// <summary>Creates the view.</summary>
    public WalInspectorView() => InitializeComponent();
}
