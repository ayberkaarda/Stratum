using System.Globalization;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Stratum.Studio.Controls;
using Stratum.Studio.Services.Lsm;
using Stratum.Studio.Services.Metrics;
using Stratum.Studio.ViewModels.Inspection;
using Stratum.Studio.ViewModels.Lsm;

namespace Stratum.Studio.Views.Converters;

/// <summary>Maps timeline spans of the LSM view model to <see cref="JobTimeline"/> bars.</summary>
internal sealed class TimelineBarsConverter : IValueConverter
{
    /// <summary>Gets the shared instance.</summary>
    public static TimelineBarsConverter Instance { get; } = new();

    /// <inheritdoc />
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is IReadOnlyList<TimelineSpanViewModel> spans
            ? spans.Select(static span => new TimelineBar(span.Start, span.End, span.Label, span.Kind switch
            {
                JobSpanKind.Flush => BadgeKind.Flush,
                JobSpanKind.Compaction => BadgeKind.Compaction,
                JobSpanKind.Stopped => BadgeKind.Stopped,
                _ => BadgeKind.Slowdown,
            })).ToArray()
            : null;

    /// <inheritdoc />
    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => BindingOperations.DoNothing;
}

/// <summary>Maps the SSTable layout segments of the inspector view model to <see cref="FileLayoutBar"/> regions.</summary>
internal sealed class LayoutBlocksConverter : IValueConverter
{
    /// <summary>Gets the shared instance.</summary>
    public static LayoutBlocksConverter Instance { get; } = new();

    /// <inheritdoc />
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is IReadOnlyList<FileLayoutSegment> segments
            ? segments.Select(static segment => new LayoutBlock(segment.Offset, segment.Length, segment.Kind switch
            {
                FileLayoutKind.Data => LayoutRole.Data,
                FileLayoutKind.KeyFilter or FileLayoutKind.PrefixFilter => LayoutRole.Filter,
                FileLayoutKind.Properties => LayoutRole.Properties,
                FileLayoutKind.Metaindex => LayoutRole.Metaindex,
                FileLayoutKind.Index => LayoutRole.Index,
                _ => LayoutRole.Footer,
            }, segment.Label, segment.IsSelected)).ToArray()
            : null;

    /// <inheritdoc />
    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => BindingOperations.DoNothing;
}

/// <summary>Maps write-stall intervals to chart bands: slowdown and stopped in their state colours.</summary>
internal sealed class StallBandsConverter : IValueConverter
{
    /// <summary>Gets the shared instance.</summary>
    public static StallBandsConverter Instance { get; } = new();

    /// <inheritdoc />
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is IReadOnlyList<StallInterval> stalls
            ? stalls.Where(static stall => stall.State != StallState.Normal)
                .Select(static stall => new ChartBand(stall.Start, stall.End, stall.State == StallState.Stopped ? BadgeKind.Stopped : BadgeKind.Slowdown))
                .ToArray()
            : null;

    /// <inheritdoc />
    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => BindingOperations.DoNothing;
}

/// <summary>
/// Exposes a list of per-second values (for example the throughput of a running workload) as a chart
/// series whose points are one second apart.
/// </summary>
internal sealed class PerSecondSeriesConverter : IValueConverter
{
    /// <summary>Gets the shared instance.</summary>
    public static PerSecondSeriesConverter Instance { get; } = new();

    /// <inheritdoc />
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is IReadOnlyList<double> values ? new PerSecondSeries(values) : null;

    /// <inheritdoc />
    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => BindingOperations.DoNothing;

    private sealed class PerSecondSeries(IReadOnlyList<double> values) : IChartSeries
    {
        public int Count => values.Count;

        public long Version => values.Count;

        public long TicksAt(int index) => TimeSpan.TicksPerSecond * (index + 1L);

        public double ValueAt(int index) => values[index];
    }
}

/// <summary>
/// Compares a <see cref="TimeSpan"/> with a whole number of minutes given as the converter parameter, so
/// segmented buttons can select a time window; converting back yields that window when checked.
/// </summary>
internal sealed class MinutesMatchConverter : IValueConverter
{
    /// <summary>Gets the shared instance.</summary>
    public static MinutesMatchConverter Instance { get; } = new();

    /// <inheritdoc />
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is TimeSpan window && Minutes(parameter) is { } minutes && window == TimeSpan.FromMinutes(minutes);

    /// <inheritdoc />
    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true && Minutes(parameter) is { } minutes ? TimeSpan.FromMinutes(minutes) : BindingOperations.DoNothing;

    private static int? Minutes(object? parameter) =>
        parameter is string text && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int minutes) ? minutes : null;
}

/// <summary>Formats the write share of a mixed workload from its read percentage: 70 → <c>30% write</c>.</summary>
internal sealed class WritePercentConverter : IValueConverter
{
    /// <summary>Gets the shared instance.</summary>
    public static WritePercentConverter Instance { get; } = new();

    /// <inheritdoc />
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is int read ? (100 - Math.Clamp(read, 0, 100)).ToString(CultureInfo.InvariantCulture) + "% write" : null;

    /// <inheritdoc />
    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => BindingOperations.DoNothing;
}

/// <summary>Maps the selected WAL record row to its ordinal for the block map; null when nothing is selected.</summary>
internal sealed class RecordOrdinalConverter : IValueConverter
{
    /// <summary>Gets the shared instance.</summary>
    public static RecordOrdinalConverter Instance { get; } = new();

    /// <inheritdoc />
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is LogRecordRowViewModel row ? row.Model.Ordinal : null;

    /// <inheritdoc />
    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => BindingOperations.DoNothing;
}
