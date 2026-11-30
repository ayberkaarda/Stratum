using System.Globalization;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Stratum.Studio.Controls;
using Stratum.Studio.ViewModels.Snapshots;

namespace Stratum.Studio.Views.Converters;

/// <summary>Maps the snapshot view model marks to the marks drawn by <see cref="SequenceLine"/>.</summary>
internal sealed class SequenceMarksConverter : IValueConverter
{
    /// <summary>Gets the shared instance.</summary>
    public static SequenceMarksConverter Instance { get; } = new();

    /// <inheritdoc />
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not IEnumerable<SequenceMark> marks)
        {
            return null;
        }

        List<SequenceLineMark> result = [];
        foreach (SequenceMark mark in marks)
        {
            result.Add(new SequenceLineMark(mark.Label, mark.Sequence, mark.IsVisibleSequence));
        }

        return result;
    }

    /// <inheritdoc />
    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => BindingOperations.DoNothing;
}
