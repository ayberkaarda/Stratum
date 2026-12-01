using System.Globalization;
using System.Text;
using System.Windows.Input;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Stratum.Studio.Services.Engine;
using Stratum.Studio.Services.Formatting;
using Stratum.Studio.Services.Lsm;

namespace Stratum.Studio.Controls;

/// <summary>What a running animation shows.</summary>
internal enum LsmTransitionKind
{
    /// <summary>A file that the latest model added (flush or compaction output) fades in from its job colour.</summary>
    Appear,

    /// <summary>A file that the latest model removed (compaction input) fades out where it was.</summary>
    Vanish,
}

/// <summary>One running file animation of <see cref="LsmTreeView"/>.</summary>
/// <param name="Kind">Appear or vanish.</param>
/// <param name="FileNumber">The file.</param>
/// <param name="Level">Level the file is drawn in.</param>
/// <param name="Lane">Level 0 lane, else 0.</param>
/// <param name="KeyStart">Key axis start at the time of the change.</param>
/// <param name="KeyEnd">Key axis end at the time of the change.</param>
/// <param name="Cause">Flush for level 0 outputs, compaction otherwise; selects the colour.</param>
/// <param name="StartedAt">Clock time the model change arrived.</param>
internal readonly record struct LsmTransition(
    LsmTransitionKind Kind,
    ulong FileNumber,
    int Level,
    int Lane,
    double KeyStart,
    double KeyEnd,
    EngineJobKind Cause,
    DateTimeOffset StartedAt);

/// <summary>
/// Custom-drawn view of an <see cref="LsmTreeModel"/>: the active MemTable, the immutable queue and the
/// write-stall gauge on top; below, levels L0 to L6 as rows with files as blocks whose width is their
/// key range and whose fill height is their size over the target file size. A running compaction is a
/// band spanning its input and output levels with a dashed output that fills left to right; a running
/// flush is a dashed level 0 lane. Model changes animate: new files fade in from their job colour and
/// removed files fade out. Clicking a file selects it and runs <see cref="SelectFileCommand"/>;
/// double-click or Enter runs <see cref="OpenFileCommand"/>. Narrow files are merged into pixel runs, so
/// a frame draws at most a few hundred blocks per level however many files the tree holds.
/// </summary>
internal sealed partial class LsmTreeView : Control
{
    /// <summary>Defines the <see cref="Model"/> property.</summary>
    public static readonly StyledProperty<LsmTreeModel?> ModelProperty =
        AvaloniaProperty.Register<LsmTreeView, LsmTreeModel?>(nameof(Model));

    /// <summary>Defines the <see cref="SelectedFileNumber"/> property.</summary>
    public static readonly StyledProperty<ulong?> SelectedFileNumberProperty =
        AvaloniaProperty.Register<LsmTreeView, ulong?>(nameof(SelectedFileNumber), defaultBindingMode: BindingMode.TwoWay);

    /// <summary>Defines the <see cref="SelectFileCommand"/> property.</summary>
    public static readonly StyledProperty<ICommand?> SelectFileCommandProperty =
        AvaloniaProperty.Register<LsmTreeView, ICommand?>(nameof(SelectFileCommand));

    /// <summary>Defines the <see cref="OpenFileCommand"/> property.</summary>
    public static readonly StyledProperty<ICommand?> OpenFileCommandProperty =
        AvaloniaProperty.Register<LsmTreeView, ICommand?>(nameof(OpenFileCommand));

    /// <summary>Defines the <see cref="IsAnimated"/> property.</summary>
    public static readonly StyledProperty<bool> IsAnimatedProperty =
        AvaloniaProperty.Register<LsmTreeView, bool>(nameof(IsAnimated), true);

    /// <summary>How long a new file takes to fade in.</summary>
    internal static readonly TimeSpan AppearDuration = TimeSpan.FromMilliseconds(900);

    /// <summary>How long a removed file takes to fade out.</summary>
    internal static readonly TimeSpan VanishDuration = TimeSpan.FromMilliseconds(700);

