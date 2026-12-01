using System.Globalization;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Stratum.Studio.Services.Engine;
using Stratum.Studio.Services.Formatting;
using Stratum.Studio.Services.Lsm;

namespace Stratum.Studio.Controls;

/// <summary>Layout and drawing of <see cref="LsmTreeView"/>.</summary>
internal sealed partial class LsmTreeView
{
    private const double StripHeight = 96;
    private const double StripGap = 12;
    private const double PanelRadius = 6;
    private const double HeaderHeight = 26;
    private const double LabelWidth = 150;
    private const double TrackRightPad = 14;
    private const double EmptyRowHeight = 28;
    private const double BaseRowHeight = 60;
    private const double MinRowHeight = 36;
    private const double OutputLaneHeight = 16;
    private const double OutputLaneGap = 4;
    private const double LaneHeight = 14;
    private const double LaneGap = 2;
    private const double MinLaneHeight = 6;
    private const int MaxNaturalLanes = 10;
    private const double LegendLine = 18;
    private const double LegendRowGap = 6;
    private const double LegendPadY = 9;
    private const double LegendPadX = 12;
    private const double LegendItemGap = 18;
    private const double HitTolerance = 2;
    private const double MinBlockWidth = 2;
    private const double MinLaneBarWidth = 3;
    private const double ThinBlockWidth = 6;
    private const double BlockLabelMinWidth = 50;
    private const double LaneLabelMinWidth = 60;
    private const double HatchHeight = 5;
    private const int MaxStallCells = 24;
    private const int MaxDrawnSlots = 4;
    private const double LaneFontSize = 11;

    private static readonly string[] LegendTexts =
    [
        string.Empty, "Selected", "Compaction input", "Compaction output", "Flush output", "Tombstones above 10%",
    ];

    private readonly RowGeometry[] _rows = new RowGeometry[LsmTreeModel.LevelCount];
    private readonly LegendItem[] _legend = new LegendItem[LegendTexts.Length];
    private bool _layoutValid;
    private Size _layoutSize;
    private LsmTreeModel? _layoutModel;
    private Rect _strip;
    private Rect _panel;
    private double _trackLeft;
    private double _trackWidth;
    private double _legendTop;
    private int _laneOffset;
    private string? _laneText;
    private (int Offset, int Visible, int Total) _laneTextKey;

    /// <summary>Gets the number of block rectangles the last frame filled for files (runs of narrow files count once).</summary>
    internal int LastDrawnBlockCount { get; private set; }

    /// <inheritdoc />
    public override void Render(DrawingContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _lastRenderTimestamp = Clock.GetTimestamp();
        LastDrawnBlockCount = 0;
        if (Model is not { } model || !EnsureLayout(model) || _palette is not { } palette)
        {
            return;
        }

        PruneTransitions();
        LsmModelText text = _text ??= new LsmModelText(model);
        DateTimeOffset now = Clock.GetUtcNow();

        DrawStrip(context, palette, text, model, now);
        DrawLevelsFrame(context, palette, model);
        DrawBands(context, palette, model);
        for (int number = 0; number < LsmTreeModel.LevelCount; number++)
        {
            DrawLevel(context, palette, text, model, number, now);
        }

        DrawTransitions(context, palette, now);
        DrawFocus(context, palette, model);
        DrawLegend(context, palette);

        if (NeedsAnimationFrame)
        {
            ScheduleFrame();
        }
    }

    private static double NaturalHeight(LsmTreeModel? model)
    {
        double height = StripHeight + StripGap + HeaderHeight + (LegendPadY * 2) + (LegendLine * 2) + LegendRowGap;
        if (model is null)
        {
            return height + (EmptyRowHeight * LsmTreeModel.LevelCount);
        }

        for (int number = 0; number < LsmTreeModel.LevelCount; number++)
        {
            height += NaturalRowHeight(model, number);
        }

        return height;
    }

    private static int FlushLanes(LsmTreeModel model)
    {
        int lanes = 0;
        foreach (LsmJob job in model.Jobs)
        {
            lanes += job.Kind == EngineJobKind.Flush ? 1 : 0;
        }

        return Math.Min(lanes, 2);
    }

    private static bool HasOutputLane(LsmTreeModel model, int number)
    {
        if (number == 0)
        {
            return false;
        }

        foreach (LsmJob job in model.Jobs)
        {
            if (job.Kind == EngineJobKind.Compaction && job.TargetLevel == number)
            {
                return true;
            }
        }

        return false;
    }

    private static double NaturalRowHeight(LsmTreeModel model, int number)
    {
        LsmLevel level = model.Levels[number];
        if (number == 0)
        {
            int lanes = level.LaneCount + FlushLanes(model);
            if (lanes == 0)
            {
                return EmptyRowHeight;
            }

            int shown = Math.Min(lanes, MaxNaturalLanes);
            return Math.Max(BaseRowHeight, 18 + (shown * (LaneHeight + LaneGap)) - LaneGap);
        }

        bool output = HasOutputLane(model, number);
        if (level.IsEmpty && !output)
        {
            return EmptyRowHeight;
        }

        return BaseRowHeight + (output ? OutputLaneHeight + OutputLaneGap + 4 : 0);
    }

    private bool IsTrackRow(LsmTreeModel model, int number) =>
        !model.Levels[number].IsEmpty || (number == 0 ? _rows[0].FlushLanes > 0 : _rows[number].OutputTop > 0);

