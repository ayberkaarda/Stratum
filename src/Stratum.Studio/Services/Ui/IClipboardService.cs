namespace Stratum.Studio.Services.Ui;

/// <summary>Writes text to the system clipboard.</summary>
internal interface IClipboardService
{
    /// <summary>Replaces the clipboard content with <paramref name="text"/>.</summary>
    Task SetTextAsync(string text, CancellationToken cancellationToken = default);
}
