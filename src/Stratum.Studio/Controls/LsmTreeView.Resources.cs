using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Media.TextFormatting;
using Avalonia.Styling;

namespace Stratum.Studio.Controls;

/// <summary>Text styles drawn by <see cref="LsmTreeView"/>; each maps to one family, size, weight and brush.</summary>
internal enum LsmTextRole
{
    /// <summary>Panel titles: UI 13 semibold, primary.</summary>
    Title,

    /// <summary>Captions and legend: UI 12, tertiary.</summary>
    Caption,

    /// <summary>Level names: mono 15 medium, primary.</summary>
    LevelName,

    /// <summary>Names of empty levels: mono 13 medium, secondary.</summary>
    LevelNameEmpty,

    /// <summary>Level byte totals: mono 11.5, secondary.</summary>
    LevelValue,

    /// <summary>Level score at or above 1: mono 11.5, primary.</summary>
    LevelScoreHigh,

    /// <summary>Level score of a picked level: mono 11.5 medium, compaction colour.</summary>
    LevelScorePicked,

    /// <summary>Axis labels and empty-level notes: mono 11.5, tertiary.</summary>
    Axis,

    /// <summary>Block labels on the file background: mono 11, secondary.</summary>
    Block,

    /// <summary>Block labels over the grey bytes gauge: mono 11, primary.</summary>
    BlockOnFill,

    /// <summary>Block labels over an accent or compaction gauge: mono 11, accent foreground.</summary>
    BlockOnState,

    /// <summary>Flush output labels: mono 11 medium, flush colour.</summary>
    FlushLabel,

    /// <summary>Compaction output labels: mono 11 medium, compaction colour.</summary>
    CompactionLabel,

    /// <summary>Memory values: mono 12, secondary.</summary>
    MonoValue,

    /// <summary>Memory notes: mono 12, tertiary.</summary>
    MonoNote,

    /// <summary>Flushing MemTable name: mono 12 medium, flush colour.</summary>
    MonoFlush,

    /// <summary>Waiting MemTable name: mono 12 medium, primary.</summary>
    MonoStrong,

    /// <summary>Slot detail line: mono 11.5, secondary.</summary>
    SlotDetail,

    /// <summary>Stall gauge level 0 count: mono 11.5, tertiary.</summary>
    StallCount,

    /// <summary>Slowdown trigger: mono 11.5, slowdown colour.</summary>
    StallSlowdown,

    /// <summary>Stop trigger: mono 11.5, stopped colour.</summary>
    StallStop,

    /// <summary>Badge text in the neutral state: UI 12 medium, secondary.</summary>
    BadgeNeutral,

    /// <summary>Badge text in slowdown: UI 12 medium, slowdown colour.</summary>
    BadgeSlowdown,

    /// <summary>Badge text when stopped: UI 12 medium, stopped colour.</summary>
    BadgeStopped,
}

/// <summary>
/// Theme brushes, pens, typefaces and a text-layout cache for <see cref="LsmTreeView"/>. Built once per
/// theme variant from the Studio tokens, so rendering a frame creates no brush, pen or layout.
/// </summary>
internal sealed class LsmPalette
{
    private const int MaxCachedLayouts = 4096;

    private readonly Dictionary<(string Text, LsmTextRole Role), TextLayout> _layouts = [];
    private readonly FontFamily _ui;
    private readonly FontFamily _mono;