    private bool EnsureLayout(LsmTreeModel model)
    {
        Size size = Bounds.Size;
        if (_palette is null || _palette.Theme != ActualThemeVariant)
        {
            _palette?.ClearText();
            _palette = LsmPalette.Create(this, ActualThemeVariant);
            _layoutValid = false;
        }

        if (_layoutValid && size == _layoutSize && ReferenceEquals(model, _layoutModel))
        {
            return _trackWidth > 0;
        }

        _text ??= new LsmModelText(model);
        _layoutSize = size;
        _layoutModel = model;
        _layoutValid = true;
        double width = size.Width;
        _strip = new Rect(0.5, 0.5, Math.Max(0, width - 1), StripHeight - 1);
        double panelTop = StripHeight + StripGap;
        _panel = new Rect(0.5, panelTop + 0.5, Math.Max(0, width - 1), Math.Max(0, size.Height - panelTop - 1));
        _trackLeft = Math.Round(_panel.Left + LabelWidth) + 1;
        _trackWidth = Math.Max(0, _panel.Right - TrackRightPad - _trackLeft);

        double legendHeight = LayoutLegend(_palette, _text);
        _legendTop = Math.Round(_panel.Bottom - legendHeight);
        double contentTop = _panel.Top + HeaderHeight;
        double available = Math.Max(0, _legendTop - contentTop);

        Span<double> heights = stackalloc double[LsmTreeModel.LevelCount];
        double total = 0;
        double shrinkable = 0;
        for (int number = 0; number < LsmTreeModel.LevelCount; number++)
        {
            heights[number] = NaturalRowHeight(model, number);
            total += heights[number];
            shrinkable += heights[number] > EmptyRowHeight ? heights[number] - MinRowHeight : 0;
        }

        if (total > available && shrinkable > 0)
        {
            double factor = Math.Min(1, (total - available) / shrinkable);
            for (int number = 0; number < LsmTreeModel.LevelCount; number++)
            {
                if (heights[number] > EmptyRowHeight)
                {
                    heights[number] -= (heights[number] - MinRowHeight) * factor;
                }
            }
        }

        int flushLanes = FlushLanes(model);
        double top = contentTop;
        for (int number = 0; number < LsmTreeModel.LevelCount; number++)
        {
            double height = Math.Round(heights[number]);
            bool output = HasOutputLane(model, number);
            RowGeometry row = new() { Top = top, Height = height };
            double pad = height >= 50 ? 10 : 5;
            if (number == 0)
            {
                int lanes = model.Levels[0].LaneCount + flushLanes;
                row.FlushLanes = flushLanes;
                row.BlocksTop = top + (pad - 1);
                row.BlocksHeight = Math.Max(0, height - ((pad - 1) * 2));
                row.LaneHeight = lanes == 0 ? 0 : Math.Clamp(((row.BlocksHeight + LaneGap) / lanes) - LaneGap, MinLaneHeight, LaneHeight);

                // Lanes that do not fit scroll: the row shows a window of them (wheel, or selection, moves it).
                int capacity = lanes == 0 ? 0 : Math.Max(1, (int)Math.Floor((row.BlocksHeight + LaneGap + 0.5) / (row.LaneHeight + LaneGap)) - flushLanes);
                row.VisibleLanes = Math.Min(model.Levels[0].LaneCount, capacity);
                _laneOffset = Math.Clamp(_laneOffset, 0, Math.Max(0, model.Levels[0].LaneCount - row.VisibleLanes));

                // A resize or a model update (newer files push older lanes down) keeps the selected lane in view.
                if (SelectedFileNumber is { } selected && model.TryGetFile(selected, out LsmFile? file) && file.Level == 0)
                {
                    _laneOffset = WindowFor(file.Lane, _laneOffset, row.VisibleLanes);
                }
            }
            else
            {
                double reserved = output ? OutputLaneHeight + OutputLaneGap : 0;
                row.BlocksTop = top + pad;
                row.BlocksHeight = Math.Max(4, height - (pad * 2) - reserved);
                row.OutputTop = output ? row.BlocksTop + row.BlocksHeight + OutputLaneGap : 0;
            }

            _rows[number] = row;
            top += height;
        }

        return _trackWidth > 0;
    }

    private double LayoutLegend(LsmPalette palette, LsmModelText text)
    {
        double left = _panel.Left + LegendPadX;
        double right = _panel.Right - LegendPadX;
        double x = left;
        int line = 0;
        for (int index = 0; index < _legend.Length; index++)
        {
            string label = index == 0 ? text.LegendFile : LegendTexts[index];
            double width = 18 + 6 + palette.Text(label, LsmTextRole.Caption).Width;
            if (x > left && x + width > right)
            {
                line++;
                x = left;
            }

            _legend[index] = new LegendItem(x, line, label);
            x += width + LegendItemGap;
        }

        return (LegendPadY * 2) + ((line + 1) * LegendLine) + (line * LegendRowGap);
    }

    /// <summary>Returns the horizontal pixel of key axis <paramref name="position"/> in the current layout.</summary>
    internal double X(double position) => Math.Round(_trackLeft + (position * _trackWidth));

    private Rect FileRect(int level, int lane, double start, double end, double minWidth)
    {
        ref readonly RowGeometry row = ref _rows[level];
        double x0 = X(start);
        double x1 = X(end);
        double width = Math.Max(minWidth, x1 - x0);
        if (x0 + width > _trackLeft + _trackWidth + 1)
        {
            x0 = Math.Max(_trackLeft, _trackLeft + _trackWidth - width);
        }

        if (level == 0)
        {
            int shown = lane - _laneOffset;
            if (shown < 0 || shown >= row.VisibleLanes)
            {
                return default;
            }

            double top = row.BlocksTop + ((row.FlushLanes + shown) * (row.LaneHeight + LaneGap));

            return new Rect(x0, Math.Round(top), width, Math.Max(1, Math.Round(row.LaneHeight)));
        }

        return new Rect(x0, row.BlocksTop, width, row.BlocksHeight);
    }

    private LsmFile? HitLevelZero(LsmLevel level, in RowGeometry row, Point point)
    {
        if (row.LaneHeight <= 0)
        {
            return null;
        }

        int shown = (int)Math.Floor((point.Y - row.BlocksTop) / (row.LaneHeight + LaneGap)) - row.FlushLanes;
        int lane = shown + _laneOffset;
        if (shown < 0 || shown >= row.VisibleLanes || lane >= level.Files.Length)
        {
            return null;
        }

        LsmFile file = level.Files[lane];
        Rect rect = FileRect(0, file.Lane, file.KeyStart, file.KeyEnd, MinLaneBarWidth);
        return rect.Inflate(new Thickness(HitTolerance, 0)).Contains(point) ? file : null;
    }

    /// <summary>Returns "L0 lanes 13–24 of 100" for the current lane window, rebuilt only when the window moves.</summary>
    private string LaneWindowText(int total, int visible)
    {
        if (_laneText is null || _laneTextKey != (_laneOffset, visible, total))
        {
            _laneTextKey = (_laneOffset, visible, total);
            _laneText = string.Create(CultureInfo.InvariantCulture, $"lanes {_laneOffset + 1}–{_laneOffset + visible} of {total}");
        }

        return _laneText;
    }

    /// <summary>Moves the level 0 lane window so <paramref name="file"/> is shown; returns whether it moved.</summary>
    private bool RevealLane(LsmFile file)
    {
        // Before attachment the layout reveals the selection itself once theme resources are reachable.
        if (file.Level != 0 || VisualRoot is null || Model is not { } model || !EnsureLayout(model))
        {
            return false;
        }

        int offset = WindowFor(file.Lane, _laneOffset, _rows[0].VisibleLanes);
        if (offset == _laneOffset)
        {
            return false;
        }

        _laneOffset = offset;
        InvalidateVisual();
        return true;
    }