    /// <summary>Most file animations kept at once; further changes in one model update are shown without animation.</summary>
    internal const int MaxTransitions = 512;

    /// <summary>Frame interval while only job sweeps move (no file animation running).</summary>
    internal static readonly TimeSpan SweepFrameInterval = TimeSpan.FromMilliseconds(100);

    private readonly List<LsmTransition> _transitions = new(MaxTransitions);
    private readonly Action<TimeSpan> _onFrame;
    private LsmPalette? _palette;
    private LsmModelText? _text;
    private LsmFile? _hovered;
    private bool _frameRequested;
    private LsmTreeViewAutomationPeer? _peer;
    private string _announced = "No file selected";
    private long _lastRenderTimestamp;

    static LsmTreeView()
    {
        FocusableProperty.OverrideDefaultValue<LsmTreeView>(true);
        ClipToBoundsProperty.OverrideDefaultValue<LsmTreeView>(true);
        AffectsRender<LsmTreeView>(SelectedFileNumberProperty);
        AffectsMeasure<LsmTreeView>(ModelProperty);
    }

    /// <summary>Creates the control.</summary>
    public LsmTreeView()
    {
        _onFrame = OnAnimationFrame;
        AutomationProperties.SetName(this, "LSM tree");
        ActualThemeVariantChanged += OnThemeChanged;
    }

    /// <summary>Gets or sets the tree to draw.</summary>
    public LsmTreeModel? Model { get => GetValue(ModelProperty); set => SetValue(ModelProperty, value); }

    /// <summary>Gets or sets the selected file number; two-way by default.</summary>
    public ulong? SelectedFileNumber { get => GetValue(SelectedFileNumberProperty); set => SetValue(SelectedFileNumberProperty, value); }

    /// <summary>Gets or sets the command run with the <see cref="LsmFile"/> a click or arrow key selects.</summary>
    public ICommand? SelectFileCommand { get => GetValue(SelectFileCommandProperty); set => SetValue(SelectFileCommandProperty, value); }

    /// <summary>Gets or sets the command run with the <see cref="LsmFile"/> on double-click or Enter.</summary>
    public ICommand? OpenFileCommand { get => GetValue(OpenFileCommandProperty); set => SetValue(OpenFileCommandProperty, value); }

    /// <summary>Gets or sets whether model changes and running jobs animate; when false every frame shows the end state.</summary>
    public bool IsAnimated { get => GetValue(IsAnimatedProperty); set => SetValue(IsAnimatedProperty, value); }

    /// <summary>Gets or sets the clock of animations and job sweeps; tests replace it with a manual clock.</summary>
    internal TimeProvider Clock { get; set; } = TimeProvider.System;

    /// <summary>Gets the running file animations.</summary>
    internal IReadOnlyList<LsmTransition> ActiveTransitions => _transitions;

    /// <summary>Gets a spoken description of the selected file, for example "000082.sst, level 2, 31.8 MiB, keys …", or "No file selected".</summary>
    internal string SelectionDescription
    {
        get
        {
            if (SelectedFileNumber is not { } number || Model is not { } model || !model.TryGetFile(number, out LsmFile? file))
            {
                return "No file selected";
            }

            return string.Create(CultureInfo.InvariantCulture,
                $"{file.FileName}, level {file.Level}, {file.SizeText}, keys {Shorten(file.SmallestKeyText)} to {Shorten(file.LargestKeyText)}");
        }
    }

    /// <summary>Gets the file under the pointer.</summary>
    internal LsmFile? HoveredFile => _hovered;

    /// <summary>Gets the palette of the current theme once the control has rendered.</summary>
    internal LsmPalette? Palette => _palette;

