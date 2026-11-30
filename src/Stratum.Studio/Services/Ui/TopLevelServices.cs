using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;

namespace Stratum.Studio.Services.Ui;

/// <summary>
/// Folder picker and clipboard of the main window. The window is looked up on each call, so the
/// services can be created before the window exists.
/// </summary>
internal sealed class TopLevelServices : IFolderPicker, IClipboardService
{
    private readonly Func<TopLevel?> _topLevel;

    /// <summary>Creates the services over the top level returned by <paramref name="topLevel"/>.</summary>
    public TopLevelServices(Func<TopLevel?> topLevel)
    {
        ArgumentNullException.ThrowIfNull(topLevel);
        _topLevel = topLevel;
    }

    /// <inheritdoc />
    public async Task<string?> PickFolderAsync(string title, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        TopLevel topLevel = _topLevel() ?? throw new InvalidOperationException("The main window is not available.");
        IReadOnlyList<IStorageFolder> folders = await topLevel.StorageProvider.OpenFolderPickerAsync(
            new FolderPickerOpenOptions { Title = title, AllowMultiple = false });
        return folders.Count == 0 ? null : folders[0].TryGetLocalPath();
    }

    /// <inheritdoc />
    public async Task SetTextAsync(string text, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        cancellationToken.ThrowIfCancellationRequested();
        TopLevel topLevel = _topLevel() ?? throw new InvalidOperationException("The main window is not available.");
        IClipboard clipboard = topLevel.Clipboard ?? throw new InvalidOperationException("The clipboard is not available.");
        await clipboard.SetTextAsync(text);
    }
}
