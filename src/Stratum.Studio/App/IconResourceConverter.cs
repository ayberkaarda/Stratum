using System.Globalization;
using Avalonia;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace Stratum.Studio.App;

/// <summary>Resolves an <c>Icon.*</c> resource key from a view model into its geometry.</summary>
internal sealed class IconResourceConverter : IValueConverter
{
    /// <summary>Gets the shared instance.</summary>
    public static IconResourceConverter Instance { get; } = new();

    /// <inheritdoc />
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is string key
            && Application.Current is { } application
            && application.TryGetResource(key, application.ActualThemeVariant, out object? resource)
            && resource is Geometry geometry)
        {
            return geometry;
        }

        return null;
    }

    /// <inheritdoc />
    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException("Icon keys are resolved one way only.");
}
