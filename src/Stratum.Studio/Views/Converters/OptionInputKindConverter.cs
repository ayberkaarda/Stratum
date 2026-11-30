using System.Globalization;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Stratum.Studio.ViewModels.Connection;

namespace Stratum.Studio.Views.Converters;

/// <summary>Returns <see langword="true"/> for option kinds edited as text: integers, sizes, durations and free text.</summary>
internal sealed class OptionInputKindConverter : IValueConverter
{
    /// <summary>Gets the shared instance.</summary>
    public static OptionInputKindConverter Instance { get; } = new();

    /// <inheritdoc />
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is OptionFieldKind.Integer or OptionFieldKind.Bytes or OptionFieldKind.Duration or OptionFieldKind.Text;

    /// <inheritdoc />
    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => BindingOperations.DoNothing;
}
