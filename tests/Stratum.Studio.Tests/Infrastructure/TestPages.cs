using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Layout;
using Stratum.Studio.Services.Navigation;

namespace Stratum.Studio.Tests.Infrastructure;

/// <summary>Section view model used to exercise navigation; it records its lifecycle calls.</summary>
internal abstract class TestPage(PageKey key) : PageViewModel(key), IAsyncDisposable
{
    public List<string> Calls { get; } = [];

    public object? LastParameter { get; private set; }

    public bool IsDisposed { get; private set; }

    public override Task OnNavigatedToAsync(object? parameter, CancellationToken cancellationToken)
    {
        LastParameter = parameter;
        Calls.Add("to");
        return Task.CompletedTask;
    }

    public override Task OnNavigatedFromAsync()
    {
        Calls.Add("from");
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        IsDisposed = true;
        return ValueTask.CompletedTask;
    }
}

internal sealed class TestConnectionPage() : TestPage(PageKey.Connection);

internal sealed class TestKeyExplorerPage() : TestPage(PageKey.KeyExplorer);

internal sealed class TestSnapshotsPage() : TestPage(PageKey.Snapshots);

internal sealed class TestSstInspectorPage() : TestPage(PageKey.SstInspector);

/// <summary>
/// View for the test sections: a page title and an empty panel, laid out like a Studio section so
/// rendered shells show a realistic content area.
/// </summary>
internal sealed class TestPageView : UserControl
{
    public TestPageView()
    {
        TextBlock title = new() { VerticalAlignment = VerticalAlignment.Center };
        title.Classes.Add("title");
        title.Bind(TextBlock.TextProperty, new Binding(nameof(PageViewModel.Title)));

        TextBlock caption = new() { Text = "Section host", VerticalAlignment = VerticalAlignment.Center };
        caption.Classes.Add("caption");

        StackPanel header = new() { Orientation = Orientation.Horizontal, Spacing = 12, Height = 30 };
        header.Children.Add(title);
        header.Children.Add(caption);

        Border panel = new();
        panel.Classes.Add("panel");

        DockPanel root = new() { LastChildFill = true };
        DockPanel.SetDock(header, Dock.Top);
        header.Margin = new Avalonia.Thickness(0, 0, 0, 12);
        root.Children.Add(header);
        root.Children.Add(panel);
        Content = root;
    }
}
