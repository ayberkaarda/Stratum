using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using Stratum.Studio.Controls;
using Stratum.Studio.Services.Engine;
using Stratum.Studio.Services.Lsm;
using Stratum.Studio.Tests.Infrastructure;
using Stratum.Studio.Tests.Services;

namespace Stratum.Studio.Tests.Lsm;

/// <summary>Rendering, hit testing, selection, animation and frame cost of the LSM tree control.</summary>
public sealed class LsmTreeViewTests
{
    private const int DesignWidth = 900;
    private const int DesignHeight = 660;
    private const double Padding = 12;

    public static TheoryData<int, int> Sizes => new()
    {
        { 1440, 900 },
        { 900, 660 },
        { 640, 480 },
        { 420, 320 },
    };

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public Task Captures_the_design_tree_in_both_themes(string themeName) => Headless.RunAsync(() =>
    {
        ThemeVariant theme = themeName == "dark" ? ThemeVariant.Dark : ThemeVariant.Light;
        var model = LsmTreeModel.Create(LsmSamples.Design());
        ulong selected = model.Levels[2].Files[62].Number;
        LsmTreeView view = Create(model, Clock());
        view.SelectedFileNumber = selected;

        using CapturedFrame frame = HeadlessCapture.Render(Host(view), theme, DesignWidth, DesignHeight, "lsm-tree-" + themeName);

        Application application = Application.Current!;
        Color accent = Token(application, "Brush.Accent", theme);
        Color compaction = Token(application, "Brush.State.Compaction", theme);
        Rect bounds = view.GetFileBounds(selected);
        Assert.Equal(accent, frame.PixelAt((int)(bounds.Center.X + Padding), (int)(bounds.Bottom + Padding - 3)));
        LsmFile input = model.Levels[1].Files.Single(file => file.IsCompactionInput);
        Rect inputBounds = view.GetFileBounds(input.Number);
        Assert.Equal(compaction, frame.PixelAt((int)(inputBounds.Center.X + Padding), (int)(inputBounds.Bottom + Padding - 3)));
        Assert.True(view.LastDrawnBlockCount > 100);
    });

    [Theory]
    [MemberData(nameof(Sizes))]
    public Task Renders_at_any_size(int width, int height) => Headless.RunAsync(() =>
    {
        var model = LsmTreeModel.Create(LsmSamples.Design());
        LsmTreeView view = Create(model, Clock());

        using CapturedFrame frame = HeadlessCapture.Render(Host(view), ThemeVariant.Light, width, height,
            FormattableString.Invariant($"lsm-tree-{width}x{height}"));

        Assert.Equal(new PixelSize(width, height), frame.Size);
        Assert.True(view.LastDrawnBlockCount > 0);
        Assert.InRange(view.LastDrawnBlockCount, 1, (int)(7 * width / 2.0) + 200);
        Rect first = view.GetFileBounds(model.Levels[1].Files[0].Number);
        Assert.True(first.Width > 0 && first.Left >= 150 && first.Right <= view.Bounds.Width);
    });

    [Fact]
    public Task Renders_nothing_without_a_model_and_an_empty_tree_without_files() => Headless.RunAsync(() =>
    {
        LsmTreeView view = new();
        using (CapturedFrame frame = HeadlessCapture.Render(Host(view), ThemeVariant.Light, 600, 420, "lsm-tree-none"))
        {
            Assert.Equal(0, view.LastDrawnBlockCount);
            Assert.Null(view.HitTest(new Point(300, 200)));
            Assert.Equal(default, view.GetFileBounds(1));
        }

        view = Create(LsmTreeModel.Create(LsmSamples.Design(withJobs: false) with { Files = [] }), Clock());
        using CapturedFrame empty = HeadlessCapture.Render(Host(view), ThemeVariant.Dark, 600, 420, "lsm-tree-empty-dark");
        Assert.Equal(0, view.LastDrawnBlockCount);
        Assert.False(view.NeedsAnimationFrame);
    });

