namespace Stratum.Studio.Services.Navigation;

/// <summary>
/// View-model-first navigation between sections. Members are used on the UI thread; the shell renders
/// <see cref="CurrentPage"/> through the page data templates.
/// </summary>
internal interface INavigationService
{
    /// <summary>Gets the current section view model, or <see langword="null"/> before the first navigation.</summary>
    PageViewModel? CurrentPage { get; }

    /// <summary>Raised after <see cref="CurrentPage"/> changed.</summary>
    event EventHandler? Navigated;

    /// <summary>Raised when the result of <see cref="CanNavigate"/> may have changed for any section.</summary>
    event EventHandler? AvailabilityChanged;

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="key"/> is registered and, for sections that
    /// require a session, a database is open.
    /// </summary>
    bool CanNavigate(PageKey key);

    /// <summary>
    /// Shows <paramref name="key"/>, passing <paramref name="parameter"/> to the section. Returns
    /// <see langword="false"/> without changing the current page when the section is unavailable.
    /// </summary>
    Task<bool> NavigateAsync(PageKey key, object? parameter = null, CancellationToken cancellationToken = default);
}
