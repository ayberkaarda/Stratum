namespace Stratum.Studio.Services.Ui;

/// <summary>A named group of file name patterns offered by the file dialogs.</summary>
/// <param name="Name">Name shown in the dialog, for example <c>SSTable</c>.</param>
/// <param name="Patterns">Glob patterns, for example <c>*.sst</c> or <c>MANIFEST-*</c>.</param>
internal sealed record FileFilter(string Name, IReadOnlyList<string> Patterns);

/// <summary>Lets the user choose an existing file.</summary>
internal interface IFilePicker
{
    /// <summary>Shows the open-file dialog; returns the local path, or <see langword="null"/> when canceled.</summary>
    Task<string?> PickFileAsync(string title, IReadOnlyList<FileFilter> filters, CancellationToken cancellationToken = default);
}
