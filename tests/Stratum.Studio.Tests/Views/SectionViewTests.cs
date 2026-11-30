using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Stratum.Studio.Controls;
using Stratum.Studio.Services.Keys;
using Stratum.Studio.Services.Navigation;
using Stratum.Studio.Services.Theming;
using Stratum.Studio.Tests.Infrastructure;
using Stratum.Studio.ViewModels.Connection;
using Stratum.Studio.ViewModels.Keys;
using Stratum.Studio.ViewModels.Snapshots;
using Stratum.Studio.Views;

namespace Stratum.Studio.Tests.Views;

/// <summary>
/// Renders the 6A sections inside the shell over a real database in both themes, checks that every
/// binding resolves, and saves the frames under artifacts/studio-screens for visual review.
/// </summary>
public sealed class SectionViewTests
{
    private const int Width = 1440;
    private const int Height = 900;

    public static TheoryData<string> Themes => new() { "light", "dark" };

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [MemberData(nameof(Themes))]
    public Task Key_explorer_renders_a_page_of_keys_and_the_value_editor(string theme) => Headless.RunAsync(async () =>
    {
        await using var environment = StudioEnvironment.Create();
        await environment.SeedAsync(Token);
        await environment.Shell.InitializeAsync(Token);
        await environment.Navigation.NavigateAsync(PageKey.KeyExplorer, null, Token);
        KeyExplorerViewModel keys = environment.Page<KeyExplorerViewModel>();
        keys.LowerBoundText = "evt/2026-11-14T03:00:00Z";
        keys.UpperBoundText = "evt/2026-11-14T04:00:00Z";
        await keys.ScanCommand.ExecuteAsync(null);
        await StudioEnvironment.WaitUntilAsync(() => keys.Rows.Count > 0 && !keys.IsLoading, "the first page");
        await keys.NextPageCommand.ExecuteAsync(null);
        await StudioEnvironment.WaitUntilAsync(() => keys.Rows.Count > 0 && !keys.IsLoading, "the second page");
        await SelectRowAsync(keys, 14);
        keys.Editor.AddPutToBatchCommand.Execute(null);
        await SelectRowAsync(keys, 3);
        keys.Editor.AddDeleteToBatchCommand.Execute(null);
        await SelectRowAsync(keys, 8);

        using BindingErrorSink.Scope errors = BindingErrorSink.Capture();
        using CapturedFrame frame = Render(environment, theme, "studio-key-explorer-" + theme, view =>
        {
            KeyExplorerView page = Assert.Single(view.GetVisualDescendants().OfType<KeyExplorerView>());
            ListBox list = page.GetVisualDescendants().OfType<ListBox>().Single(static l => l.Name == "KeyList");
            Assert.IsType<VirtualizingStackPanel>(list.ItemsPanelRoot);
            Assert.True(list.GetRealizedContainers().Count() < keys.Rows.Count);
            TextBlock struck = page.GetVisualDescendants().OfType<TextBlock>().Single(static t => t.Classes.Contains("tombstone"));
            Assert.Equal(TextDecorations.Strikethrough, struck.TextDecorations);
        });

        errors.AssertNone();
        Assert.Equal(2, keys.Batch.Operations.Count);
    });

    [Theory]
    [MemberData(nameof(Themes))]
    public Task Snapshots_render_the_sequence_line_and_the_selected_snapshot(string theme) => Headless.RunAsync(async () =>
    {
        await using var environment = StudioEnvironment.Create();
        await environment.SeedAsync(Token);
        await environment.Shell.InitializeAsync(Token);
        await environment.Navigation.NavigateAsync(PageKey.Snapshots, null, Token);
        SnapshotsViewModel snapshots = environment.Page<SnapshotsViewModel>();
        await StudioEnvironment.WaitUntilAsync(() => snapshots.Snapshots.Count == 2 && snapshots.SequenceLine.Marks.Count >= 2, "the snapshot rows");
        snapshots.NewLabel = "pre-migration";
        snapshots.Selected = snapshots.Snapshots[0];
        await StudioEnvironment.WaitUntilAsync(() => snapshots.ReleaseImpactText is not null, "the selection details");

        using BindingErrorSink.Scope errors = BindingErrorSink.Capture();
        using CapturedFrame frame = Render(environment, theme, "studio-snapshots-" + theme, view =>
        {
            SequenceLine line = Assert.Single(view.GetVisualDescendants().OfType<SequenceLine>());
            Assert.Equal(snapshots.SequenceLine.Marks.Count, line.Marks!.Count);
            Assert.True(line.End > line.Start);
        });

        errors.AssertNone();
    });

