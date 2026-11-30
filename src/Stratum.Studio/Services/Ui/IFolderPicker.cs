namespace Stratum.Studio.Services.Ui;

/// <summary>Lets the user choose a directory.</summary>
internal interface IFolderPicker
{
    /// <summary>Shows the folder picker; returns the local path, or <see langword="null"/> when canceled.</summary>
    Task<string?> PickFolderAsync(string title, CancellationToken cancellationToken = default);
}