    /// <summary>Returns the window offset closest to <paramref name="offset"/> that shows <paramref name="lane"/>.</summary>
    private static int WindowFor(int lane, int offset, int visible) =>
        lane < offset ? lane : lane >= offset + visible ? Math.Max(0, lane - visible + 1) : offset;

    /// <summary>Scrolls the level 0 lane window by <paramref name="lanes"/>; returns whether it moved.</summary>
    private bool ScrollLanes(int lanes)
    {
        if (VisualRoot is null || Model is not { } model || !EnsureLayout(model))
        {
            return false;
        }

        int maximum = Math.Max(0, model.Levels[0].Files.Length - _rows[0].VisibleLanes);
        int offset = Math.Clamp(_laneOffset + lanes, 0, maximum);
        if (offset == _laneOffset)
        {
            return false;
        }

        _laneOffset = offset;
        InvalidateVisual();
        return true;
    }

    private LsmFile? HitLevel(LsmLevel level, in RowGeometry row, Point point)
    {
        if (level.IsEmpty || point.Y < row.BlocksTop || point.Y >= row.BlocksTop + row.BlocksHeight)
        {
            return null;
        }

        double position = (point.X - _trackLeft) / _trackWidth;
        int low = 0;
        int high = level.Files.Length - 1;
        while (low < high)
        {
            int middle = (low + high + 1) >>> 1;
            if (level.Files[middle].KeyStart <= position)
            {
                low = middle;
            }
            else
            {
                high = middle - 1;
            }
        }

        // Narrow neighbours overlap once widened to the minimum width: the nearest edge wins, then the nearest centre.
        LsmFile? best = null;
        double bestScore = double.MaxValue;
        for (int index = Math.Max(0, low - 2); index <= Math.Min(level.Files.Length - 1, low + 2); index++)
        {
            LsmFile file = level.Files[index];
            Rect rect = FileRect(file.Level, 0, file.KeyStart, file.KeyEnd, MinBlockWidth);
            double distance = point.X < rect.Left ? rect.Left - point.X : point.X > rect.Right ? point.X - rect.Right : 0;
            double center = Math.Abs(((X(file.KeyStart) + X(file.KeyEnd)) / 2) - point.X);
            double score = (distance * 1000) + center;
            if (distance <= HitTolerance && score < bestScore)
            {
                best = file;
                bestScore = score;
            }
        }

        return best;
    }

    private void DrawStrip(DrawingContext context, LsmPalette palette, LsmModelText text, LsmTreeModel model, DateTimeOffset now)
    {
        context.DrawRectangle(palette.Panel, palette.SubtleLine, _strip, PanelRadius, PanelRadius);
        double total = _strip.Width;
        double first = Math.Round(_strip.Left + (total * 1.1 / 3.6));
        double second = Math.Round(first + (total * 1.5 / 3.6));
        context.DrawLine(palette.SubtleLine, new Point(first + 0.5, _strip.Top), new Point(first + 0.5, _strip.Bottom));
        context.DrawLine(palette.SubtleLine, new Point(second + 0.5, _strip.Top), new Point(second + 0.5, _strip.Bottom));

        LsmMemory memory = model.Memory;
        double padX = 14;
        double titleY = _strip.Top + 11.5;

        // Active MemTable.
        Rect active = new(_strip.Left + padX, titleY, first - _strip.Left - (padX * 2), StripHeight - 24);
        TitleWithNote(context, palette, "Active MemTable", text.ActiveWal, LsmTextRole.MonoNote, active.Left, titleY, active.Width);
        Rect bar = new(active.Left, titleY + 24, active.Width, 10);
        context.FillRectangle(palette.Sunken, bar, 2);
        context.FillRectangle(palette.TextSecondary, bar.WithWidth(Math.Round(bar.Width * memory.ActiveRatio)), 2);
        DrawClipped(context, palette.Text(text.ActiveValue, LsmTextRole.MonoValue), new Point(active.Left, bar.Bottom + 6), active.Width);

        // Immutable queue.
        double queueLeft = first + 1 + padX;
        double queueWidth = second - first - 1 - (padX * 2);
        TitleWithNote(context, palette, "Immutable queue", text.Slots, LsmTextRole.Caption, queueLeft, titleY, queueWidth);
        DrawSlots(context, palette, text, model, new Rect(queueLeft, titleY + 24, queueWidth, 42), now);

        // Write stall.
        double stallLeft = second + 1 + padX;
        double stallWidth = _strip.Right - stallLeft - padX;
        DrawClipped(context, palette.Text("Write stall", LsmTextRole.Title), new Point(stallLeft, titleY), stallWidth);
        DrawBadge(context, palette, text.StallBadge, memory.Stall, _strip.Right - padX, titleY - 1);
        DrawStallCells(context, palette, memory, new Rect(stallLeft, titleY + 24, stallWidth, 10));
        double captionY = titleY + 42;
        TextLayout count = palette.Text(text.StallCount, LsmTextRole.StallCount);
        TextLayout slowdown = palette.Text(text.StallSlowdown, LsmTextRole.StallSlowdown);
        TextLayout stop = palette.Text(text.StallStop, LsmTextRole.StallStop);
        count.Draw(context, new Point(stallLeft, captionY));
        if (count.Width + slowdown.Width + stop.Width + 16 <= stallWidth)
        {
            slowdown.Draw(context, new Point(Math.Round(stallLeft + ((stallWidth - slowdown.Width) / 2)), captionY));
        }

        if (count.Width + stop.Width + 8 <= stallWidth)
        {
            stop.Draw(context, new Point(stallLeft + stallWidth - stop.Width, captionY));
        }
    }

    private static void TitleWithNote(
        DrawingContext context, LsmPalette palette, string title, string note, LsmTextRole noteRole, double x, double y, double width)
    {
        TextLayout heading = palette.Text(title, LsmTextRole.Title);
        heading.Draw(context, new Point(x, y));
        TextLayout detail = palette.Text(note, noteRole);
        double noteX = x + heading.Width + 8;
        if (noteX + detail.Width <= x + width)
        {
            detail.Draw(context, new Point(noteX, y + heading.Baseline - detail.Baseline));
        }
    }

