using System.Globalization;
using Avalonia.Data;
using Avalonia.Data.Converters;

namespace Stratum.Studio.Views.Converters;

/// <summary>
/// Converts a value to <see langword="true"/> when it equals the converter parameter, so a group of
/// radio buttons or visibility switches can bind to one enum property. Converting back yields the
/// parameter for <see langword="true"/> and leaves the source unchanged otherwise. A
/// <see langword="null"/> parameter matches a <see langword="null"/> value.
/// </summary>
internal sealed class EnumMatchConverter : IValueConverter
{
    /// <summary>Gets the shared instance.</summary>
    public static EnumMatchConverter Instance { get; } = new();

    /// <inheritdoc />
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => Equals(value, parameter);

    /// <inheritdoc />
    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? parameter : BindingOperations.DoNothing;
}

/// <summary>
/// Converts a value to <see langword="true"/> when it differs from the converter parameter; the
/// inverse of <see cref="EnumMatchConverter"/>, for one-way visibility.
/// </summary>
internal sealed class EnumMismatchConverter : IValueConverter
{
    /// <summary>Gets the shared instance.</summary>
    public static EnumMismatchConverter Instance { get; } = new();

    /// <inheritdoc />
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => !Equals(value, parameter);

    /// <inheritdoc />
    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => BindingOperations.DoNothing;
}
