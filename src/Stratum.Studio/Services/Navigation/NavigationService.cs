using Stratum.Studio.Services.Sessions;

namespace Stratum.Studio.Services.Navigation;

/// <summary>
/// <see cref="INavigationService"/> that keeps one view model per section. Sections that require a
/// session become unavailable when the session leaves <see cref="SessionState.Open"/>: their view
/// models are dropped (and disposed when they own resources), and a current page of that kind is
/// replaced by the connection section.
/// </summary>
internal sealed class NavigationService : INavigationService, IDisposable
{
    private readonly IPageFactory _pages;
    private readonly IDatabaseSession _session;
    private readonly Dictionary<PageKey, PageViewModel> _instances = [];
    private bool _sessionOpen;

    /// <summary>Creates the service.</summary>
    public NavigationService(IPageFactory pages, IDatabaseSession session)
    {
        ArgumentNullException.ThrowIfNull(pages);
        ArgumentNullException.ThrowIfNull(session);
        _pages = pages;
        _session = session;
        _sessionOpen = session.Status.IsOpen;
        _session.StatusChanged += OnSessionStatusChanged;
    }

    /// <inheritdoc />
    public PageViewModel? CurrentPage { get; private set; }

    /// <inheritdoc />
    public event EventHandler? Navigated;

    /// <inheritdoc />
    public event EventHandler? AvailabilityChanged;

    /// <inheritdoc />
    public bool CanNavigate(PageKey key)
    {
        if (!_pages.IsRegistered(key))
        {
            return false;
        }

        return !PageCatalog.Get(key).RequiresSession || _session.Status.IsOpen;
    }

    /// <inheritdoc />
    public async Task<bool> NavigateAsync(PageKey key, object? parameter = null, CancellationToken cancellationToken = default)
    {
        if (!CanNavigate(key))
        {
            return false;
        }

        PageViewModel? previous = CurrentPage;
        if (previous is not null && previous.Key != key)
        {
            await previous.OnNavigatedFromAsync();
        }

        if (!_instances.TryGetValue(key, out PageViewModel? page))
        {
            page = _pages.Create(key);
            _instances.Add(key, page);
        }

        if (!ReferenceEquals(previous, page))
        {
            CurrentPage = page;
            Navigated?.Invoke(this, EventArgs.Empty);
        }

        await page.OnNavigatedToAsync(parameter, cancellationToken);
        DismissError();
        return true;
    }

    /// <inheritdoc />
    public void Dispose() => _session.StatusChanged -= OnSessionStatusChanged;

    public string? ErrorMessage { get; private set; }
    public void DismissError() { ErrorMessage = null; AvailabilityChanged?.Invoke(this, EventArgs.Empty); }
    public Task ReleaseTask { get; private set; } = Task.CompletedTask;

    private void OnSessionStatusChanged(object? sender, EventArgs e)
    {
        bool open = _session.Status.IsOpen;
        if (open == _sessionOpen) { return; }
        _sessionOpen = open;
        if (!open)
        {
            // Detach exactly this generation before any await can allow a reopen.
            PageViewModel[] released = _instances.Values.Where(page => page.Descriptor.RequiresSession).ToArray();
            foreach (PageViewModel page in released) { _instances.Remove(page.Key); }
            PageViewModel? current = CurrentPage;
            if (current?.Descriptor.RequiresSession == true)
            {
                CurrentPage = null;
                if (_pages.IsRegistered(PageKey.Connection))
                {
                    if (!_instances.TryGetValue(PageKey.Connection, out PageViewModel? connection))
                    {
                        connection = _pages.Create(PageKey.Connection);
                        _instances.Add(PageKey.Connection, connection);
                    }
                    CurrentPage = connection;
                }
                Navigated?.Invoke(this, EventArgs.Empty);
            }
            ReleaseTask = ReleaseSessionPagesAsync(released, current);
        }
        AvailabilityChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task ReleaseSessionPagesAsync(PageViewModel[] released, PageViewModel? current)
    {
        foreach (PageViewModel page in released)
        {
            try { if (ReferenceEquals(page, current)) { await page.OnNavigatedFromAsync(); } }
            catch (Exception error) { ErrorMessage = error.Message; }
            try
            {
                if (page is IAsyncDisposable asyncDisposable) { await asyncDisposable.DisposeAsync(); }
                else if (page is IDisposable disposable) { disposable.Dispose(); }
            }
            catch (Exception error) { ErrorMessage = error.Message; }
        }
        if (!_session.Status.IsOpen && CurrentPage is { Key: PageKey.Connection } connection)
        {
            try { await connection.OnNavigatedToAsync(null, CancellationToken.None); }
            catch (Exception error) { ErrorMessage = error.Message; }
        }
        AvailabilityChanged?.Invoke(this, EventArgs.Empty);
    }
}
