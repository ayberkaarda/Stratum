using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Stratum.Studio.App;
using Stratum.Studio.Controls;
using Stratum.Studio.Services.Navigation;
using Stratum.Studio.Services.Sessions;
using Stratum.Studio.Services.Theming;
using Stratum.Studio.Tests.Infrastructure;
using Stratum.Studio.ViewModels.Connection;
using Stratum.Studio.ViewModels.Keys;
using Stratum.Studio.ViewModels.Snapshots;
using Stratum.Studio.Views;

namespace Stratum.Studio.Tests.Views;

/// <summary>Regression tests for defects found in the review of the views, theme and shutdown path.</summary>
public sealed class ReviewRegressionTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Ticks_near_the_double_precision_limit_terminate_and_advance()
    {
        ulong start = 1UL << 53;
        Task<IReadOnlyList<ulong>> ticks = Task.Run(() => SequenceLine.Ticks(start, start + 6));

        IReadOnlyList<ulong> values = await ticks.WaitAsync(TimeSpan.FromSeconds(5), Token);

        Assert.Equal([start, start + 1, start + 2, start + 3, start + 4, start + 5, start + 6], values);
        Assert.InRange(SequenceLine.Ticks(0, ulong.MaxValue).Count, 1, 16);
        Assert.InRange(SequenceLine.Ticks(ulong.MaxValue - 3, ulong.MaxValue).Count, 1, 16);
    }

    [Fact]
    public Task Sequence_line_renders_huge_sequences_without_stalling() => Headless.RunAsync(() =>
    {
        ulong start = 1UL << 53;
        SequenceLine line = new()
        {
            Start = start,
            End = start + 6,
            Marks = [new SequenceLineMark("a", start + 2, false), new SequenceLineMark("visible", start + 6, true)],
        };

        using CapturedFrame frame = HeadlessCapture.Render(line, ThemeVariant.Light, 800, 140, "sequence-line-huge");

        Assert.Equal(800, frame.Size.Width);
    });

    [Fact]
    public Task Coincident_and_long_labels_never_overlap_or_overflow() => Headless.RunAsync(() =>
    {
        SequenceLine line = new()
        {
            Start = 1_000,
            End = 2_000,
            Marks =
            [
                new SequenceLineMark("first", 1_200, false),
                new SequenceLineMark("second", 1_200, false),
                new SequenceLineMark("third", 1_200, false),
                new SequenceLineMark(new string('x', 400), 1_210, false),
                new SequenceLineMark("near", 1_220, false),
                new SequenceLineMark("visible", 2_000, true),
            ],
        };

        using CapturedFrame frame = HeadlessCapture.Render(line, ThemeVariant.Light, 900, 140, "sequence-line-crowded", inspect: _ =>
        {
            IReadOnlyList<SequenceLineLabel> labels = line.LayoutLabels(line.Bounds.Width);
            SequenceLineLabel merged = Assert.Single(labels, static l => l.Name.Contains("first", StringComparison.Ordinal));
            Assert.Equal("first, second, third", merged.Name);
            List<SequenceLineLabel> drawn = [.. labels.Where(static l => l.Lane >= 0)];
            foreach (SequenceLineLabel label in drawn)
            {
                Assert.InRange(label.Bounds.Right, 0, line.Bounds.Width + 0.5);
                foreach (SequenceLineLabel other in drawn.Where(o => !ReferenceEquals(o, label) && o.Lane == label.Lane))
                {
                    Assert.False(label.Bounds.Intersects(other.Bounds), $"{label.Name} overlaps {other.Name}.");
                }
            }

            Assert.Contains("near · 1,220", ToolTip.GetTip(line) as string, StringComparison.Ordinal);
        });
    });

    [Fact]
    public async Task Shutdown_is_held_for_every_request_until_disposal_completes()
    {
        TaskCompletionSource disposal = new();
        int disposals = 0;
        List<int> exitCodes = [];
        ShutdownCoordinator coordinator = new(
            static _ => Task.FromResult(true),
            async () =>
            {
                disposals++;
                await disposal.Task;
            },
            exitCodes.Add);

        ShutdownRequestedEventArgs first = new();
        Task pending = coordinator.OnShutdownRequested(first);
        ShutdownRequestedEventArgs second = new();
        _ = coordinator.OnShutdownRequested(second);

        Assert.True(first.Cancel);
        Assert.True(second.Cancel);
        Assert.Equal(1, disposals);
        Assert.Empty(exitCodes);

        disposal.SetResult();
        await pending.WaitAsync(TimeSpan.FromSeconds(5), Token);

        Assert.Equal([0], exitCodes);
        ShutdownRequestedEventArgs after = new();
        await coordinator.OnShutdownRequested(after);
        Assert.False(after.Cancel);
        Assert.Equal(1, disposals);
    }

    [Fact]
    public async Task Failed_disposal_still_shuts_down_with_an_error_code()
    {
        List<int> exitCodes = [];
        ShutdownCoordinator coordinator = new(static _ => Task.FromResult(true), () => ValueTask.FromException(new IOException("disk gone")), exitCodes.Add);

        await coordinator.OnShutdownRequested(new ShutdownRequestedEventArgs()).WaitAsync(TimeSpan.FromSeconds(5), Token);

        Assert.Equal([1], exitCodes);
        Assert.IsType<IOException>(coordinator.DisposalError);
    }

    [Fact]
    public Task Fluent_system_colours_and_the_destructive_action_follow_the_tokens() => Headless.RunAsync(() =>
    {
        Application application = Application.Current!;
        foreach (ThemeVariant variant in new[] { ThemeVariant.Light, ThemeVariant.Dark })
        {
            Assert.Equal(Brush(application, "Brush.Accent", variant), Colour(application, "SystemAccentColor", variant));
            Assert.Equal(Brush(application, "Brush.Surface.App", variant), Colour(application, "SystemRegionColor", variant));
            Assert.Equal(Brush(application, "Brush.Text.Primary", variant), Colour(application, "SystemBaseHighColor", variant));
            Color destructive = Brush(application, "Brush.Action.Destructive", variant);
            Assert.Equal(Colour(application, "Color.Action.Destructive", variant), destructive);
            Assert.NotEqual(Brush(application, "Brush.State.Corruption", variant), destructive);
            Assert.True(Contrast(destructive, Brush(application, "Brush.Surface.Panel", variant)) >= 4.5, "Destructive text must stay readable on panels.");
        }

        Assert.NotEqual(Colour(application, "SystemAccentColor", ThemeVariant.Light), Colour(application, "SystemAccentColor", ThemeVariant.Dark));
    });

    [Fact]
    public Task Batch_failures_are_shown_and_deletes_are_batched_through_the_view() => Headless.RunAsync(async () =>
    {
        await using var environment = StudioEnvironment.Create();
        await environment.SeedAsync(Token);
        await environment.ReopenAsync(DatabaseOptionsModel.Default with { MaxBatchBytes = 4096, GroupCommitBytes = 4096, MetricsLabel = "telemetry" }, Token);
        await environment.Shell.InitializeAsync(Token);
        await environment.Navigation.NavigateAsync(PageKey.KeyExplorer, null, Token);
        KeyExplorerViewModel keys = environment.Page<KeyExplorerViewModel>();
        await keys.ScanCommand.ExecuteAsync(null);
        await StudioEnvironment.WaitUntilAsync(() => keys.Rows.Count > 0 && !keys.IsLoading, "the first page");

        ShellView view = new() { DataContext = environment.Shell };
        environment.Theme.Apply(ThemeChoice.Light);
        Window window = HeadlessCapture.Show(view, ThemeVariant.Light, 1440, 900, w => w.DataTemplates.Add(environment.Pages));
        try
        {
            KeyExplorerView page = view.GetVisualDescendants().OfType<KeyExplorerView>().Single();
            for (int i = 0; i < 12; i++)
            {
                KeyRowViewModel row = keys.Rows[i];
                keys.SelectedRow = row;
                await StudioEnvironment.WaitUntilAsync(() => keys.Editor.HasValue && keys.Editor.KeyText == row.KeyText, "the value");
                Click(page, "Add delete to batch");
            }

            Assert.Equal(12, keys.Batch.Operations.Count);
            Assert.All(keys.Batch.Operations, static o => Assert.True(o.IsDelete));

            ListBox batch = page.GetVisualDescendants().OfType<ListBox>().Single(static l => l.Name == "BatchList");
            window.UpdateLayout();
            Assert.IsType<VirtualizingStackPanel>(batch.ItemsPanelRoot);
            Assert.True(batch.Bounds.Height <= 132.5);
            batch.ScrollIntoView(keys.Batch.Operations[^1]);
            window.UpdateLayout();
            Assert.NotNull(batch.ContainerFromIndex(keys.Batch.Operations.Count - 1));

            KeyRowViewModel edited = keys.Rows[20];
            keys.SelectedRow = edited;
            await StudioEnvironment.WaitUntilAsync(() => keys.Editor.HasValue && keys.Editor.KeyText == edited.KeyText, "the value");
            Click(page, "Edit value");
            keys.Editor.EditText = new string('v', 6_000);
            Click(page, "Add put to batch");
            Click(page, "Apply batch");
            await StudioEnvironment.WaitUntilAsync(() => !keys.Batch.IsBusy && keys.Batch.ErrorMessage is not null, "the batch failure");
            window.UpdateLayout();

            TextBlock error = page.GetVisualDescendants().OfType<TextBlock>().Single(static t => t.Name == "BatchError");
            Assert.True(error.IsEffectivelyVisible);
            Assert.Equal(keys.Batch.ErrorMessage, error.Text);
            Assert.Equal(13, keys.Batch.Operations.Count);
            using CapturedFrame frame = HeadlessCapture.Capture(window, "review-batch-failure");
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task Write_errors_are_not_hidden_behind_edit_mode() => Headless.RunAsync(async () =>
    {
        await using var environment = StudioEnvironment.Create();
        await environment.SeedAsync(Token);
        await environment.Shell.InitializeAsync(Token);
        await environment.Navigation.NavigateAsync(PageKey.KeyExplorer, null, Token);

        using CapturedFrame frame = Render(environment, "light", 1440, 900, "review-write-error", view =>
        {
            KeyExplorerView page = view.GetVisualDescendants().OfType<KeyExplorerView>().Single();
            TextBlock error = page.GetVisualDescendants().OfType<TextBlock>().Single(static t => t.Name == "WriteError");
            Assert.False(environment.Page<KeyExplorerViewModel>().Editor.IsEditing);
            Assert.All(error.GetVisualAncestors().TakeWhile(a => a != page).OfType<Visual>(), static a => Assert.True(a.IsVisible));
        });
    });

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public Task Key_explorer_fits_the_minimum_window_size(string theme) => Headless.RunAsync(async () =>
    {
        await using var environment = StudioEnvironment.Create();
        await environment.SeedAsync(Token);
        await environment.Shell.InitializeAsync(Token);
        await environment.Navigation.NavigateAsync(PageKey.KeyExplorer, null, Token);
        KeyExplorerViewModel keys = environment.Page<KeyExplorerViewModel>();
        await keys.ScanCommand.ExecuteAsync(null);
        await StudioEnvironment.WaitUntilAsync(() => keys.Rows.Count > 0 && !keys.IsLoading, "the first page");
        keys.SelectedRow = keys.Rows[0];
        await StudioEnvironment.WaitUntilAsync(() => keys.Editor.HasValue, "the value");

        (int width, int height) = MinimumSize();
        using CapturedFrame frame = Render(environment, theme, width, height, "studio-key-explorer-min-" + theme, AssertNothingClipped);
    });

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public Task Snapshots_fit_the_minimum_window_size(string theme) => Headless.RunAsync(async () =>
    {
        await using var environment = StudioEnvironment.Create();
        await environment.SeedAsync(Token);
        await environment.Shell.InitializeAsync(Token);
        await environment.Navigation.NavigateAsync(PageKey.Snapshots, null, Token);
        SnapshotsViewModel snapshots = environment.Page<SnapshotsViewModel>();
        await StudioEnvironment.WaitUntilAsync(() => snapshots.Snapshots.Count == 2, "the snapshot rows");
        snapshots.Selected = snapshots.Snapshots[0];

        (int width, int height) = MinimumSize();
        using CapturedFrame frame = Render(environment, theme, width, height, "studio-snapshots-min-" + theme, AssertNothingClipped);
    });

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public Task Connection_fits_the_minimum_window_size_without_cutting_option_names(string theme) => Headless.RunAsync(async () =>
    {
        await using var environment = StudioEnvironment.Create();
        await environment.SeedAsync(Token);
        await environment.Session.CloseAsync(Token);
        await environment.Shell.InitializeAsync(Token);
        ConnectionViewModel connection = environment.Page<ConnectionViewModel>();
        connection.Mode = OpenMode.OpenExisting;

        (int width, int height) = MinimumSize();
        using CapturedFrame frame = Render(environment, theme, width, height, "studio-connection-min-" + theme, view =>
        {
            AssertNothingClipped(view);
            ConnectionView page = view.GetVisualDescendants().OfType<ConnectionView>().Single();
            ScrollViewer options = page.GetVisualDescendants().OfType<ScrollViewer>().First(static x => x.Content is ItemsControl);
            Assert.Equal(0, options.Offset.Y);
            List<DockPanel> labels = [.. page.GetVisualDescendants().OfType<DockPanel>().Where(static d => d.Name == "OptionLabel" && d.IsEffectivelyVisible)];
            Assert.NotEmpty(labels);
            foreach (DockPanel label in labels)
            {
                Panel editor = label.GetVisualParent()!.GetVisualChildren().OfType<Panel>().Single(static p => p.Name == "OptionEditor");
                TextBlock name = label.Children.OfType<TextBlock>().Single();
                Rect nameBounds = name.Bounds.Translate(label.Bounds.Position);
                Assert.True(nameBounds.Right <= editor.Bounds.Left, name.Text + " runs into its editor.");
                Assert.False(name.TextLayout.TextLines.Any(static l => l.HasCollapsed), name.Text + " is cut off.");
            }
        });
    });

    [Fact]
    public Task Segments_and_rows_draw_a_focus_ring() => Headless.RunAsync(async () =>
    {
        await using var environment = StudioEnvironment.Create();
        await environment.SeedAsync(Token);
        await environment.Session.CloseAsync(Token);
        await environment.Shell.InitializeAsync(Token);

        using CapturedFrame frame = Render(environment, "light", 1440, 900, "review-focus", view =>
        {
            ConnectionView page = view.GetVisualDescendants().OfType<ConnectionView>().Single();
            RadioButton segment = page.GetLogicalDescendants().OfType<RadioButton>().First();
            ListBoxItem recent = page.GetVisualDescendants().OfType<ListBoxItem>().First(static i => i.Theme is not null);
            ListBoxItem choice = page.GetVisualDescendants().OfType<ListBox>()
                .First(static l => l.ItemContainerTheme is not null && l.Classes.Count == 0 && l.Name is null)
                .GetVisualDescendants().OfType<ListBoxItem>().First();
            Assert.NotNull(segment.FocusAdorner);
            Assert.NotNull(recent.FocusAdorner);
            Assert.NotNull(choice.FocusAdorner);
            Assert.True(segment.Focus(NavigationMethod.Tab));
        });
    });

    private static void Click(Control root, string content)
    {
        Button button = root.GetVisualDescendants().OfType<Button>().Single(b => (b.Content as string) == content && b.IsEffectivelyVisible);
        Assert.True(button.IsEffectivelyEnabled, content + " is disabled.");
        TopLevel window = TopLevel.GetTopLevel(button) ?? throw new InvalidOperationException("The button is not shown.");
        Point center = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)
            ?? throw new InvalidOperationException("The button has no position.");
        window.MouseMove(center);
        window.MouseDown(center, MouseButton.Left);
        window.MouseUp(center, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    private static (int Width, int Height) MinimumSize()
    {
        MainWindow main = new();
        return ((int)main.MinWidth, (int)main.MinHeight);
    }

    private static void AssertNothingClipped(ShellView view)
    {
        Control page = view.GetVisualDescendants().OfType<ContentControl>().Single(static c => c.Name == "PageHost");
        foreach (Control control in page.GetVisualDescendants().OfType<Control>()
            .Where(static c => c is Button or TextBox or ComboBox or RadioButton && c.IsEffectivelyVisible && c.Bounds.Width > 0))
        {
            Control? container = control.GetVisualAncestors().OfType<Border>().FirstOrDefault(static b => b.Classes.Contains("panel")) ?? page;
            if (control.GetVisualAncestors().Any(static a => a is ScrollViewer s && s.Name == "HexScroller") || control.GetVisualAncestors().OfType<Popup>().Any())
            {
                continue;
            }

            Point? topLeft = control.TranslatePoint(default, container);
            Assert.NotNull(topLeft);
            double right = topLeft.Value.X + control.Bounds.Width;
            Assert.True(
                right <= container.Bounds.Width + 0.5,
                $"{control.GetType().Name} '{(control as ContentControl)?.Content ?? control.Name}' ends at {right:0} beyond {container.Bounds.Width:0}.");
        }
    }

    private static Color Brush(Application application, string key, ThemeVariant variant)
    {
        Assert.True(application.TryGetResource(key, variant, out object? value), key);
        return Assert.IsType<SolidColorBrush>(value, exactMatch: false).Color;
    }

    private static double Contrast(Color first, Color second)
    {
        static double Channel(byte value)
        {
            double c = value / 255.0;
            return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }

        static double Luminance(Color color) => (0.2126 * Channel(color.R)) + (0.7152 * Channel(color.G)) + (0.0722 * Channel(color.B));
        double a = Luminance(first);
        double b = Luminance(second);
        return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
    }

    private static Color Colour(Application application, string key, ThemeVariant variant)
    {
        Assert.True(application.TryGetResource(key, variant, out object? value), key);
        return Assert.IsType<Color>(value);
    }

    private static CapturedFrame Render(StudioEnvironment environment, string theme, int width, int height, string name, Action<ShellView> inspect)
    {
        environment.Theme.Apply(theme == "dark" ? ThemeChoice.Dark : ThemeChoice.Light);
        ShellView shell = new() { DataContext = environment.Shell };
        return HeadlessCapture.Render(
            shell,
            theme == "dark" ? ThemeVariant.Dark : ThemeVariant.Light,
            width,
            height,
            name,
            window => window.DataTemplates.Add(environment.Pages),
            _ => inspect(shell));
    }
}
