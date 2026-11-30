using Avalonia.Controls;

namespace Stratum.Studio.Tests.Theme;

/// <summary>A specimen of every themed control, rendered to compare with the design system frame.</summary>
internal sealed partial class ThemeGallery : UserControl
{
    public ThemeGallery()
    {
        InitializeComponent();
        DataValidationErrors.SetErrors(InvalidHex, ["Odd number of hex digits"]);
    }
}
