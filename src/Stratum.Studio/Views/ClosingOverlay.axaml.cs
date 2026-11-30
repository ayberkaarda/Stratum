using Avalonia.Controls;

namespace Stratum.Studio.Views;

/// <summary>Closing indicator shown over the main window while quitting drains and closes the database.</summary>
internal sealed partial class ClosingOverlay : UserControl
{
    /// <summary>Creates the view.</summary>
    public ClosingOverlay() => InitializeComponent();
}