    private void DrawSlots(DrawingContext context, LsmPalette palette, LsmModelText text, LsmTreeModel model, Rect area, DateTimeOffset now)
    {
        LsmMemory memory = model.Memory;
        int occupied = Math.Min(memory.Immutables.Length, MaxDrawnSlots);
        int slots = Math.Min(Math.Max(memory.MaxImmutableCount, occupied), MaxDrawnSlots);
        if (slots == 0)
        {
            return;
        }

        int free = slots - occupied;
        double units = (occupied * 2) + free;
        double unit = (area.Width - ((slots - 1) * 6)) / units;
        double x = area.Left;
        for (int index = 0; index < slots; index++)
        {
            bool used = index < occupied;
            double width = Math.Round(unit * (used ? 2 : 1));
            Rect slot = new(Math.Round(x) + 0.5, area.Top + 0.5, Math.Max(0, width - 1), area.Height - 1);
            if (used)
            {
                LsmImmutableMemTable table = memory.Immutables[index];
                bool flushing = table.FlushJobId is not null;
                context.DrawRectangle(flushing ? palette.FlushSubtle : palette.Raised, flushing ? palette.FlushLine : palette.StrongLine, slot, 4, 4);
                using (context.PushClip(slot.Deflate(1)))
                {
                    palette.Text(text.SlotNames[index], flushing ? LsmTextRole.MonoFlush : LsmTextRole.MonoStrong)
                        .Draw(context, new Point(slot.Left + 8, slot.Top + 4));
                    palette.Text(text.SlotDetails[index], LsmTextRole.SlotDetail).Draw(context, new Point(slot.Left + 8, slot.Top + 21));
                    if (flushing && model.TryGetJob(table.FlushJobId!.Value, out LsmJob? job) && Progress(job, now) is { } progress)
                    {
                        context.FillRectangle(palette.Flush, new Rect(slot.Left, slot.Bottom - 3, Math.Round(slot.Width * progress), 3));
                    }
                }
            }
            else
            {
                context.DrawRectangle(null, palette.StrongDash, slot, 4, 4);
                TextLayout label = palette.Text("free", LsmTextRole.Caption);
                label.Draw(context, new Point(Math.Round(slot.Center.X - (label.Width / 2)), Math.Round(slot.Center.Y - (label.Height / 2))));
            }

            x += width + 6;
        }
    }

    private double? Progress(LsmJob job, DateTimeOffset now) => IsAnimated ? job.EstimatedProgress(now) : null;

    private static void DrawBadge(DrawingContext context, LsmPalette palette, string label, StallState state, double right, double top)
    {
        (IImmutableBrush background, IImmutableBrush mark, LsmTextRole role) = state switch
        {
            StallState.Slowdown => (palette.SlowdownSubtle, palette.Slowdown, LsmTextRole.BadgeSlowdown),
            StallState.Stopped => (palette.StoppedSubtle, palette.Stopped, LsmTextRole.BadgeStopped),
            _ => (palette.Sunken, palette.TextSecondary, LsmTextRole.BadgeNeutral),
        };
        TextLayout text = palette.Text(label, role);
        double width = 7 + 6 + 6 + text.Width + 7;
        Rect badge = new(Math.Round(right - width), Math.Round(top), Math.Round(width), 20);
        context.FillRectangle(background, badge, 3);
        context.FillRectangle(mark, new Rect(badge.Left + 7, badge.Top + 7, 6, 6), 1);
        text.Draw(context, new Point(badge.Left + 19, badge.Top + ((20 - text.Height) / 2)));
    }

    private static void DrawStallCells(DrawingContext context, LsmPalette palette, LsmMemory memory, Rect area)
    {
        int stop = Math.Max(1, memory.L0StopTrigger);
        int cells = Math.Min(stop, MaxStallCells);
        double cellWidth = (area.Width - ((cells - 1) * 2)) / cells;
        for (int index = 0; index < cells; index++)
        {
            double value = (index + 1) * (stop / (double)cells);
            bool filled = memory.L0FileCount >= value - 1e-9;
            double left = Math.Round(area.Left + (index * (cellWidth + 2)));
            double right = Math.Round(area.Left + (index * (cellWidth + 2)) + cellWidth);
            Rect cell = new(left, area.Top, Math.Max(1, right - left), area.Height);
            if (value >= stop)
            {
                context.FillRectangle(filled ? palette.Stopped : palette.StoppedSubtle, cell, 1);
                context.DrawRectangle(null, palette.StoppedLine, cell.Deflate(0.5), 1, 1);
            }
            else if (value >= memory.L0SlowdownTrigger)
            {
                context.FillRectangle(filled ? palette.Slowdown : palette.SlowdownSubtle, cell, 1);
                context.DrawRectangle(null, palette.SlowdownLine, cell.Deflate(0.5), 1, 1);
            }
            else
            {
                context.FillRectangle(filled ? palette.TextSecondary : palette.Sunken, cell, 1);
            }
        }
    }

    private void DrawLevelsFrame(DrawingContext context, LsmPalette palette, LsmTreeModel model)
    {
        context.DrawRectangle(palette.Panel, palette.SubtleLine, _panel, PanelRadius, PanelRadius);
        double divider = _trackLeft - 0.5;
        palette.Text("Level", LsmTextRole.Caption).Draw(context, new Point(_panel.Left + 12, _panel.Top + 5));
        context.DrawLine(palette.SubtleLine, new Point(divider, _panel.Top), new Point(divider, _legendTop));

        // Key axis: a short tick and the shortened boundary key, skipping labels that would collide.
        double lastRight = double.NegativeInfinity;
        foreach (LsmAxisTick tick in model.Axis)
        {
            double x = X(tick.Position) + 0.5;
            TextLayout label = palette.Text(tick.Label, LsmTextRole.Axis);
            if (x < lastRight + 6 || x + 4 + label.Width > _trackLeft + _trackWidth + TrackRightPad)
            {
                continue;
            }

            context.DrawLine(palette.StrongLine, new Point(x, _panel.Top + 6), new Point(x, _panel.Top + 20));
            label.Draw(context, new Point(x + 4, _panel.Top + 6));
            lastRight = x + 4 + label.Width;
        }

        for (int number = 0; number < LsmTreeModel.LevelCount; number++)
        {
            double y = _rows[number].Top + 0.5;
            context.DrawLine(palette.SubtleLine, new Point(_panel.Left, y), new Point(_panel.Right, y));
        }

        context.DrawLine(palette.SubtleLine, new Point(_panel.Left, _legendTop + 0.5), new Point(_panel.Right, _legendTop + 0.5));
    }

