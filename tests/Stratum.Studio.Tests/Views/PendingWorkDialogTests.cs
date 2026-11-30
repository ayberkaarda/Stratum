using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Stratum.Studio.App;
using Stratum.Studio.Services.Navigation;
using Stratum.Studio.Services.Sessions;
using Stratum.Studio.Services.Theming;
using Stratum.Studio.Tests.Infrastructure;
using Stratum.Studio.ViewModels.Keys;
using Stratum.Studio.Views;

namespace Stratum.Studio.Tests.Views;

/// <summary>
/// The pending-batch confirmation dialog and the closing indicator: closing the database or quitting
/// with an unapplied batch asks first, and quitting shows the drain until the database is closed.
/// </summary>
public sealed class PendingWorkDialogTests
{
    public static TheoryData<string> Themes => new() { "light", "dark" };

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [MemberData(nameof(Themes))]
    public Task Closing_with_a_pending_batch_asks_and_honours_keep_and_discard(string theme) => Headless.RunAsync(async () =>
    {
        await using var environment = StudioEnvironment.Create();
        KeyExplorerViewModel keys = await PrepareBatchAsync(environment);
        var interaction = PendingWorkInteraction.For(environment.Session);
        ShellView view = new() { DataContext = environment.Shell };
        Window window = Show(environment, view, theme);
        try
        {
            Panel dialog = view.GetVisualDescendants().OfType<Panel>().Single(static p => p.Name == "PendingBatchDialog");
            Assert.False(dialog.IsVisible);

            Task close = environment.Shell.CloseDatabaseCommand.ExecuteAsync(null);
            await StudioEnvironment.WaitUntilAsync(() => interaction.ConfirmationPending, "the confirmation");
            window.UpdateLayout();
            Assert.True(dialog.IsEffectivelyVisible);
            using (CapturedFrame frame = HeadlessCapture.Capture(window, "studio-pending-batch-dialog-" + theme))
            {
                Assert.Equal(1440, frame.Size.Width);
            }

            Click(dialog, "Keep batch");
            await close.WaitAsync(TimeSpan.FromSeconds(10), Token);
            Assert.False(dialog.IsVisible);
            Assert.True(environment.Session.Status.IsOpen);
            Assert.Single(keys.Batch.Operations);

            Task again = environment.Shell.CloseDatabaseCommand.ExecuteAsync(null);
            await StudioEnvironment.WaitUntilAsync(() => interaction.ConfirmationPending, "the second confirmation");
            Click(dialog, "Discard batch");
            await again.WaitAsync(TimeSpan.FromSeconds(10), Token);
            await StudioEnvironment.WaitUntilAsync(() => environment.Session.Status.State == SessionState.Closed, "the close");
            Assert.False(dialog.IsVisible);
        }
        finally
        {
            window.Close();
        }
    });

