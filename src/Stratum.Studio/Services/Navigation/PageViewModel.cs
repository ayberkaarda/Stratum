using CommunityToolkit.Mvvm.ComponentModel;

namespace Stratum.Studio.Services.Navigation;

/// <summary>
/// Base class of every section view model. The navigation service keeps one instance per section
/// while it is reachable, calls <see cref="OnNavigatedToAsync"/> each time the section is shown and
/// <see cref="OnNavigatedFromAsync"/> when another section replaces it. A section that holds engine
/// resources (iterators, inspectors) releases them in <see cref="OnNavigatedFromAsync"/>; a section
/// that requires a session and implements <see cref="IAsyncDisposable"/> is disposed when the
/// session closes.
/// </summary>
internal abstract class PageViewModel : ObservableObject
{
    /// <summary>Creates the view model of <paramref name="key"/>.</summary>
    protected PageViewModel(PageKey key)
    {
        Descriptor = PageCatalog.Get(key);
    }

    /// <summary>Gets the static description of the section.</summary>
    public PageDescriptor Descriptor { get; }

    /// <summary>Gets the section.</summary>
    public PageKey Key => Descriptor.Key;

    /// <summary>Gets the page title.</summary>
    public string Title => Descriptor.Title;

    /// <summary>
    /// Called after the section became the current page. <paramref name="parameter"/> is the value
    /// passed to <see cref="INavigationService.NavigateAsync"/>, for example a snapshot to bind to.
    /// </summary>
    public virtual Task OnNavigatedToAsync(object? parameter, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Called before another section replaces this one.</summary>
    public virtual Task OnNavigatedFromAsync() => Task.CompletedTask;
}
