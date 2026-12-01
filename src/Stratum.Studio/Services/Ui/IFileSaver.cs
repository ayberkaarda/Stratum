namespace Stratum.Studio.Services.Ui;

/// <summary>Lets the user choose where to save a file.</summary>
internal interface IFileSaver
{
    /// <summary>
    /// Shows the save dialog and opens the chosen file for writing; returns <see langword="null"/> when
    /// canceled. The caller disposes the stream.
    /// </summary>
    Task<Stream?> CreateAsync(string title, string suggestedName, FileFilter filter, CancellationToken cancellationToken = default);
}