    private LsmPalette(Control owner, ThemeVariant theme)
    {
        Panel = Brush(owner, theme, "Brush.Surface.Panel");
        Raised = Brush(owner, theme, "Brush.Surface.Raised");
        Sunken = Brush(owner, theme, "Brush.Surface.Sunken");
        BorderSubtle = Brush(owner, theme, "Brush.Border.Subtle");
        BorderStrong = Brush(owner, theme, "Brush.Border.Strong");
        TextPrimary = Brush(owner, theme, "Brush.Text.Primary");
        TextSecondary = Brush(owner, theme, "Brush.Text.Secondary");
        TextTertiary = Brush(owner, theme, "Brush.Text.Tertiary");
        Accent = Brush(owner, theme, "Brush.Accent");
        AccentSubtle = Brush(owner, theme, "Brush.Accent.Subtle");
        AccentForeground = Brush(owner, theme, "Brush.Accent.Foreground");
        File = Brush(owner, theme, "Brush.Lsm.File");
        FileEdge = Brush(owner, theme, "Brush.Lsm.FileEdge");
        FileFill = Brush(owner, theme, "Brush.Lsm.FileFill");
        Grid = Brush(owner, theme, "Brush.Chart.Grid");
        Flush = Brush(owner, theme, "Brush.State.Flush");
        FlushSubtle = Brush(owner, theme, "Brush.State.Flush.Subtle");
        Compaction = Brush(owner, theme, "Brush.State.Compaction");
        CompactionSubtle = Brush(owner, theme, "Brush.State.Compaction.Subtle");
        Slowdown = Brush(owner, theme, "Brush.State.Slowdown");
        SlowdownSubtle = Brush(owner, theme, "Brush.State.Slowdown.Subtle");
        Stopped = Brush(owner, theme, "Brush.State.Stopped");
        StoppedSubtle = Brush(owner, theme, "Brush.State.Stopped.Subtle");
        Tombstone = Brush(owner, theme, "Brush.State.Tombstone");

        ImmutableDashStyle dash = new([4, 3], 0);
        ImmutableDashStyle grid = new([2, 3], 0);
        SubtleLine = new ImmutablePen(BorderSubtle, 1);
        StrongLine = new ImmutablePen(BorderStrong, 1);
        StrongDash = new ImmutablePen(BorderStrong, 1, dash);
        GridDash = new ImmutablePen(Grid, 1, grid);
        Edge = new ImmutablePen(FileEdge, 1);
        Hover = new ImmutablePen(TextPrimary, 1);
        Selected = new ImmutablePen(Accent, 2);
        FlushLine = new ImmutablePen(Flush, 1);
        FlushDash = new ImmutablePen(Flush, 1, dash);
        FlushLead = new ImmutablePen(Flush, 2);
        CompactionLine = new ImmutablePen(Compaction, 1);
        CompactionDash = new ImmutablePen(Compaction, 1, dash);
        CompactionLead = new ImmutablePen(Compaction, 2);
        FlushAppear = new ImmutablePen(Flush, 2);
        CompactionAppear = new ImmutablePen(Compaction, 2);
        SlowdownLine = new ImmutablePen(Slowdown, 1);
        StoppedLine = new ImmutablePen(Stopped, 1);
        Hatch = new ImmutablePen(Tombstone, 1.5);

        _ui = Family(owner, theme, "Font.Family.Ui");
        _mono = Family(owner, theme, "Font.Family.Mono");
        Theme = theme;
    }

    public ThemeVariant Theme { get; }

    public IImmutableBrush Panel { get; }

    public IImmutableBrush Raised { get; }

    public IImmutableBrush Sunken { get; }

    public IImmutableBrush BorderSubtle { get; }

    public IImmutableBrush BorderStrong { get; }

    public IImmutableBrush TextPrimary { get; }

    public IImmutableBrush TextSecondary { get; }

    public IImmutableBrush TextTertiary { get; }

    public IImmutableBrush Accent { get; }

    public IImmutableBrush AccentSubtle { get; }

    public IImmutableBrush AccentForeground { get; }

    public IImmutableBrush File { get; }

    public IImmutableBrush FileEdge { get; }

    public IImmutableBrush FileFill { get; }

    public IImmutableBrush Grid { get; }

    public IImmutableBrush Flush { get; }

    public IImmutableBrush FlushSubtle { get; }

    public IImmutableBrush Compaction { get; }

    public IImmutableBrush CompactionSubtle { get; }

    public IImmutableBrush Slowdown { get; }

    public IImmutableBrush SlowdownSubtle { get; }

    public IImmutableBrush Stopped { get; }

    public IImmutableBrush StoppedSubtle { get; }

    public IImmutableBrush Tombstone { get; }

    public ImmutablePen SubtleLine { get; }

    public ImmutablePen StrongLine { get; }

    public ImmutablePen StrongDash { get; }

    public ImmutablePen GridDash { get; }

    public ImmutablePen Edge { get; }

    public ImmutablePen Hover { get; }

    public ImmutablePen Selected { get; }

    public ImmutablePen FlushLine { get; }

    public ImmutablePen FlushDash { get; }

    public ImmutablePen FlushLead { get; }

    public ImmutablePen CompactionLine { get; }

    public ImmutablePen CompactionDash { get; }

    public ImmutablePen CompactionLead { get; }

    public ImmutablePen FlushAppear { get; }

    public ImmutablePen CompactionAppear { get; }

    public ImmutablePen SlowdownLine { get; }

    public ImmutablePen StoppedLine { get; }

    public ImmutablePen Hatch { get; }

    /// <summary>Gets the number of cached text layouts; tests use it to prove steady frames reuse them.</summary>
    public int CachedLayoutCount => _layouts.Count;

    /// <summary>Builds the palette of <paramref name="theme"/> from the resources visible to <paramref name="owner"/>.</summary>
    public static LsmPalette Create(Control owner, ThemeVariant theme) => new(owner, theme);