    private void DrawBands(DrawingContext context, LsmPalette palette, LsmTreeModel model)
    {
        foreach (LsmJob job in model.Jobs)
        {
            if (job.Kind != EngineJobKind.Compaction || job.SourceLevel is not { } source)
            {
                continue;
            }

            ref readonly RowGeometry from = ref _rows[Math.Min(source, job.TargetLevel)];
            ref readonly RowGeometry to = ref _rows[Math.Max(source, job.TargetLevel)];
            double left = X(job.KeyStart);
            double right = Math.Max(left + MinBlockWidth, X(job.KeyEnd));
            using (context.PushOpacity(0.75))
            {
                context.FillRectangle(palette.CompactionSubtle, new Rect(left, from.Top + 1, right - left, to.Top + to.Height - from.Top - 1));
            }
        }

        // Dashed key-axis guides behind the overlapping level 0 files.
        ref readonly RowGeometry zero = ref _rows[0];
        if (IsTrackRow(model, 0))
        {
            foreach (LsmAxisTick tick in model.Axis)
            {
                double x = X(tick.Position) + 0.5;
                context.DrawLine(palette.GridDash, new Point(x, zero.BlocksTop), new Point(x, zero.BlocksTop + zero.BlocksHeight));
            }
        }
    }

    private void DrawLevel(DrawingContext context, LsmPalette palette, LsmModelText text, LsmTreeModel model, int number, DateTimeOffset now)
    {
        ref readonly RowGeometry row = ref _rows[number];
        LsmLevel level = model.Levels[number];
        bool track = IsTrackRow(model, number);
        double labelLeft = _panel.Left + 12;
        double labelWidth = LabelWidth - 20;
        if (!track)
        {
            TextLayout empty = palette.Text(level.Name, LsmTextRole.LevelNameEmpty);
            empty.Draw(context, new Point(labelLeft, row.Top + 5));
            TextLayout files = palette.Text(text.FilesText[number], LsmTextRole.Caption);
            files.Draw(context, new Point(labelLeft + empty.Width + 8, row.Top + 5 + empty.Baseline - files.Baseline));
            TextLayout note = palette.Text(text.EmptyText[number], LsmTextRole.Axis);
            DrawClipped(context, note, new Point(_trackLeft + 8, Math.Round(row.Top + ((row.Height - note.Height) / 2))), _trackWidth - 8);
            return;
        }

        using (context.PushClip(new Rect(_panel.Left, row.Top + 1, LabelWidth, row.Height - 1)))
        {
            TextLayout name = palette.Text(level.Name, LsmTextRole.LevelName);
            double y = row.Top + 8;
            name.Draw(context, new Point(labelLeft, y));
            TextLayout files = palette.Text(text.FilesText[number], LsmTextRole.Caption);
            DrawClipped(context, files, new Point(labelLeft + name.Width + 8, y + name.Baseline - files.Baseline), labelWidth - name.Width - 8);
            y += name.Height + 1;
            if (y + 14 <= row.Top + row.Height)
            {
                palette.Text(text.BytesText[number], LsmTextRole.LevelValue).Draw(context, new Point(labelLeft, y));
                y += 16;
            }

            if (y + 14 <= row.Top + row.Height)
            {
                LsmTextRole scoreRole = level.IsCompactionSource ? LsmTextRole.LevelScorePicked
                    : level.Score >= 1 ? LsmTextRole.LevelScoreHigh : LsmTextRole.LevelValue;
                palette.Text(text.ScoreText[number], scoreRole).Draw(context, new Point(labelLeft, y));
                y += 16;
            }

            if (number == 0 && row.VisibleLanes < level.Files.Length && y + 14 <= row.Top + row.Height)
            {
                palette.Text(LaneWindowText(level.Files.Length, row.VisibleLanes), LsmTextRole.Axis).Draw(context, new Point(labelLeft, y));
            }
        }

        using (context.PushClip(new Rect(_trackLeft, row.Top + 1, _trackWidth + TrackRightPad, row.Height - 1)))
        {
            if (number == 0)
            {
                DrawFlushLanes(context, palette, text, model, now);
                DrawLevelZero(context, palette, text, level);
            }
            else
            {
                DrawBlocks(context, palette, model, level, row);
                if (row.OutputTop > 0)
                {
                    DrawOutputs(context, palette, text, model, number, row, now);
                }
            }
        }
    }

    private void DrawFlushLanes(DrawingContext context, LsmPalette palette, LsmModelText text, LsmTreeModel model, DateTimeOffset now)
    {
        ref readonly RowGeometry row = ref _rows[0];
        int lane = 0;
        foreach (LsmJob job in model.Jobs)
        {
            if (job.Kind != EngineJobKind.Flush || lane >= row.FlushLanes)
            {
                continue;
            }

            double top = Math.Round(row.BlocksTop + (lane * (row.LaneHeight + LaneGap)));
            Rect lanes = new(X(job.KeyStart) + 0.5, top + 0.5, Math.Max(MinLaneBarWidth, X(job.KeyEnd) - X(job.KeyStart)) - 1,
                Math.Max(1, Math.Round(row.LaneHeight)) - 1);
            if (Progress(job, now) is { } progress)
            {
                double swept = Math.Round(lanes.Width * progress);
                context.FillRectangle(palette.FlushSubtle, lanes.WithWidth(swept));
                context.DrawLine(palette.FlushLead, new Point(lanes.Left + swept, lanes.Top), new Point(lanes.Left + swept, lanes.Bottom));
            }

            context.DrawRectangle(null, palette.FlushDash, lanes, 2, 2);
            if (row.LaneHeight >= 11)
            {
                TextLayout label = palette.Text(text.JobLabels[job.JobId], LsmTextRole.FlushLabel);
                DrawClipped(context, label, new Point(lanes.Left + 6, CapCentered(label, lanes.Top, lanes.Height, LaneFontSize)), lanes.Width - 8);
            }

            lane++;
        }
    }