    /// <summary>Gets whether the control needs another frame: a file animation or an estimated job sweep is running.</summary>
    internal bool NeedsAnimationFrame
    {
        get
        {
            if (!IsAnimated || Model is not { } model)
            {
                return false;
            }

            if (_transitions.Count > 0)
            {
                return true;
            }

            foreach (LsmJob job in model.Jobs)
            {
                if (job.ExpectedDuration is not null)
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>Returns the file drawn at <paramref name="point"/> (control coordinates), or null.</summary>
    internal LsmFile? HitTest(Point point)
    {
        if (Model is not { } model || !EnsureLayout(model))
        {
            return null;
        }

        double left = _trackLeft;
        double right = _trackLeft + _trackWidth;
        if (point.X < left - HitTolerance || point.X > right + HitTolerance)
        {
            return null;
        }

        for (int number = 0; number < LsmTreeModel.LevelCount; number++)
        {
            ref readonly RowGeometry row = ref _rows[number];
            if (point.Y < row.Top || point.Y >= row.Top + row.Height)
            {
                continue;
            }

            LsmLevel level = model.Levels[number];
            return number == 0 ? HitLevelZero(level, row, point) : HitLevel(level, row, point);
        }

        return null;
    }

    /// <summary>Returns the rectangle a live file is drawn in, or an empty rectangle when it is not in the model.</summary>
    internal Rect GetFileBounds(ulong number)
    {
        if (Model is not { } model || !model.TryGetFile(number, out LsmFile? file) || !EnsureLayout(model))
        {
            return default;
        }

        return FileRect(file.Level, file.Lane, file.KeyStart, file.KeyEnd, file.Level == 0 ? MinLaneBarWidth : MinBlockWidth);
    }

    /// <summary>Removes animations that have finished at the current clock time.</summary>
    internal void PruneTransitions()
    {
        if (_transitions.Count == 0)
        {
            return;
        }

        DateTimeOffset now = Clock.GetUtcNow();
        int kept = 0;
        for (int index = 0; index < _transitions.Count; index++)
        {
            LsmTransition transition = _transitions[index];
            if (now - transition.StartedAt < DurationOf(transition.Kind))
            {
                _transitions[kept++] = transition;
            }
        }

        _transitions.RemoveRange(kept, _transitions.Count - kept);
    }

    /// <summary>Returns how far <paramref name="transition"/> has run at <paramref name="now"/>, 0 to 1.</summary>
    internal static double ProgressOf(in LsmTransition transition, DateTimeOffset now) =>
        Math.Clamp((now - transition.StartedAt).TotalMilliseconds / DurationOf(transition.Kind).TotalMilliseconds, 0, 1);

    /// <inheritdoc />
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ModelProperty)
        {
            OnModelChanged(change.GetOldValue<LsmTreeModel?>(), change.GetNewValue<LsmTreeModel?>());
        }
        else if (change.Property == IsAnimatedProperty && !IsAnimated)
        {
            _transitions.Clear();
            InvalidateVisual();
        }
        else if (change.Property == SelectedFileNumberProperty)
        {
            if (SelectedFileNumber is { } number && Model is { } model && model.TryGetFile(number, out LsmFile? selected))
            {
                RevealLane(selected);
            }

            AnnounceSelection();
        }
    }

    /// <inheritdoc />
    protected override AutomationPeer OnCreateAutomationPeer() => _peer = new LsmTreeViewAutomationPeer(this);


    /// <inheritdoc />
    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        base.OnPointerWheelChanged(e);
        Point point = e.GetPosition(this);
        ref readonly RowGeometry zero = ref _rows[0];
        if (Model is not null && _layoutValid && point.Y >= zero.Top && point.Y < zero.Top + zero.Height && e.Delta.Y != 0
            && ScrollLanes(e.Delta.Y > 0 ? -2 : 2))
        {
            SetHovered(HitTest(point));
            e.Handled = true;
        }
    }