    /// <summary>Returns the cached layout of <paramref name="text"/> in <paramref name="role"/>, creating it once.</summary>
    public TextLayout Text(string text, LsmTextRole role)
    {
        if (_layouts.TryGetValue((text, role), out TextLayout? layout))
        {
            return layout;
        }

        if (_layouts.Count >= MaxCachedLayouts)
        {
            ClearText();
        }

        (Typeface typeface, double size, IImmutableBrush brush) = Style(role);
        layout = new TextLayout(text, typeface, size, brush, TextAlignment.Left, TextWrapping.NoWrap, null, null,
            FlowDirection.LeftToRight, double.PositiveInfinity);
        _layouts.Add((text, role), layout);
        return layout;
    }

    /// <summary>Drops every cached layout, for example when the model's texts are replaced.</summary>
    public void ClearText()
    {
        foreach (TextLayout layout in _layouts.Values)
        {
            layout.Dispose();
        }

        _layouts.Clear();
    }

    private (Typeface Typeface, double Size, IImmutableBrush Brush) Style(LsmTextRole role) => role switch
    {
        LsmTextRole.Title => (new Typeface(_ui, FontStyle.Normal, FontWeight.SemiBold), 13, TextPrimary),
        LsmTextRole.Caption => (new Typeface(_ui), 12, TextTertiary),
        LsmTextRole.LevelName => (new Typeface(_mono, FontStyle.Normal, FontWeight.Medium), 15, TextPrimary),
        LsmTextRole.LevelNameEmpty => (new Typeface(_mono, FontStyle.Normal, FontWeight.Medium), 13, TextSecondary),
        LsmTextRole.LevelValue => (new Typeface(_mono), 11.5, TextSecondary),
        LsmTextRole.LevelScoreHigh => (new Typeface(_mono), 11.5, TextPrimary),
        LsmTextRole.LevelScorePicked => (new Typeface(_mono, FontStyle.Normal, FontWeight.Medium), 11.5, Compaction),
        LsmTextRole.Axis => (new Typeface(_mono), 11.5, TextTertiary),
        LsmTextRole.Block => (new Typeface(_mono), 11, TextSecondary),
        LsmTextRole.BlockOnFill => (new Typeface(_mono), 11, TextPrimary),
        LsmTextRole.BlockOnState => (new Typeface(_mono, FontStyle.Normal, FontWeight.Medium), 11, AccentForeground),
        LsmTextRole.FlushLabel => (new Typeface(_mono, FontStyle.Normal, FontWeight.Medium), 11, Flush),
        LsmTextRole.CompactionLabel => (new Typeface(_mono, FontStyle.Normal, FontWeight.Medium), 11, Compaction),
        LsmTextRole.MonoValue => (new Typeface(_mono), 12, TextSecondary),
        LsmTextRole.MonoNote => (new Typeface(_mono), 12, TextTertiary),
        LsmTextRole.MonoFlush => (new Typeface(_mono, FontStyle.Normal, FontWeight.Medium), 12, Flush),
        LsmTextRole.MonoStrong => (new Typeface(_mono, FontStyle.Normal, FontWeight.Medium), 12, TextPrimary),
        LsmTextRole.SlotDetail => (new Typeface(_mono), 11.5, TextSecondary),
        LsmTextRole.StallCount => (new Typeface(_mono), 11.5, TextTertiary),
        LsmTextRole.StallSlowdown => (new Typeface(_mono), 11.5, Slowdown),
        LsmTextRole.StallStop => (new Typeface(_mono), 11.5, Stopped),
        LsmTextRole.BadgeNeutral => (new Typeface(_ui, FontStyle.Normal, FontWeight.Medium), 12, TextSecondary),
        LsmTextRole.BadgeSlowdown => (new Typeface(_ui, FontStyle.Normal, FontWeight.Medium), 12, Slowdown),
        LsmTextRole.BadgeStopped => (new Typeface(_ui, FontStyle.Normal, FontWeight.Medium), 12, Stopped),
        _ => throw new ArgumentOutOfRangeException(nameof(role), role, "Unknown text role."),
    };

    private static IImmutableBrush Brush(Control owner, ThemeVariant theme, string key) =>
        owner.TryFindResource(key, theme, out object? value) && value is IBrush brush
            ? brush.ToImmutable()
            : throw new InvalidOperationException($"The theme resource '{key}' is missing.");

    private static FontFamily Family(Control owner, ThemeVariant theme, string key) =>
        owner.TryFindResource(key, theme, out object? value) && value is FontFamily family ? family : FontFamily.Default;
}
