using Avalonia.Controls;

namespace Stratum.Studio.Views;

/// <summary>Create or open a database, edit options before open, recent databases, clean close.</summary>
internal sealed partial class ConnectionView : UserControl
{
    /// <summary>Creates the view.</summary>
    public ConnectionView() => InitializeComponent();
}