    /// <inheritdoc />
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _palette?.ClearText();
        _palette = null;
        _layoutValid = false;
    }

    /// <inheritdoc />
    protected override void OnPointerMoved(PointerEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        base.OnPointerMoved(e);
        SetHovered(HitTest(e.GetPosition(this)));
    }

    /// <inheritdoc />
    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        SetHovered(null);
    }

    /// <inheritdoc />
    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        Focus(NavigationMethod.Pointer);
        if (HitTest(e.GetPosition(this)) is not { } file)
        {
            return;
        }

        Select(file);
        if (e.ClickCount >= 2)
        {
            Run(OpenFileCommand, file);
        }

        e.Handled = true;
    }

    /// <inheritdoc />
    protected override void OnKeyDown(KeyEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        base.OnKeyDown(e);
        if (Model is not { } model)
        {
            return;
        }

        LsmFile? current = SelectedFileNumber is { } selected && model.TryGetFile(selected, out LsmFile? found) ? found : null;
        LsmFile? next = e.Key switch
        {
            Key.Left => Step(model, current, -1),
            Key.Right => Step(model, current, 1),
            Key.Up => Climb(model, current, -1),
            Key.Down => Climb(model, current, 1),
            _ => null,
        };

        if (next is not null)
        {
            Select(next);
            e.Handled = true;
        }
        else if (e.Key is Key.Enter or Key.Space && current is not null)
        {
            Run(OpenFileCommand, current);
            e.Handled = true;
        }
    }

    /// <inheritdoc />
    protected override Size MeasureOverride(Size availableSize)
    {
        double width = double.IsInfinity(availableSize.Width) ? 640 : availableSize.Width;
        return new Size(width, NaturalHeight(Model));
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        _palette?.ClearText();
        _palette = null;
        _layoutValid = false;
        InvalidateVisual();
    }

    private static TimeSpan DurationOf(LsmTransitionKind kind) => kind == LsmTransitionKind.Appear ? AppearDuration : VanishDuration;

    private static void Run(ICommand? command, LsmFile file)
    {
        if (command?.CanExecute(file) == true)
        {
            command.Execute(file);
        }
    }

    private static LsmFile? Step(LsmTreeModel model, LsmFile? current, int direction)
    {
        if (current is null)
        {
            return First(model);
        }

        LsmLevel level = model.Levels[current.Level];
        int index = level.Files.IndexOf(current);
        int target = index + direction;
        return target >= 0 && target < level.Files.Length ? level.Files[target] : null;
    }

    private static LsmFile? Climb(LsmTreeModel model, LsmFile? current, int direction)
    {
        if (current is null)
        {
            return First(model);
        }

        double center = (current.KeyStart + current.KeyEnd) / 2;
        for (int number = current.Level + direction; number is >= 0 and < LsmTreeModel.LevelCount; number += direction)
        {
            LsmLevel level = model.Levels[number];
            if (level.IsEmpty)
            {
                continue;
            }

            LsmFile best = level.Files[0];
            double distance = double.MaxValue;
            foreach (LsmFile file in level.Files)
            {
                double candidate = Math.Abs(((file.KeyStart + file.KeyEnd) / 2) - center);
                if (candidate < distance)
                {
                    distance = candidate;
                    best = file;
                }
            }

            return best;
        }

        return null;
    }

    private static LsmFile? First(LsmTreeModel model)
    {
        foreach (LsmLevel level in model.Levels)
        {
            if (!level.IsEmpty)
            {
                return level.Files[0];
            }
        }

        return null;
    }

    private static string Describe(LsmTreeModel model, LsmFile file)
    {
        StringBuilder text = new();
        text.Append(file.FileName).Append(" · L").Append(file.Level.ToString(CultureInfo.InvariantCulture)).AppendLine();
        double fill = file.FillRatio(model.Shape.TargetFileBytes);
        text.Append(file.SizeText).Append(" · ")
            .Append((fill * 100).ToString("0", CultureInfo.InvariantCulture)).Append("% of the target file size").AppendLine();
        text.Append(Shorten(file.SmallestKeyText)).AppendLine();
        text.Append(Shorten(file.LargestKeyText)).AppendLine();
        text.Append("seq ").Append(DisplayFormat.Count(file.SmallestSequence)).Append(" – ").Append(DisplayFormat.Count(file.LargestSequence));
        if (file.TombstoneRatio is { } tombstones)
        {
            text.AppendLine().Append("tombstones ").Append((tombstones * 100).ToString("0.#", CultureInfo.InvariantCulture)).Append('%');
        }

        if (file.CompactionJobId is { } job)
        {
            text.AppendLine().Append("input of compaction #").Append(job.ToString(CultureInfo.InvariantCulture));
        }

        return text.ToString();
    }

    private static string Shorten(string key) => key.Length <= 64 ? key : string.Concat(key.AsSpan(0, 63), "…");

    private void Select(LsmFile file)
    {
        SelectedFileNumber = file.Number;
        Run(SelectFileCommand, file);
        InvalidateVisual();
    }

    private void AnnounceSelection()
    {
        string description = SelectionDescription;
        if (description == _announced)
        {
            return;
        }

        string previous = _announced;
        _announced = description;
        _peer?.RaisePropertyChangedEvent(ValuePatternIdentifiers.ValueProperty, previous, description);
    }

    private void SetHovered(LsmFile? file)
    {
        if (ReferenceEquals(file, _hovered))
        {
            return;
        }

        _hovered = file;
        ToolTip.SetTip(this, file is not null && Model is { } model ? Describe(model, file) : null);
        InvalidateVisual();
    }

    private void OnModelChanged(LsmTreeModel? previous, LsmTreeModel? current)
    {
        _layoutValid = false;
        _text = null;
        _palette?.ClearText();
        if (_hovered is { } hovered)
        {
            _hovered = current is not null && current.TryGetFile(hovered.Number, out LsmFile? same) ? same : null;
        }

        if (!IsAnimated || previous is null || current is null || previous.SessionId != current.SessionId)
        {
            _transitions.Clear();
        }
        else
        {
            DateTimeOffset now = Clock.GetUtcNow();
            foreach (LsmLevel level in current.Levels)
            {
                foreach (LsmFile file in level.Files)
                {
                    if (_transitions.Count < MaxTransitions && !previous.Contains(file.Number))
                    {
                        _transitions.Add(new LsmTransition(LsmTransitionKind.Appear, file.Number, file.Level, file.Lane, file.KeyStart,
                            file.KeyEnd, file.Level == 0 ? EngineJobKind.Flush : EngineJobKind.Compaction, now));
                    }
                }
            }

            foreach (LsmLevel level in previous.Levels)
            {
                foreach (LsmFile file in level.Files)
                {
                    if (_transitions.Count < MaxTransitions && !current.Contains(file.Number))
                    {
                        _transitions.Add(new LsmTransition(LsmTransitionKind.Vanish, file.Number, file.Level, file.Lane, file.KeyStart,
                            file.KeyEnd, EngineJobKind.Compaction, now));
                    }
                }
            }
        }

        AutomationProperties.SetHelpText(this, current is null ? null : Summarize(current));

        // A model update can change or remove the selected file; screen readers hear the new description.
        AnnounceSelection();
        InvalidateVisual();
    }

    private static string Summarize(LsmTreeModel model)
    {
        StringBuilder text = new();
        text.Append("version ").Append(model.VersionId.ToString(CultureInfo.InvariantCulture)).Append(", ")
            .Append(DisplayFormat.Count(model.FileCount)).Append(" files, ").Append(DisplayFormat.Bytes(model.TotalBytes));
        foreach (LsmLevel level in model.Levels)
        {
            text.Append("; ").Append(level.Name).Append(' ').Append(level.Files.Length.ToString(CultureInfo.InvariantCulture))
                .Append(" files ").Append(DisplayFormat.Bytes(level.Bytes));
        }

        return text.ToString();
    }

    private void ScheduleFrame()
    {
        if (_frameRequested || TopLevel.GetTopLevel(this) is not { } top)
        {
            return;
        }

        _frameRequested = true;
        top.RequestAnimationFrame(_onFrame);
    }

    private void OnAnimationFrame(TimeSpan time)
    {
        _frameRequested = false;
        if (!NeedsAnimationFrame)
        {
            return;
        }

        if (_transitions.Count == 0 && Clock.GetElapsedTime(_lastRenderTimestamp) < SweepFrameInterval)
        {
            ScheduleFrame();
            return;
        }

        InvalidateVisual();
    }
}