    [Theory]
    [MemberData(nameof(Themes))]
    public Task Connection_renders_recent_databases_and_the_options_editor(string theme) => Headless.RunAsync(async () =>
    {
        await using var environment = StudioEnvironment.Create();
        await environment.SeedAsync(Token);
        await environment.Session.CloseAsync(Token);
        await environment.Shell.InitializeAsync(Token);
        await environment.Navigation.NavigateAsync(PageKey.Connection, null, Token);
        ConnectionViewModel connection = environment.Page<ConnectionViewModel>();
        await StudioEnvironment.WaitUntilAsync(() => connection.RecentDatabases.Any(r => r.DirectoryPath == environment.DatabasePath), "the recent entry");
        connection.SelectedRecent = connection.RecentDatabases.First(r => r.DirectoryPath == environment.DatabasePath);
        await StudioEnvironment.WaitUntilAsync(() => connection.Probe is not null && !connection.IsProbing, "the directory probe");
        Field(connection, "BloomBitsPerKey").Text = "12";
        Field(connection, "BlockCacheBytes").Text = "256 MiB";
        Field(connection, "BlockCacheShards").Text = "12";

        using BindingErrorSink.Scope errors = BindingErrorSink.Capture();
        using CapturedFrame frame = Render(environment, theme, "studio-connection-" + theme, view =>
        {
            ConnectionView page = Assert.Single(view.GetVisualDescendants().OfType<ConnectionView>());
            Assert.Contains(page.GetVisualDescendants().OfType<TextBox>(), static box => DataValidationErrors.GetHasErrors(box));
            foreach (TextBlock name in page.GetVisualDescendants().OfType<TextBlock>())
            {
                if (name.DataContext is OptionFieldViewModel field && name.Text == field.Name && name.IsEffectivelyVisible)
                {
                    Assert.False(name.TextLayout.TextLines.Any(static l => l.HasCollapsed), name.Text + " is cut off.");
                }
            }
        });

        errors.AssertNone();
        Assert.False(connection.OpenCommand.CanExecute(null));
    });

    [Fact]
    public Task Segmented_choices_and_tabs_write_back_to_the_view_model() => Headless.RunAsync(async () =>
    {
        await using var environment = StudioEnvironment.Create();
        await environment.SeedAsync(Token);
        await environment.Shell.InitializeAsync(Token);
        await environment.Navigation.NavigateAsync(PageKey.KeyExplorer, null, Token);
        KeyExplorerViewModel keys = environment.Page<KeyExplorerViewModel>();
        await keys.ScanCommand.ExecuteAsync(null);
        await StudioEnvironment.WaitUntilAsync(() => keys.Rows.Count > 0 && !keys.IsLoading, "the first page");
        await SelectRowAsync(keys, 0);

        using CapturedFrame frame = Render(environment, "light", "studio-key-explorer-interaction", view =>
        {
            KeyExplorerView page = Assert.Single(view.GetVisualDescendants().OfType<KeyExplorerView>());
            RadioButton prefix = Radio(page, "Prefix");
            prefix.IsChecked = true;
            Assert.Equal(KeyScanMode.Prefix, keys.ScanMode);

            RadioButton json = Radio(page, "JSON");
            json.IsChecked = true;
            Assert.Equal(ValueView.Json, keys.Editor.View);

            keys.Editor.View = ValueView.HexDump;
            Assert.True(Radio(page, "Hex dump").IsChecked);
            Assert.False(json.IsChecked);
        });
    });

    private static RadioButton Radio(Control root, string content) =>
        root.GetLogicalDescendants().OfType<RadioButton>().Single(r => (r.Content as string) == content);

    private static async Task SelectRowAsync(KeyExplorerViewModel keys, int index)
    {
        KeyRowViewModel row = keys.Rows[index];
        keys.SelectedRow = row;
        await StudioEnvironment.WaitUntilAsync(() => keys.Editor.HasValue && keys.Editor.KeyText == row.KeyText, "the selected value");
    }

    private static OptionFieldViewModel Field(ConnectionViewModel connection, string name) =>
        connection.Options.Groups.SelectMany(static g => g.Fields).Single(f => f.Name == name);

    private static CapturedFrame Render(StudioEnvironment environment, string theme, string name, Action<ShellView> inspect)
    {
        environment.Theme.Apply(theme == "dark" ? ThemeChoice.Dark : ThemeChoice.Light);
        ShellView shell = new() { DataContext = environment.Shell };
        return HeadlessCapture.Render(
            shell,
            theme == "dark" ? ThemeVariant.Dark : ThemeVariant.Light,
            Width,
            Height,
            name,
            window => window.DataTemplates.Add(environment.Pages),
            _ => inspect(shell));
    }
}