    [Theory]
    [MemberData(nameof(Themes))]
    public Task Quitting_asks_about_the_batch_then_shows_the_drain_until_the_database_closed(string theme) => Headless.RunAsync(async () =>
    {
        await using var environment = StudioEnvironment.Create();
        await PrepareBatchAsync(environment);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        List<int> exitCodes = [];
        ShutdownCoordinator coordinator = new(
            PendingWorkInteraction.For(environment.Session).ConfirmAsync,
            async () =>
            {
                await release.Task;
                await environment.Session.CloseAsync(Token);
            },
            exitCodes.Add,
            environment.Session);
        environment.Theme.Apply(theme == "dark" ? ThemeChoice.Dark : ThemeChoice.Light);
        MainWindow window = new() { DataContext = environment.Shell, Shutdown = coordinator, Width = 1440, Height = 900 };
        window.RequestedThemeVariant = theme == "dark" ? ThemeVariant.Dark : ThemeVariant.Light;
        window.DataTemplates.Add(environment.Pages);
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            Panel dialog = window.GetVisualDescendants().OfType<Panel>().Single(static p => p.Name == "PendingBatchDialog");
            ClosingOverlay closing = window.GetVisualDescendants().OfType<ClosingOverlay>().Single();

            ShutdownRequestedEventArgs first = new();
            Task kept = coordinator.OnShutdownRequested(first);
            Assert.True(first.Cancel);
            await StudioEnvironment.WaitUntilAsync(() => dialog.IsVisible, "the quit confirmation");
            Click(dialog, "Keep batch");
            await kept.WaitAsync(TimeSpan.FromSeconds(10), Token);
            Assert.Empty(exitCodes);
            Assert.False(coordinator.IsClosing);
            Assert.True(environment.Session.Status.IsOpen);

            ShutdownRequestedEventArgs second = new();
            Task quitting = coordinator.OnShutdownRequested(second);
            Assert.True(second.Cancel);
            await StudioEnvironment.WaitUntilAsync(() => dialog.IsVisible, "the second quit confirmation");
            Click(dialog, "Discard batch");
            await StudioEnvironment.WaitUntilAsync(() => closing.IsVisible, "the closing indicator");
            Assert.False(window.GetVisualDescendants().OfType<ShellView>().Single().IsEffectivelyEnabled);
            await StudioEnvironment.WaitUntilAsync(
                () => window.FocusManager?.GetFocusedElement() is Visual focused && (ReferenceEquals(focused, closing) || closing.IsVisualAncestorOf(focused)),
                "focus inside the closing indicator");
            ShutdownRequestedEventArgs during = new();
            _ = coordinator.OnShutdownRequested(during);
            Assert.True(during.Cancel);
            window.UpdateLayout();
            using (CapturedFrame frame = HeadlessCapture.Capture(window, "studio-closing-" + theme))
            {
                Assert.Equal(1440, frame.Size.Width);
            }

            release.SetResult();
            await quitting.WaitAsync(TimeSpan.FromSeconds(20), Token);
            Assert.Equal([0], exitCodes);
            Assert.Equal(SessionState.Closed, environment.Session.Status.State);
            ShutdownRequestedEventArgs after = new();
            await coordinator.OnShutdownRequested(after);
            Assert.False(after.Cancel);
        }
        finally
        {
            window.Close();
        }
    });

    [Theory]
    [MemberData(nameof(Themes))]
    public Task Applying_the_batch_from_the_dialog_writes_it_and_continues_the_close(string theme) => Headless.RunAsync(async () =>
    {
        await using var environment = StudioEnvironment.Create();
        KeyExplorerViewModel keys = await PrepareBatchAsync(environment);
        string deletedKey = keys.Batch.Operations[0].KeyText;
        var interaction = PendingWorkInteraction.For(environment.Session);
        ShellView view = new() { DataContext = environment.Shell };
        Window window = Show(environment, view, theme);
        try
        {
            Panel dialog = view.GetVisualDescendants().OfType<Panel>().Single(static p => p.Name == "PendingBatchDialog");
            Task close = environment.Shell.CloseDatabaseCommand.ExecuteAsync(null);
            await StudioEnvironment.WaitUntilAsync(() => interaction.ConfirmationPending, "the confirmation");
            window.UpdateLayout();
            using (CapturedFrame frame = HeadlessCapture.Capture(window, "studio-pending-batch-apply-" + theme))
            {
                Assert.True(dialog.IsEffectivelyVisible);
            }

            Click(dialog, "Apply batch");
            await close.WaitAsync(TimeSpan.FromSeconds(10), Token);
            await StudioEnvironment.WaitUntilAsync(() => environment.Session.Status.State == SessionState.Closed, "the close after applying");
            Assert.False(dialog.IsVisible);
            Assert.Empty(keys.Batch.Operations);
            Assert.False(interaction.IsApplying);

            await environment.ReopenAsync(DatabaseOptionsModel.Default with { MetricsLabel = "telemetry" }, Token);
            await environment.Navigation.NavigateAsync(PageKey.KeyExplorer, null, Token);
            KeyExplorerViewModel reopened = environment.Page<KeyExplorerViewModel>();
            await reopened.ScanCommand.ExecuteAsync(null);
            await StudioEnvironment.WaitUntilAsync(() => reopened.Rows.Count > 0 && !reopened.IsLoading, "the first page after reopening");
            Assert.DoesNotContain(reopened.Rows, row => row.KeyText == deletedKey);
        }
        finally
        {
            window.Close();
        }
    });

    [Theory]
    [MemberData(nameof(Themes))]
    public Task A_failed_apply_from_snapshots_keeps_the_dialog_open_with_the_error(string theme) => Headless.RunAsync(async () =>
    {
        await using var environment = StudioEnvironment.Create();
        await environment.SeedAsync(Token);
        await environment.ReopenAsync(DatabaseOptionsModel.Default with { MaxBatchBytes = 4096, GroupCommitBytes = 4096, MetricsLabel = "telemetry" }, Token);
        await environment.Shell.InitializeAsync(Token);
        await environment.Navigation.NavigateAsync(PageKey.KeyExplorer, null, Token);
        KeyExplorerViewModel keys = environment.Page<KeyExplorerViewModel>();
        await keys.ScanCommand.ExecuteAsync(null);
        await StudioEnvironment.WaitUntilAsync(() => keys.Rows.Count > 0 && !keys.IsLoading, "the first page");
        KeyRowViewModel row = keys.Rows[5];
        keys.SelectedRow = row;
        await StudioEnvironment.WaitUntilAsync(() => keys.Editor.HasValue && keys.Editor.KeyText == row.KeyText, "the value");
        keys.Editor.EditCommand.Execute(null);
        keys.Editor.EditText = new string('v', 6_000);
        keys.Editor.AddPutToBatchCommand.Execute(null);
        Assert.Single(keys.Batch.Operations);
        await environment.Navigation.NavigateAsync(PageKey.Snapshots, null, Token);

        var interaction = PendingWorkInteraction.For(environment.Session);
        ShellView view = new() { DataContext = environment.Shell };
        Window window = Show(environment, view, theme);
        try
        {
            Assert.Single(view.GetVisualDescendants().OfType<SnapshotsView>());
            Panel dialog = view.GetVisualDescendants().OfType<Panel>().Single(static p => p.Name == "PendingBatchDialog");
            Task close = environment.Shell.CloseDatabaseCommand.ExecuteAsync(null);
            await StudioEnvironment.WaitUntilAsync(() => interaction.ConfirmationPending, "the confirmation");
            Click(dialog, "Apply batch");
            await StudioEnvironment.WaitUntilAsync(() => !interaction.IsApplying && interaction.ApplyError is not null, "the failed apply");
            window.UpdateLayout();

            Assert.True(dialog.IsEffectivelyVisible);
            Assert.False(close.IsCompleted);
            TextBlock error = dialog.GetVisualDescendants().OfType<TextBlock>().Single(static t => t.Name == "ApplyError");
            Assert.True(error.IsEffectivelyVisible);
            Assert.Equal(interaction.ApplyError, error.Text);
            Assert.Single(dialog.GetVisualDescendants().OfType<Button>(), static b => (b.Content as string) == "Retry apply");
            using (CapturedFrame frame = HeadlessCapture.Capture(window, "studio-pending-batch-apply-failed-" + theme))
            {
                Assert.True(environment.Session.Status.IsOpen);
            }

            Click(dialog, "Keep batch");
            await close.WaitAsync(TimeSpan.FromSeconds(10), Token);
            Assert.False(dialog.IsVisible);
            Assert.True(environment.Session.Status.IsOpen);
            Assert.Single(keys.Batch.Operations);
        }
        finally
        {
            window.Close();
        }
    });

    [Theory]
    [MemberData(nameof(Themes))]
    public Task The_dialog_takes_keyboard_focus_traps_tab_and_restores_focus(string theme) => Headless.RunAsync(async () =>
    {
        await using var environment = StudioEnvironment.Create();
        KeyExplorerViewModel keys = await PrepareBatchAsync(environment);
        var interaction = PendingWorkInteraction.For(environment.Session);
        ShellView view = new() { DataContext = environment.Shell };
        Window window = Show(environment, view, theme);
        try
        {
            Panel dialog = view.GetVisualDescendants().OfType<Panel>().Single(static p => p.Name == "PendingBatchDialog");
            Grid content = view.GetVisualDescendants().OfType<Grid>().Single(static g => g.Name == "ShellContent");
            Button toggle = view.GetVisualDescendants().OfType<Button>().Single(static b => b.Name == "ThemeToggle");
            Assert.True(toggle.Focus(NavigationMethod.Tab));

            Task close = environment.Shell.CloseDatabaseCommand.ExecuteAsync(null);
            await StudioEnvironment.WaitUntilAsync(() => interaction.ConfirmationPending, "the confirmation");
            await StudioEnvironment.WaitUntilAsync(() => Focused(window) is Button { Content: "Keep batch" }, "focus on Keep");
            Assert.False(content.IsEffectivelyEnabled);

            for (int i = 0; i < 7; i++)
            {
                Press(window, Key.Tab, PhysicalKey.Tab);
                Assert.True(Focused(window) is Visual visual && dialog.IsVisualAncestorOf(visual), "Tab left the dialog.");
            }

            Press(window, Key.Escape, PhysicalKey.Escape);
            await close.WaitAsync(TimeSpan.FromSeconds(10), Token);
            await StudioEnvironment.WaitUntilAsync(() => ReferenceEquals(Focused(window), toggle), "focus back on the theme toggle");
            Assert.False(dialog.IsVisible);
            Assert.True(content.IsEffectivelyEnabled);
            Assert.True(environment.Session.Status.IsOpen);

            Task again = environment.Shell.CloseDatabaseCommand.ExecuteAsync(null);
            await StudioEnvironment.WaitUntilAsync(() => Focused(window) is Button { Content: "Keep batch" }, "focus on Keep again");
            Press(window, Key.Tab, PhysicalKey.Tab);
            Assert.True(Focused(window) is Button { Content: "Apply batch" });
            Press(window, Key.Space, PhysicalKey.Space, " ");
            await again.WaitAsync(TimeSpan.FromSeconds(10), Token);
            await StudioEnvironment.WaitUntilAsync(() => environment.Session.Status.State == SessionState.Closed, "the close after applying");
            Assert.Empty(keys.Batch.Operations);
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task Quitting_while_another_confirmation_is_open_does_not_block_later_quits() => Headless.RunAsync(async () =>
    {
        await using var environment = StudioEnvironment.Create();
        await PrepareBatchAsync(environment);
        var interaction = PendingWorkInteraction.For(environment.Session);
        List<int> exitCodes = [];
        ShutdownCoordinator coordinator = new(
            interaction.ConfirmAsync,
            async () => await environment.Session.CloseAsync(Token),
            exitCodes.Add,
            environment.Session);
        ShellView view = new() { DataContext = environment.Shell };
        Window window = Show(environment, view, "light");
        try
        {
            Panel dialog = view.GetVisualDescendants().OfType<Panel>().Single(static p => p.Name == "PendingBatchDialog");
            Task close = environment.Shell.CloseDatabaseCommand.ExecuteAsync(null);
            await StudioEnvironment.WaitUntilAsync(() => interaction.ConfirmationPending, "the close confirmation");

            ShutdownRequestedEventArgs duringClose = new();
            Task ignored = coordinator.OnShutdownRequested(duringClose);
            Assert.True(duringClose.Cancel);
            await ignored.WaitAsync(TimeSpan.FromSeconds(5), Token);
            Click(dialog, "Keep batch");
            await close.WaitAsync(TimeSpan.FromSeconds(10), Token);

            ShutdownRequestedEventArgs first = new();
            Task kept = coordinator.OnShutdownRequested(first);
            Assert.True(first.Cancel);
            await StudioEnvironment.WaitUntilAsync(() => interaction.ConfirmationPending, "the first quit confirmation");
            Click(dialog, "Keep batch");
            await kept.WaitAsync(TimeSpan.FromSeconds(10), Token);
            Assert.Empty(exitCodes);

            ShutdownRequestedEventArgs second = new();
            Task quitting = coordinator.OnShutdownRequested(second);
            Assert.True(second.Cancel);
            await StudioEnvironment.WaitUntilAsync(() => interaction.ConfirmationPending, "the second quit confirmation");
            Click(dialog, "Discard batch");
            await quitting.WaitAsync(TimeSpan.FromSeconds(20), Token);
            Assert.Equal([0], exitCodes);
            Assert.Equal(SessionState.Closed, environment.Session.Status.State);
        }
        finally
        {
            window.Close();
        }
    });

    private static async Task<KeyExplorerViewModel> PrepareBatchAsync(StudioEnvironment environment)
    {
        await environment.SeedAsync(Token);
        await environment.Shell.InitializeAsync(Token);
        await environment.Navigation.NavigateAsync(PageKey.KeyExplorer, null, Token);
        KeyExplorerViewModel keys = environment.Page<KeyExplorerViewModel>();
        await keys.ScanCommand.ExecuteAsync(null);
        await StudioEnvironment.WaitUntilAsync(() => keys.Rows.Count > 0 && !keys.IsLoading, "the first page");
        KeyRowViewModel row = keys.Rows[3];
        keys.SelectedRow = row;
        await StudioEnvironment.WaitUntilAsync(() => keys.Editor.HasValue && keys.Editor.KeyText == row.KeyText, "the value");
        keys.Editor.AddDeleteToBatchCommand.Execute(null);
        Assert.Single(keys.Batch.Operations);
        return keys;
    }

    private static Window Show(StudioEnvironment environment, ShellView view, string theme)
    {
        environment.Theme.Apply(theme == "dark" ? ThemeChoice.Dark : ThemeChoice.Light);
        return HeadlessCapture.Show(
            view,
            theme == "dark" ? ThemeVariant.Dark : ThemeVariant.Light,
            1440,
            900,
            window => window.DataTemplates.Add(environment.Pages));
    }

    private static IInputElement? Focused(TopLevel window) => window.FocusManager?.GetFocusedElement();

    private static void Press(TopLevel window, Key key, PhysicalKey physical, string? text = null)
    {
        window.KeyPress(key, RawInputModifiers.None, physical, text);
        window.KeyRelease(key, RawInputModifiers.None, physical, text);
        Dispatcher.UIThread.RunJobs();
    }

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
}
