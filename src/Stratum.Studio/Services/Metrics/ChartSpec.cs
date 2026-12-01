using System.Globalization;
using Stratum.Studio.Controls;
using Stratum.Studio.Services.Formatting;

namespace Stratum.Studio.Services.Metrics;

/// <summary>
/// Read-only view of a time-ordered sample buffer that a chart draws from. Implementations keep points
/// ascending by time and are read on the UI thread only.
/// </summary>
internal interface IChartSeries
{
    /// <summary>Gets the number of retained points.</summary>
    int Count { get; }

    /// <summary>Gets a number that changes whenever a point is added or the buffer is cleared.</summary>
    long Version { get; }

    /// <summary>Returns the UTC ticks of point <paramref name="index"/> (0 = oldest).</summary>
    long TicksAt(int index);

    /// <summary>Returns the value of point <paramref name="index"/>; NaN marks a sample without an observation.</summary>
    double ValueAt(int index);
}

/// <summary>How values map to the vertical axis.</summary>
internal enum ChartScale
{
    /// <summary>Linear axis with 1-2-2.5-5 steps.</summary>
    Linear,

    /// <summary>Base-10 logarithmic axis with one tick per decade; values at or below zero are not drawn.</summary>
    Logarithmic,
}

/// <summary>Visual weight of a series.</summary>
internal enum ChartEmphasis
{
    /// <summary>The series the chart is about: accent colour (or its state colour), 2 px.</summary>
    Primary,

    /// <summary>Context series: tertiary text colour, 1.5 px.</summary>
    Secondary,
}

/// <summary>How axis ticks and end labels print values.</summary>
internal enum ValueFormat
{
    /// <summary>"4", "35k", "1.92M".</summary>
    Count,

    /// <summary>Per-second rates, printed like counts.</summary>
    Rate,

    /// <summary>"412 MiB".</summary>
    Bytes,

    /// <summary>Durations given in seconds: "41 µs", "2.84 ms", "1 s".</summary>
    Seconds,

    /// <summary>Ratios 0..1 printed as percentages: "93.4%".</summary>
    Ratio,

    /// <summary>Multipliers: "7.4×".</summary>
    Factor,
}

/// <summary>One series of a chart.</summary>
/// <param name="Series">The samples.</param>
/// <param name="Label">Name printed before the latest value at the end of the line, for example <c>writes</c>.</param>
/// <param name="Emphasis">Visual weight.</param>
/// <param name="FillBelow">Whether the area under the line is filled with the subtle variant of its colour.</param>
/// <param name="State">A state colour for the line instead of the accent (for example compaction bytes); used with <see cref="ChartEmphasis.Primary"/>.</param>
/// <param name="Stepped">Whether the line holds each value until the next sample (counts such as L0 files).</param>
internal sealed record ChartLine(
    IChartSeries Series,
    string Label,
    ChartEmphasis Emphasis,
    bool FillBelow = false,
    BadgeKind? State = null,
    bool Stepped = false);

/// <summary>A horizontal reference value drawn dashed in its state colour and labelled on the value axis.</summary>
/// <param name="Value">Axis value.</param>
/// <param name="Label">Axis label, for example <c>8 slow</c>.</param>
/// <param name="State">Colour role; <see cref="BadgeKind.Neutral"/> draws a plain grid line.</param>
internal sealed record ChartThreshold(double Value, string Label, BadgeKind State);

/// <summary>A time span shaded behind the series, for example a write stall.</summary>
/// <param name="Start">Start time.</param>
/// <param name="End">End time; null while the span is still open.</param>
/// <param name="State">Colour role of the shading (its subtle variant).</param>
internal sealed record ChartBand(DateTimeOffset Start, DateTimeOffset? End, BadgeKind State);

/// <summary>Everything a <c>TimeSeriesChart</c> needs besides the time window.</summary>
/// <param name="Lines">Series, drawn in order with primary series last.</param>
/// <param name="Scale">Linear or logarithmic.</param>
/// <param name="Format">Value format of ticks and end labels.</param>
/// <param name="Minimum">Fixed axis minimum, or null to derive it (0 on linear axes).</param>
/// <param name="Maximum">Fixed axis maximum, or null to derive it from the visible data and thresholds.</param>
/// <param name="Thresholds">Reference values.</param>
/// <param name="ShowBands">Whether <c>TimeSeriesChart.Bands</c> are shaded.</param>
internal sealed record ChartSpec(
    IReadOnlyList<ChartLine> Lines,
    ChartScale Scale,
    ValueFormat Format,
    double? Minimum,
    double? Maximum,
    IReadOnlyList<ChartThreshold> Thresholds,
    bool ShowBands);

/// <summary>Value formatting shared by charts, tiles and headlines.</summary>
internal static class ChartValueText
{
    /// <summary>Formats <paramref name="value"/> in <paramref name="format"/>.</summary>
    public static string Format(double value, ValueFormat format)
    {
        if (double.IsNaN(value))
        {
            return "–";
        }

        CultureInfo invariant = CultureInfo.InvariantCulture;
        switch (format)
        {
            case ValueFormat.Bytes:
                return DisplayFormat.Bytes((long)Math.Round(value));
            case ValueFormat.Ratio:
                return (value * 100).ToString("0.#", invariant) + "%";
            case ValueFormat.Factor:
                return value.ToString("0.#", invariant) + "×";
            case ValueFormat.Seconds:
                double magnitude = Math.Abs(value);
                if (magnitude == 0)
                {
                    return "0";
                }

                if (magnitude < 1e-4)
                {
                    return Significant(value * 1e6) + " µs";
                }

                return magnitude < 1 ? Significant(value * 1e3) + " ms" : Significant(value) + " s";
            default:
                double absolute = Math.Abs(value);
                if (absolute < 1000)
                {
                    return value.ToString("0.#", invariant);
                }

                return absolute < 1_000_000
                    ? (value / 1e3).ToString("0.#", invariant) + "k"
                    : (value / 1e6).ToString("0.##", invariant) + "M";
        }
    }

    private static string Significant(double value)
    {
        double magnitude = Math.Abs(value);
        string format = magnitude < 1 ? "0.###" : magnitude < 10 ? "0.##" : magnitude < 100 ? "0.#" : "0";
        return value.ToString(format, CultureInfo.InvariantCulture);
    }
}
