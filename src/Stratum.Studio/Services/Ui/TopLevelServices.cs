using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;

namespace Stratum.Studio.Services.Ui;

/// <summary>The platform dialogs and clipboard as raw operations, without cancellation handling.</summary>
internal interface IDialogHost
{
    /// <summary>Shows the folder dialog; returns the local path or null.</summary>
    Task<string?> PickFolderAsync(string title);

    /// <summary>Shows the open-file dialog; returns the local path or null.</summary>
    Task<string?> PickFileAsync(string title, IReadOnlyList<FileFilter> filters);

    /// <summary>Shows the save dialog; returns a function that opens the chosen file for writing, or null.</summary>
    Task<Func<Task<Stream>>?> PickSaveTargetAsync(string title, string suggestedName, FileFilter filter);

    /// <summary>Places <paramref name="text"/> on the clipboard.</summary>
    Task SetClipboardTextAsync(string text);
}

/// <summary>
/// Folder and file dialogs and the clipboard of the main window. The window is looked up on each call,
/// so the services can be created before the window exists. Cancellation is honoured while a dialog is
/// open: a result chosen after the token was canceled is discarded, a canceled save never opens its
/// destination, and a stream opened as cancellation arrives is disposed.
/// </summary>
internal sealed class TopLevelServices : IFolderPicker, IFilePicker, IFileSaver, IClipboardService
{
    private readonly IDialogHost _host;

    /// <summary>Creates the services over the top level returned by <paramref name="topLevel"/>.</summary>
    public TopLevelServices(Func<TopLevel?> topLevel)
    {
        ArgumentNullException.ThrowIfNull(topLevel);
        _host = new WindowDialogHost(topLevel);
    }

    /// <summary>Creates the services over <paramref name="host"/>; used by tests.</summary>
    internal TopLevelServices(IDialogHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        _host = host;
    }

    /// <inheritdoc />
    public async Task<string?> PickFolderAsync(string title, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string? path = await _host.PickFolderAsync(title);
        cancellationToken.ThrowIfCancellationRequested();
        return path;
    }

    /// <inheritdoc />
    public async Task<string?> PickFileAsync(string title, IReadOnlyList<FileFilter> filters, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filters);
        cancellationToken.ThrowIfCancellationRequested();
        string? path = await _host.PickFileAsync(title, filters);
        cancellationToken.ThrowIfCancellationRequested();
        return path;
    }

    /// <inheritdoc />
    public async Task<Stream?> CreateAsync(string title, string suggestedName, FileFilter filter, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        cancellationToken.ThrowIfCancellationRequested();
        Func<Task<Stream>>? open = await _host.PickSaveTargetAsync(title, suggestedName, filter);

        // Canceled while the dialog was open: the chosen destination is never opened.
        cancellationToken.ThrowIfCancellationRequested();
        if (open is null)
        {
            return null;
        }

        Stream stream = await open();
        if (cancellationToken.IsCancellationRequested)
        {
            await stream.DisposeAsync();
            cancellationToken.ThrowIfCancellationRequested();
        }

        return stream;
    }

    /// <inheritdoc />
    public async Task SetTextAsync(string text, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        cancellationToken.ThrowIfCancellationRequested();
        await _host.SetClipboardTextAsync(text);
    }

    /// <summary>Dialogs and clipboard of the main window, looked up on each call.</summary>
    private sealed class WindowDialogHost(Func<TopLevel?> topLevel) : IDialogHost
    {
        public async Task<string?> PickFolderAsync(string title)
        {
            IReadOnlyList<IStorageFolder> folders = await Window().StorageProvider.OpenFolderPickerAsync(
                new FolderPickerOpenOptions { Title = title, AllowMultiple = false });
            return folders.Count == 0 ? null : folders[0].TryGetLocalPath();
        }

        public async Task<string?> PickFileAsync(string title, IReadOnlyList<FileFilter> filters)
        {
            IReadOnlyList<IStorageFile> files = await Window().StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = title,
                AllowMultiple = false,
                FileTypeFilter = [.. filters.Select(static filter => new FilePickerFileType(filter.Name) { Patterns = [.. filter.Patterns] })],
            });
            return files.Count == 0 ? null : files[0].TryGetLocalPath();
        }

        public async Task<Func<Task<Stream>>?> PickSaveTargetAsync(string title, string suggestedName, FileFilter filter)
        {
            IStorageFile? file = await Window().StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = title,
                SuggestedFileName = suggestedName,
                FileTypeChoices = [new FilePickerFileType(filter.Name) { Patterns = [.. filter.Patterns] }],
            });
            return file is null ? null : file.OpenWriteAsync;
        }

        public async Task SetClipboardTextAsync(string text)
        {
            IClipboard clipboard = Window().Clipboard ?? throw new InvalidOperationException("The clipboard is not available.");
            await clipboard.SetTextAsync(text);
        }

        private TopLevel Window() => topLevel() ?? throw new InvalidOperationException("The main window is not available.");
    }
}
