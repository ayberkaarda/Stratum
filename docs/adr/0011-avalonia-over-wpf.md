# 0011. Avalonia for Stratum Studio

Status: Accepted; the chart library choice is superseded by ADR 0013
Date: 2026-11-30

## Context

Stratum Studio must expose the engine on Windows and Linux, use MVVM, support headless view-model testing, and remain usable without blocking the UI thread.

## Decision

Build the desktop Studio with Avalonia 12, compiled bindings enabled by default, Fluent light and dark themes, and `CommunityToolkit.Mvvm`. Use `Microsoft.Extensions.DependencyInjection` for services, `ScottPlot.Avalonia` for time-series charts subject to Phase 1 compatibility verification, and a custom-drawn Avalonia control for the LSM visualizer. Test view models with `Avalonia.Headless.XUnit`; do not depend on visible-window interaction for verification.

## Alternatives considered

- WPF: rejected because the target platforms include Linux and WPF is Windows-only.
- A browser-based interface: rejected because the specified product is a desktop application and the scope contains no network server or web client.
- A chart library for the LSM visualizer: rejected because the specification requires a custom-drawn control for key ranges, levels, and file blocks.

## Consequences

Positive: one desktop UI framework serves Windows and Linux and supports headless testing of UI-facing logic. Negative: Avalonia-specific bindings and controls require framework expertise; chart-library compatibility with Avalonia 12 must be confirmed before package selection.
