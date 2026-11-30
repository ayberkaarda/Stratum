using Avalonia.Controls;
using Stratum.Studio.App;

namespace Stratum.Studio.Views;

/// <summary>The main window; it hosts the <see cref="ShellView"/> and the closing indicator.</summary>
internal sealed partial class MainWindow : Window
{
    /// <summary>Creates the window.</summary>
    public MainWindow() => InitializeComponent();

    /// <summary>Sets the shutdown coordinator the closing indicator binds to.</summary>
    public ShutdownCoordinator? Shutdown
    {
        get => ClosingOverlay.DataContext as ShutdownCoordinator;
        set => ClosingOverlay.DataContext = value;
    }
}
