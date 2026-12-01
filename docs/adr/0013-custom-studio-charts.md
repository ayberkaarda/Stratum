# 0013. Custom-Drawn Charts in Stratum Studio

Status: Accepted
Date: 2026-12-01

## Context

ADR 0011 selected `ScottPlot.Avalonia` for the Studio's time-series charts, subject to a compatibility check with Avalonia 12. Version 5.1.59 declares Avalonia 12 support, so compatibility is not the open question any more; fit is. The Metrics page follows a small, fixed set of chart rules from the design: the series that matters in the accent colour at 2 px and every other series in the tertiary text colour, thresholds as dashed lines in their state colour with a label, stall periods as subtle bands, series labelled at the end of the line instead of in a legend, and latency on a logarithmic axis. Every Studio control takes its colours and fonts from the theme tokens and follows the light or dark variant. `Stratum.Studio` is marked trimmable with the trim analyzer on, and its tests render headless and compare captures against the design. Samples arrive once per second into bounded ring buffers of 3,600 points per series.

## Decision

Draw the Studio charts with a custom Avalonia control (`TimeSeriesChart`, plus a `Sparkline` for small trends), the same approach as the LSM visualizer. The control reads points straight from the metrics ring buffers, decimates them to one minimum/maximum pair per pixel column, resolves brushes, pens and fonts from the theme tokens once per theme, and caches its text layouts until their text changes. Its own range, tick and line code walks the spec with indexed loops and allocates nothing on a redraw without new data, which a headless test asserts; Avalonia's text drawing still allocates roughly 90 bytes per drawn label, so a typical redraw allocates on the order of 1 to 2 KiB, and the redraw test bounds it at 4 KiB. `ScottPlot.Avalonia` is not referenced and its version pin is removed.

## Alternatives considered

- `ScottPlot.Avalonia` 5.1.59: rejected. ScottPlot 5 has no logarithmic axis; it needs log-transformed data and a custom tick generator, so labels and tool tips would show transformed values. End-of-line labels with collision handling and state-coloured dashed thresholds need custom plottables anyway. Its palette and fonts would be a second theme kept in step from code, and it resolves fonts by family name through SkiaSharp, so the bundled Inter and JetBrains Mono resources would not apply. The package is not annotated as trim-safe and would bring a large dependency into the trimmed application for line charts only.
- `LiveCharts2`: rejected for the same theming and trimming reasons, with heavier animation machinery that the one-second sampling does not need.
- Charts as SVG or bitmap images rendered off the UI thread: rejected because they lose theme switching, hit testing and crisp text, and allocate a frame per sample.

## Consequences

Positive: charts follow the design rules exactly, share tokens, fonts and rendering behaviour with the rest of the Studio, render identically on the headless platform for captures, add no package, and keep the trimmed application free of new warnings. Negative: axis tick generation, decimation, label placement and logarithmic scaling are Studio code that must be maintained and tested; features a chart library offers for free, such as zooming, panning and data export, are out of scope unless built.