    private void DrawLevelZero(DrawingContext context, LsmPalette palette, LsmModelText text, LsmLevel level)
    {
        ulong? selected = SelectedFileNumber;
        foreach (LsmFile file in level.Files)
        {
            Rect rect = FileRect(0, file.Lane, file.KeyStart, file.KeyEnd, MinLaneBarWidth);
            if (rect.Width <= 0)
            {
                continue;
            }

            bool input = file.IsCompactionInput;
            bool isSelected = selected == file.Number;
            context.FillRectangle(input ? palette.CompactionSubtle : palette.File, rect, 2);
            if (isSelected)
            {
                context.FillRectangle(palette.AccentSubtle, rect, 2);
            }

            context.DrawRectangle(null, input ? palette.CompactionLine : palette.Edge, rect.Deflate(0.5), 2, 2);
            LastDrawnBlockCount++;
            double labelEnd = rect.Left;
            if (rect.Height >= 11 && rect.Width >= LaneLabelMinWidth)
            {
                TextLayout label = palette.Text(text.LaneLabels[file.Number], LsmTextRole.Block);
                DrawClipped(context, label, new Point(rect.Left + 6, CapCentered(label, rect.Top, rect.Height, LaneFontSize)), rect.Width - 8);
                labelEnd = Math.Min(rect.Right, rect.Left + 6 + label.Width + 6);
            }

            // The hatch takes the bar beside its label (which names the tombstone share), never the text.
            if (file.HasManyTombstones && rect.Right - labelEnd > 4)
            {
                DrawHatch(context, palette, new Rect(labelEnd, rect.Top, rect.Right - labelEnd, rect.Height), rect.Height);
            }

        }
    }

    private void DrawBlocks(DrawingContext context, LsmPalette palette, LsmTreeModel model, LsmLevel level, in RowGeometry row)
    {
        if (level.IsEmpty)
        {
            return;
        }

        ulong? selected = SelectedFileNumber;
        ulong? hovered = _hovered?.Number;
        long target = model.Shape.TargetFileBytes;
        bool thin = _trackWidth / level.Files.Length < ThinBlockWidth;
        double top = row.BlocksTop;
        double height = row.BlocksHeight;

        // Narrow files accumulate into one run per couple of pixels; inputs and the selection are drawn on their own.
        double runLeft = 0;
        double runRight = 0;
        double runFill = 0;
        int runCount = 0;
        int parity = 0;
        foreach (LsmFile file in level.Files)
        {
            double x0 = X(file.KeyStart);
            double x1 = X(file.KeyEnd);
            bool special = file.IsCompactionInput || file.Number == selected || file.Number == hovered;
            if (!special && x1 - x0 < MinBlockWidth)
            {
                if (runCount > 0 && x0 > runRight + 0.5)
                {
                    FlushRun(context, palette, thin, ref parity, runLeft, runRight, runFill / runCount, top, height);
                    runCount = 0;
                }

                if (runCount == 0)
                {
                    runLeft = x0;
                    runRight = x1;
                    runFill = 0;
                }

                runRight = Math.Max(runRight, x1);
                runFill += file.FillRatio(target);
                runCount++;
                if (runRight - runLeft >= MinBlockWidth)
                {
                    FlushRun(context, palette, thin, ref parity, runLeft, runRight, runFill / runCount, top, height);
                    runCount = 0;
                }

                continue;
            }

            if (runCount > 0)
            {
                FlushRun(context, palette, thin, ref parity, runLeft, runRight, runFill / runCount, top, height);
                runCount = 0;
            }

            double width = Math.Max(special ? MinLaneBarWidth : MinBlockWidth, x1 - x0 - (thin ? 0 : 1));
            Rect rect = new(x0, top, width, height);
            DrawBlock(context, palette, file, rect, file.FillRatio(target), thin, parity++, file.Number == selected);
        }

        if (runCount > 0)
        {
            FlushRun(context, palette, thin, ref parity, runLeft, runRight, runFill / runCount, top, height);
        }
    }

    private void FlushRun(
        DrawingContext context, LsmPalette palette, bool thin, ref int parity, double left, double right, double fill, double top, double height)
    {
        Rect rect = new(left, top, Math.Max(1, right - left), height);
        bool alternate = thin && (parity++ & 1) == 1;
        context.FillRectangle(alternate ? palette.Sunken : palette.File, rect);
        double gauge = Math.Round(height * fill);
        context.FillRectangle(alternate ? palette.FileEdge : palette.FileFill, new Rect(rect.Left, rect.Bottom - gauge, rect.Width, gauge));
        LastDrawnBlockCount++;
    }

    private void DrawBlock(DrawingContext context, LsmPalette palette, LsmFile file, Rect rect, double fill, bool thin, int parity, bool selected)
    {
        bool input = file.IsCompactionInput;
        bool alternate = thin && !input && !selected && (parity & 1) == 1;
        IImmutableBrush body = input ? palette.CompactionSubtle : alternate ? palette.Sunken : palette.File;
        IImmutableBrush gauge = selected ? palette.Accent : input ? palette.Compaction : alternate ? palette.FileEdge : palette.FileFill;
        context.FillRectangle(body, rect);
        double gaugeHeight = Math.Round(rect.Height * fill);
        context.FillRectangle(gauge, new Rect(rect.Left, rect.Bottom - gaugeHeight, rect.Width, gaugeHeight));
        if (!thin || input)
        {
            context.DrawRectangle(null, input ? palette.CompactionLine : palette.Edge, rect.Deflate(0.5));
        }

        if (file.HasManyTombstones)
        {
            DrawHatch(context, palette, rect);
        }

        LastDrawnBlockCount++;
        if (rect.Width >= BlockLabelMinWidth && rect.Height >= 18)
        {
            double labelTop = rect.Top + (file.HasManyTombstones ? HatchHeight + 1 : 1);
            bool onGauge = rect.Bottom - gaugeHeight < labelTop + 12;
            LsmTextRole role = !onGauge ? LsmTextRole.Block : selected || input ? LsmTextRole.BlockOnState : LsmTextRole.BlockOnFill;
            DrawClipped(context, palette.Text(file.DisplayName, role), new Point(rect.Left + 5, labelTop), rect.Width - 6);
        }
    }

    private static void DrawHatch(DrawingContext context, LsmPalette palette, Rect rect, double height = HatchHeight)
    {
        Rect strip = new(rect.Left + 1, rect.Top + 1, Math.Max(0, rect.Width - 2), Math.Min(height, rect.Height) - 2);
        if (strip.Width <= 0 || strip.Height <= 0)
        {
            return;
        }

        using (context.PushClip(strip))
        {
            for (double x = strip.Left - strip.Height; x < strip.Right; x += 4)
            {
                context.DrawLine(palette.Hatch, new Point(x, strip.Bottom), new Point(x + strip.Height, strip.Top));
            }
        }
    }

