using Avalonia.Controls;

namespace Stratum.Studio.Views;

/// <summary>Levels, files, MemTables and running jobs of the open database; a file opens in the SSTable inspector.</summary>
internal sealed partial class LsmView : UserControl
{
    /// <summary>Creates the view.</summary>
    public LsmView() => InitializeComponent();
}