    [Fact]
    public Task Hit_testing_returns_the_file_under_a_point_in_every_level() => Headless.RunAsync(() =>
    {
        var model = LsmTreeModel.Create(LsmSamples.Design());
        LsmTreeView view = Create(model, Clock());
        Window window = HeadlessCapture.Show(Host(view), ThemeVariant.Light, DesignWidth, DesignHeight);
        try
        {
            List<LsmFile> probes = [.. model.Levels[0].Files, model.Levels[1].Files[0], model.Levels[1].Files[^1], model.Levels[2].Files[40]];
            LsmLevel dense = model.Levels[3];
            for (int index = 10; index < dense.Files.Length; index += 97)
            {
                probes.Add(dense.Files[index]);
            }

            foreach (LsmFile file in probes)
            {
                Rect bounds = view.GetFileBounds(file.Number);
                Assert.True(bounds.Width > 0, file.FileName);
                Point center = file.Level == 3
                    ? new Point((view.X(file.KeyStart) + view.X(file.KeyEnd)) / 2, bounds.Center.Y)
                    : bounds.Center;
                Assert.Equal(file.Number, view.HitTest(center)?.Number);
            }

            Rect zero = view.GetFileBounds(model.Levels[0].Files[0].Number);
            Assert.Null(view.HitTest(new Point(60, zero.Center.Y)));
            Assert.Null(view.HitTest(new Point(zero.Center.X, 4)));
            Assert.Null(view.HitTest(new Point(view.Bounds.Width + 50, zero.Center.Y)));
            Rect deepest = view.GetFileBounds(model.Levels[3].Files[0].Number);
            Assert.Null(view.HitTest(new Point(deepest.Center.X, deepest.Bottom + 40)));
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task Clicking_selects_a_file_and_double_clicking_opens_it() => Headless.RunAsync(() =>
    {
        var model = LsmTreeModel.Create(LsmSamples.Design());
        List<LsmFile> selected = [];
        List<LsmFile> opened = [];
        LsmTreeView view = Create(model, Clock());
        view.SelectFileCommand = new RelayCommand<LsmFile>(file => selected.Add(file!));
        view.OpenFileCommand = new RelayCommand<LsmFile>(file => opened.Add(file!));
        Window window = HeadlessCapture.Show(Host(view), ThemeVariant.Light, DesignWidth, DesignHeight);
        try
        {
            LsmFile target = model.Levels[1].Files[2];
            Point point = view.TranslatePoint(view.GetFileBounds(target.Number).Center, window)!.Value;

            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(target.Number, view.SelectedFileNumber);
            Assert.Equal([target], selected);
            Assert.Empty(opened);

            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal([target], opened);

            Point empty = view.TranslatePoint(new Point(60, view.GetFileBounds(target.Number).Center.Y), window)!.Value;
            window.MouseDown(empty, MouseButton.Left);
            window.MouseUp(empty, MouseButton.Left);
            Assert.Equal(target.Number, view.SelectedFileNumber);
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task Commands_that_cannot_run_are_not_executed() => Headless.RunAsync(() =>
    {
        var model = LsmTreeModel.Create(LsmSamples.Design());
        int runs = 0;
        LsmTreeView view = Create(model, Clock());
        view.SelectFileCommand = new RelayCommand<LsmFile>(_ => runs++, _ => false);
        Window window = HeadlessCapture.Show(Host(view), ThemeVariant.Light, DesignWidth, DesignHeight);
        try
        {
            LsmFile target = model.Levels[2].Files[3];
            Point point = view.TranslatePoint(view.GetFileBounds(target.Number).Center, window)!.Value;
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);

            Assert.Equal(target.Number, view.SelectedFileNumber);
            Assert.Equal(0, runs);
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task Arrow_keys_move_the_selection_and_enter_opens_it() => Headless.RunAsync(() =>
    {
        var model = LsmTreeModel.Create(LsmSamples.Design());
        List<LsmFile> opened = [];
        LsmTreeView view = Create(model, Clock());
        view.OpenFileCommand = new RelayCommand<LsmFile>(file => opened.Add(file!));
        Window window = HeadlessCapture.Show(Host(view), ThemeVariant.Light, DesignWidth, DesignHeight);
        try
        {
            view.Focus();
            window.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null);
            Assert.Equal(model.Levels[0].Files[0].Number, view.SelectedFileNumber);

            view.SelectedFileNumber = model.Levels[1].Files[3].Number;
            window.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null);
            Assert.Equal(model.Levels[1].Files[4].Number, view.SelectedFileNumber);
            window.KeyPress(Key.Left, RawInputModifiers.None, PhysicalKey.ArrowLeft, null);
            Assert.Equal(model.Levels[1].Files[3].Number, view.SelectedFileNumber);

            window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            Assert.True(model.TryGetFile(view.SelectedFileNumber!.Value, out LsmFile? below));
            Assert.Equal(2, below.Level);
            LsmFile upper = model.Levels[1].Files[3];
            Assert.InRange((below.KeyStart + below.KeyEnd) / 2, upper.KeyStart, upper.KeyEnd);

            window.KeyPress(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp, null);
            Assert.True(model.TryGetFile(view.SelectedFileNumber!.Value, out LsmFile? back));
            Assert.Equal(1, back.Level);

            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            Assert.Equal([back], opened);

            view.SelectedFileNumber = model.Levels[3].Files[^1].Number;
            window.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null);
            window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            Assert.Equal(model.Levels[3].Files[^1].Number, view.SelectedFileNumber);
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task Hovering_a_file_shows_its_details_as_a_tool_tip() => Headless.RunAsync(() =>
    {
        var model = LsmTreeModel.Create(LsmSamples.Design());
        LsmTreeView view = Create(model, Clock());
        Window window = HeadlessCapture.Show(Host(view), ThemeVariant.Light, DesignWidth, DesignHeight);
        try
        {
            LsmFile target = model.Levels[1].Files.Single(file => file.IsCompactionInput);
            Point point = view.TranslatePoint(view.GetFileBounds(target.Number).Center, window)!.Value;

            window.MouseMove(point);
            Assert.Same(target, view.HoveredFile);
            string tip = Assert.IsType<string>(ToolTip.GetTip(view));
            Assert.Contains(target.FileName + " · L1", tip, StringComparison.Ordinal);
            Assert.Contains("input of compaction #412", tip, StringComparison.Ordinal);
            Assert.Contains(target.SmallestKeyText, tip, StringComparison.Ordinal);
            using (CapturedFrame hovered = HeadlessCapture.Capture(window, "lsm-tree-hover-light"))
            {
                Assert.True(File.Exists(hovered.Path));
            }

            window.MouseMove(new Point(4, 4));
            Assert.Null(view.HoveredFile);
            Assert.Null(ToolTip.GetTip(view));
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task A_finished_compaction_fades_its_inputs_out_and_its_outputs_in() => Headless.RunAsync(() =>
    {
        FakeTimeProvider clock = Clock();
        LsmSnapshotSource before = LsmSamples.Design();
        var first = LsmTreeModel.Create(before);
        var second = LsmTreeModel.Create(LsmSamples.AfterCompaction(before));
        LsmTreeView view = Create(first, clock);
        Window window = HeadlessCapture.Show(Host(view), ThemeVariant.Light, DesignWidth, DesignHeight);
        try
        {
            Assert.Empty(view.ActiveTransitions);
            int inputs = first.Jobs.Single(job => job.Kind == EngineJobKind.Compaction).InputFileNumbers.Length;

            view.Model = second;

            Assert.Equal(2, view.ActiveTransitions.Count(t => t.Kind == LsmTransitionKind.Appear));
            Assert.Equal(inputs, view.ActiveTransitions.Count(t => t.Kind == LsmTransitionKind.Vanish));
            Assert.All(view.ActiveTransitions.Where(t => t.Kind == LsmTransitionKind.Appear),
                t => Assert.Equal(EngineJobKind.Compaction, t.Cause));
            Assert.True(view.NeedsAnimationFrame);

            clock.Advance(TimeSpan.FromMilliseconds(300));
            using (CapturedFrame frame = HeadlessCapture.Capture(window, "lsm-tree-compaction-finished-light"))
            {
                Assert.True(File.Exists(frame.Path));
            }

            LsmTransition appear = view.ActiveTransitions.First(t => t.Kind == LsmTransitionKind.Appear);
            Assert.Equal(300 / 900.0, LsmTreeView.ProgressOf(appear, clock.GetUtcNow()), 6);

            clock.Advance(TimeSpan.FromMilliseconds(450));
            view.PruneTransitions();
            Assert.All(view.ActiveTransitions, t => Assert.Equal(LsmTransitionKind.Appear, t.Kind));
            Assert.Equal(2, view.ActiveTransitions.Count);

            clock.Advance(TimeSpan.FromMilliseconds(200));
            view.PruneTransitions();
            Assert.Empty(view.ActiveTransitions);
            Assert.Equal(1.0, LsmTreeView.ProgressOf(appear, clock.GetUtcNow()));
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task A_new_level_zero_file_fades_in_in_the_flush_colour() => Headless.RunAsync(() =>
    {
        LsmSnapshotSource before = LsmSamples.Design(withJobs: false);
        LsmSnapshotSource after = before with
        {
            VersionId = before.VersionId + 1,
            Files = [.. before.Files, new LsmFileSource(136, 0, 31 * LsmSamples.MiB, "acct"u8.ToArray(), "user/zzz"u8.ToArray(), 1, 2)],
        };
        LsmTreeView view = Create(LsmTreeModel.Create(before), Clock());

        view.Model = LsmTreeModel.Create(after);

        LsmTransition transition = Assert.Single(view.ActiveTransitions);
        Assert.Equal((LsmTransitionKind.Appear, 136UL, EngineJobKind.Flush, 0), (transition.Kind, transition.FileNumber, transition.Cause, transition.Level));
    });

    [Fact]
    public Task Animations_stay_off_across_sessions_and_when_disabled() => Headless.RunAsync(() =>
    {
        LsmSnapshotSource before = LsmSamples.Design();
        LsmTreeView view = Create(LsmTreeModel.Create(before), Clock());

        view.Model = LsmTreeModel.Create(LsmSamples.AfterCompaction(before) with { SessionId = 2 });
        Assert.Empty(view.ActiveTransitions);

        view.Model = LsmTreeModel.Create(before with { SessionId = 2 });
        Assert.NotEmpty(view.ActiveTransitions);
        Assert.True(view.NeedsAnimationFrame);

        view.IsAnimated = false;
        Assert.Empty(view.ActiveTransitions);
        Assert.False(view.NeedsAnimationFrame);

        view.Model = LsmTreeModel.Create(LsmSamples.AfterCompaction(before) with { SessionId = 2 });
        Assert.Empty(view.ActiveTransitions);

        view.IsAnimated = true;
        view.Model = null;
        Assert.Empty(view.ActiveTransitions);
        Assert.False(view.NeedsAnimationFrame);
    });

    [Fact]
    public Task Running_jobs_keep_frames_coming_only_while_they_have_an_estimate() => Headless.RunAsync(() =>
    {
        LsmTreeView view = Create(LsmTreeModel.Create(LsmSamples.Design()), Clock());
        Assert.True(view.NeedsAnimationFrame);

        LsmSnapshotSource source = LsmSamples.Design();
        view.Model = LsmTreeModel.Create(source with { Jobs = [.. source.Jobs.Select(job => job with { ExpectedDuration = null })] });
        Assert.Empty(view.ActiveTransitions);
        Assert.False(view.NeedsAnimationFrame);
    });

    [Fact]
    public Task Model_texts_match_the_design_wording() => Headless.RunAsync(() =>
    {
        LsmModelText text = new(LsmTreeModel.Create(LsmSamples.Design()));

        Assert.Equal("4 files", text.FilesText[0]);
        Assert.Equal("0 files", text.FilesText[4]);
        Assert.Equal("271.3 / 256 MiB", text.BytesText[1]);
        Assert.Equal("score 1.06 · picked", text.ScoreText[1]);
        Assert.Equal("score 1.00", text.ScoreText[0]);
        Assert.Equal("empty · target 250 GiB", text.EmptyText[4]);
        Assert.Equal("000128 · 29.8 MiB · 14% tombstones", text.LaneLabels[128]);
        Assert.Equal("#412 writing → L2", text.JobLabels[412]);
        Assert.Equal("flush #411 writing · 000133.log → L0", text.JobLabels[411]);
        Assert.Equal("wal 000135.log", text.ActiveWal);
        Assert.Equal("21.4 / 32 MiB · 67%", text.ActiveValue);
        Assert.Equal("1 of 2 slots", text.Slots);
        Assert.Equal("000133.log · 32 MiB", text.SlotNames[0]);
        Assert.Equal("flushing · job #411 → L0", text.SlotDetails[0]);
        Assert.Equal(("Normal", "L0 4", "slowdown 8", "stop 12"), (text.StallBadge, text.StallCount, text.StallSlowdown, text.StallStop));
        Assert.Equal("File: width = key range, fill = bytes / 32 MiB", text.LegendFile);
    });

    [Theory]
    [InlineData("slowdown", 9)]
    [InlineData("stopped", 12)]
    public Task Stall_states_render_with_their_label(string state, int l0Files) => Headless.RunAsync(() =>
    {
        LsmSnapshotSource source = LsmSamples.Design();
        StallState stall = state == "stopped" ? StallState.Stopped : StallState.Slowdown;
        List<LsmFileSource> files = [.. source.Files];
        for (int index = 4; index < l0Files; index++)
        {
            files.Add(new LsmFileSource((ulong)(5000 + index), 0, 30 * LsmSamples.MiB, "b"u8.ToArray(), "x"u8.ToArray(), 1, 2));
        }

        var model = LsmTreeModel.Create(source with { Files = files, Memory = source.Memory with { Stall = stall } });
        LsmTreeView view = Create(model, Clock());

        using CapturedFrame frame = HeadlessCapture.Render(Host(view), ThemeVariant.Light, DesignWidth, DesignHeight + 120, "lsm-tree-" + state + "-light");

        Assert.Equal(stall == StallState.Stopped ? "Stopped" : "Slowdown", new LsmModelText(model).StallBadge);
        Assert.Equal(l0Files, model.Levels[0].Files.Length);
        Assert.True(view.GetFileBounds(model.Levels[0].Files[^1].Number).Height > 0);
    });

    [Theory]
    [InlineData(1_200)]
    [InlineData(10_000)]
    public Task Frames_stay_fast_and_bounded_with_thousands_of_files(int deepFiles) => Headless.RunAsync(() =>
    {
        var model = LsmTreeModel.Create(LsmSamples.Design(l3Files: deepFiles));
        LsmTreeView view = Create(model, Clock());
        view.SelectedFileNumber = model.Levels[3].Files[deepFiles / 2].Number;
        Window window = HeadlessCapture.Show(Host(view), ThemeVariant.Dark, 1440, 900);
        try
        {
            using RenderTargetBitmap target = new(new PixelSize(1440, 900));
            RenderOnce(view, target);
            int layouts = view.Palette!.CachedLayoutCount;

            const int Frames = 30;
            long allocated = 0;
            Stopwatch watch = new();
            for (int frame = 0; frame < Frames; frame++)
            {
                using DrawingContext context = target.CreateDrawingContext();
                long before = GC.GetAllocatedBytesForCurrentThread();
                watch.Start();
                view.Render(context);
                watch.Stop();
                allocated += GC.GetAllocatedBytesForCurrentThread() - before;
            }

            double milliseconds = watch.Elapsed.TotalMilliseconds / Frames;
            long bytesPerFrame = allocated / Frames;
            TestContext.Current.SendDiagnosticMessage(
                FormattableString.Invariant($"{model.FileCount} files: {milliseconds:F2} ms/frame, {bytesPerFrame} B/frame, {view.LastDrawnBlockCount} blocks"));

            Assert.True(milliseconds < 40, FormattableString.Invariant($"{milliseconds:F2} ms per frame"));
            Assert.True(bytesPerFrame < 8 * 1024, FormattableString.Invariant($"{bytesPerFrame} bytes allocated per frame"));
            Assert.Equal(layouts, view.Palette.CachedLayoutCount);
            Assert.InRange(view.LastDrawnBlockCount, 50, 1500);
        }
        finally
        {
            window.Close();
        }
    });

    private static void RenderOnce(LsmTreeView view, RenderTargetBitmap target)
    {
        using DrawingContext context = target.CreateDrawingContext();
        view.Render(context);
    }

    private static FakeTimeProvider Clock()
    {
        FakeTimeProvider clock = new();
        clock.Advance(LsmSamples.Now - DateTimeOffset.UnixEpoch);
        return clock;
    }

    private static LsmTreeView Create(LsmTreeModel model, TimeProvider clock) => new() { Model = model, Clock = clock };

    private static Border Host(LsmTreeView view) => new() { Padding = new Thickness(Padding), Child = view };

    private static Color Token(Application application, string key, ThemeVariant theme) =>
        application.TryGetResource(key, theme, out object? value) && value is ISolidColorBrush brush
            ? brush.Color
            : throw new InvalidOperationException(key);
}