    private void DrawOutputs(
        DrawingContext context, LsmPalette palette, LsmModelText text, LsmTreeModel model, int number, in RowGeometry row, DateTimeOffset now)
    {
        foreach (LsmJob job in model.Jobs)
        {
            if (job.Kind != EngineJobKind.Compaction || job.TargetLevel != number)
            {
                continue;
            }

            double left = X(job.KeyStart);
            double right = Math.Max(left + MinLaneBarWidth, X(job.KeyEnd));
            Rect lane = new(left + 0.5, row.OutputTop + 0.5, right - left - 1, OutputLaneHeight - 1);
            if (Progress(job, now) is { } progress)
            {
                double swept = Math.Round(lane.Width * progress);
                context.FillRectangle(palette.Compaction, lane.WithWidth(swept), 2);
            }

            context.DrawRectangle(null, palette.CompactionDash, lane, 2, 2);
            TextLayout label = palette.Text(text.JobLabels[job.JobId], LsmTextRole.CompactionLabel);
            double labelY = CapCentered(label, lane.Top, lane.Height, LaneFontSize);
            double limit = _trackLeft + _trackWidth + TrackRightPad;
            if (lane.Right + 8 + label.Width <= limit)
            {
                label.Draw(context, new Point(lane.Right + 8, labelY));
            }
            else if (lane.Left - 8 - label.Width >= _trackLeft)
            {
                label.Draw(context, new Point(lane.Left - 8 - label.Width, labelY));
            }
            else
            {
                DrawClipped(context, label, new Point(lane.Left + 6, labelY), lane.Width - 8);
            }
        }
    }

    private void DrawTransitions(DrawingContext context, LsmPalette palette, DateTimeOffset now)
    {
        Rect clip = new(_trackLeft, _panel.Top + HeaderHeight, _trackWidth + TrackRightPad, Math.Max(0, _legendTop - _panel.Top - HeaderHeight));
        using (context.PushClip(clip))
        {
            foreach (LsmTransition transition in _transitions)
            {
                Rect rect = FileRect(transition.Level, transition.Lane, transition.KeyStart, transition.KeyEnd,
                    transition.Level == 0 ? MinLaneBarWidth : MinBlockWidth);
                if (rect.Width <= 0)
                {
                    continue;
                }

                double t = ProgressOf(transition, now);
                double eased = 1 - ((1 - t) * (1 - t));
                bool flush = transition.Cause == EngineJobKind.Flush;
                using (context.PushOpacity(1 - eased))
                {
                    if (transition.Kind == LsmTransitionKind.Appear)
                    {
                        context.FillRectangle(flush ? palette.FlushSubtle : palette.CompactionSubtle, rect);
                        context.DrawRectangle(null, flush ? palette.FlushAppear : palette.CompactionAppear, rect.Deflate(1));
                    }
                    else
                    {
                        context.FillRectangle(palette.CompactionSubtle, rect);
                        context.DrawRectangle(null, palette.CompactionDash, rect.Deflate(0.5));
                    }
                }
            }
        }
    }

    private void DrawFocus(DrawingContext context, LsmPalette palette, LsmTreeModel model)
    {
        if (_hovered is { } hovered && hovered.Number != SelectedFileNumber && model.Contains(hovered.Number))
        {
            Rect rect = FileRect(hovered.Level, hovered.Lane, hovered.KeyStart, hovered.KeyEnd, hovered.Level == 0 ? MinLaneBarWidth : MinBlockWidth);
            if (rect.Width > 0)
            {
                context.DrawRectangle(null, palette.Hover, rect.Deflate(0.5), hovered.Level == 0 ? 2 : 0, hovered.Level == 0 ? 2 : 0);
            }
        }

        if (SelectedFileNumber is { } number && model.TryGetFile(number, out LsmFile? selected))
        {
            Rect rect = FileRect(selected.Level, selected.Lane, selected.KeyStart, selected.KeyEnd, MinLaneBarWidth);
            if (rect.Width > 0)
            {
                context.DrawRectangle(null, palette.Selected, rect.Deflate(1), selected.Level == 0 ? 2 : 0, selected.Level == 0 ? 2 : 0);
            }
        }
    }

    private void DrawLegend(DrawingContext context, LsmPalette palette)
    {
        double top = _legendTop + LegendPadY;
        for (int index = 0; index < _legend.Length; index++)
        {
            LegendItem item = _legend[index];
            double y = top + (item.Line * (LegendLine + LegendRowGap));
            Rect swatch = new(item.Left, y + 3, 18, 12);
            switch (index)
            {
                case 0:
                    context.FillRectangle(palette.File, swatch);
                    context.FillRectangle(palette.FileFill, new Rect(swatch.Left, swatch.Bottom - 8, swatch.Width, 8));
                    context.DrawRectangle(null, palette.Edge, swatch.Deflate(0.5));
                    break;
                case 1:
                    context.DrawRectangle(null, palette.Selected, swatch.Deflate(1));
                    break;
                case 2:
                    context.FillRectangle(palette.CompactionSubtle, swatch);
                    context.DrawRectangle(null, palette.CompactionLine, swatch.Deflate(0.5));
                    break;
                case 3:
                    context.FillRectangle(palette.Compaction, swatch);
                    break;
                case 4:
                    context.FillRectangle(palette.FlushSubtle, swatch);
                    context.DrawRectangle(null, palette.FlushDash, swatch.Deflate(0.5));
                    break;
                default:
                    using (context.PushClip(swatch))
                    {
                        for (double x = swatch.Left - swatch.Height; x < swatch.Right; x += 4)
                        {
                            context.DrawLine(palette.Hatch, new Point(x, swatch.Bottom), new Point(x + swatch.Height, swatch.Top));
                        }
                    }

                    break;
            }

            TextLayout label = palette.Text(item.Text, LsmTextRole.Caption);
            label.Draw(context, new Point(item.Left + 24, y + ((LegendLine - label.Height) / 2)));
        }

    }

    /// <summary>Returns the layout top that centres the digits' cap height of <paramref name="layout"/> in a band.</summary>
    private static double CapCentered(TextLayout layout, double top, double height, double fontSize) =>
        Math.Round(top + ((height + (fontSize * 0.73)) / 2) - layout.Baseline);

    private static void DrawClipped(DrawingContext context, TextLayout layout, Point origin, double width)
    {
        if (width <= 0)
        {
            return;
        }

        if (layout.Width <= width)
        {
            layout.Draw(context, origin);
            return;
        }

        using (context.PushClip(new Rect(origin.X, origin.Y, width, layout.Height)))
        {
            layout.Draw(context, origin);
        }
    }

    /// <summary>Vertical geometry of one level row.</summary>
    private struct RowGeometry
    {
        public double Top;
        public double Height;
        public double BlocksTop;
        public double BlocksHeight;
        public double OutputTop;
        public double LaneHeight;
        public int FlushLanes;
        public int VisibleLanes;
    }

    /// <summary>Position of one legend entry.</summary>
    private readonly record struct LegendItem(double Left, int Line, string Text);
}

/// <summary>Every string <see cref="LsmTreeView"/> draws for one model, built once when the model arrives.</summary>
internal sealed class LsmModelText
{
    /// <summary>Builds the texts of <paramref name="model"/>.</summary>
    public LsmModelText(LsmTreeModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        CultureInfo invariant = CultureInfo.InvariantCulture;
        foreach (LsmLevel level in model.Levels)
        {
            int number = level.Number;
            int count = level.Files.Length;
            FilesText[number] = count == 1 ? "1 file" : DisplayFormat.Count(count) + " files";
            if (level.TargetBytes is { } target)
            {
                int unit = UnitOf(target);
                BytesText[number] = Scaled(level.Bytes, unit, false) + " / " + Scaled(target, unit, true) + " " + Units[unit];
                EmptyText[number] = "empty · target " + Scaled(target, unit, true) + " " + Units[unit];
            }
            else
            {
                BytesText[number] = DisplayFormat.Bytes(level.Bytes);
                EmptyText[number] = "empty";
            }

            ScoreText[number] = "score " + level.Score.ToString("0.00", invariant) + (level.IsCompactionSource ? " · picked" : string.Empty);
            if (number == 0)
            {
                foreach (LsmFile file in level.Files)
                {
                    string label = file.DisplayName + " · " + file.SizeText;
                    if (file.HasManyTombstones)
                    {
                        label += " · " + (file.TombstoneRatio!.Value * 100).ToString("0", invariant) + "% tombstones";
                    }

                    LaneLabels[file.Number] = label;
                }
            }
        }

        foreach (LsmJob job in model.Jobs)
        {
            string id = job.JobId.ToString(invariant);
            JobLabels[job.JobId] = job.Kind == EngineJobKind.Flush
                ? "flush #" + id + " writing" + (job.InputWalNumber is { } wal ? " · " + wal.ToString("D6", invariant) + ".log → L0" : " → L0")
                : "#" + id + " writing → L" + job.TargetLevel.ToString(invariant);
        }

        LsmMemory memory = model.Memory;
        ActiveWal = "wal " + memory.ActiveWalFileName;
        (string active, string budget) = DisplayFormat.BytesOf(memory.ActiveBytes, memory.BudgetBytes);
        ActiveValue = active + " / " + budget[1..] + " · " + (memory.ActiveRatio * 100).ToString("0", invariant) + "%";
        Slots = memory.Immutables.Length.ToString(invariant) + " of " + memory.MaxImmutableCount.ToString(invariant) + " slots";
        SlotNames = new string[memory.Immutables.Length];
        SlotDetails = new string[memory.Immutables.Length];
        for (int index = 0; index < memory.Immutables.Length; index++)
        {
            LsmImmutableMemTable table = memory.Immutables[index];
            SlotNames[index] = table.WalFileName + " · " + DisplayFormat.Bytes(table.Bytes);
            SlotDetails[index] = table.FlushJobId is { } job ? "flushing · job #" + job.ToString(invariant) + " → L0" : "waiting for flush";
        }

        StallBadge = memory.Stall switch
        {
            StallState.Slowdown => "Slowdown",
            StallState.Stopped => "Stopped",
            _ => "Normal",
        };
        StallCount = "L0 " + memory.L0FileCount.ToString(invariant);
        StallSlowdown = "slowdown " + memory.L0SlowdownTrigger.ToString(invariant);
        StallStop = "stop " + memory.L0StopTrigger.ToString(invariant);
        LegendFile = "File: width = key range, fill = bytes / " + DisplayFormat.Bytes(model.Shape.TargetFileBytes);
    }

    private static readonly string[] Units = ["B", "KiB", "MiB", "GiB", "TiB", "PiB"];

    /// <summary>Gets "4 files" per level.</summary>
    public string[] FilesText { get; } = new string[LsmTreeModel.LevelCount];

    /// <summary>Gets "271.3 / 256 MiB" (level 0: "123.3 MiB") per level.</summary>
    public string[] BytesText { get; } = new string[LsmTreeModel.LevelCount];

    /// <summary>Gets "score 1.06 · picked" per level.</summary>
    public string[] ScoreText { get; } = new string[LsmTreeModel.LevelCount];

    /// <summary>Gets "empty · target 250 GiB" per level.</summary>
    public string[] EmptyText { get; } = new string[LsmTreeModel.LevelCount];

    /// <summary>Gets the level 0 lane labels by file number.</summary>
    public Dictionary<ulong, string> LaneLabels { get; } = [];

    /// <summary>Gets the output labels by job id.</summary>
    public Dictionary<ulong, string> JobLabels { get; } = [];

    /// <summary>Gets "wal 000135.log".</summary>
    public string ActiveWal { get; }

    /// <summary>Gets "21.4 / 32 MiB · 67%".</summary>
    public string ActiveValue { get; }

    /// <summary>Gets "1 of 2 slots".</summary>
    public string Slots { get; }

    /// <summary>Gets the first line of each immutable slot.</summary>
    public string[] SlotNames { get; }

    /// <summary>Gets the second line of each immutable slot.</summary>
    public string[] SlotDetails { get; }

    /// <summary>Gets the stall badge text.</summary>
    public string StallBadge { get; }

    /// <summary>Gets "L0 4".</summary>
    public string StallCount { get; }

    /// <summary>Gets "slowdown 8".</summary>
    public string StallSlowdown { get; }

    /// <summary>Gets "stop 12".</summary>
    public string StallStop { get; }

    /// <summary>Gets the legend entry for files.</summary>
    public string LegendFile { get; }

    /// <summary>Returns the binary unit index of <paramref name="bytes"/>.</summary>
    private static int UnitOf(long bytes)
    {
        int unit = 0;
        double value = Math.Abs((double)bytes);
        while (value >= 1024 && unit < Units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit;
    }

    /// <summary>
    /// Formats <paramref name="bytes"/> in <paramref name="unit"/> with three significant digits
    /// (<c>2.46</c>, <c>25.0</c>, <c>271.3</c>); a whole value of 100 or more drops the decimals when
    /// <paramref name="trimWhole"/> is set (<c>256</c>).
    /// </summary>
    private static string Scaled(long bytes, int unit, bool trimWhole)
    {
        if (unit == 0)
        {
            return bytes.ToString(CultureInfo.InvariantCulture);
        }

        double value = bytes / Math.Pow(1024, unit);
        string format = trimWhole && value >= 100 && value == Math.Floor(value) ? "0" : value < 10 ? "0.00" : "0.0";
        return value.ToString(format, CultureInfo.InvariantCulture);
    }
}
