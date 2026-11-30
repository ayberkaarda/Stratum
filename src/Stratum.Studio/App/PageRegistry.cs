using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Microsoft.Extensions.DependencyInjection;
using Stratum.Studio.Services.Navigation;

namespace Stratum.Studio.App;

/// <summary>
/// The sections registered in the composition root. It creates section view models from the service
/// provider and, as a data template, builds the matching view for a section view model, so the shell
/// navigates view-model-first without reflection-based view lookup.
/// </summary>
internal sealed class PageRegistry : IPageFactory, IDataTemplate
{
    private readonly IServiceProvider _services;
    private readonly Dictionary<PageKey, PageRegistration> _byKey = [];
    private readonly Dictionary<Type, PageRegistration> _byViewModel = [];

    /// <summary>Creates the registry over <paramref name="registrations"/>.</summary>
    public PageRegistry(IServiceProvider services, IEnumerable<PageRegistration> registrations)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(registrations);
        _services = services;
        foreach (PageRegistration registration in registrations)
        {
            if (!_byKey.TryAdd(registration.Key, registration))
            {
                throw new InvalidOperationException($"The section {registration.Key} is registered twice.");
            }

            _byViewModel.Add(registration.ViewModelType, registration);
        }
    }

    /// <inheritdoc />
    public bool IsRegistered(PageKey key) => _byKey.ContainsKey(key);

    /// <inheritdoc />
    public PageViewModel Create(PageKey key)
    {
        if (!_byKey.TryGetValue(key, out PageRegistration? registration))
        {
            throw new InvalidOperationException($"The section {key} is not registered.");
        }

        PageViewModel page = registration.CreateViewModel(_services);
        if (page.Key != key)
        {
            throw new InvalidOperationException($"The view model registered for {key} reports {page.Key}.");
        }

        return page;
    }

    /// <inheritdoc />
    public bool Match(object? data) => data is PageViewModel page && _byViewModel.ContainsKey(page.GetType());

    /// <inheritdoc />
    public Control? Build(object? param) =>
        param is PageViewModel page && _byViewModel.TryGetValue(page.GetType(), out PageRegistration? registration)
            ? registration.CreateView()
            : null;
}

/// <summary>A section: its key, view model factory and view factory.</summary>
/// <param name="Key">The section.</param>
/// <param name="ViewModelType">The concrete view model type the view is built for.</param>
/// <param name="CreateViewModel">Creates the view model from the service provider.</param>
/// <param name="CreateView">Creates the view; the data context is set by the content host.</param>
internal sealed record PageRegistration(
    PageKey Key,
    Type ViewModelType,
    Func<IServiceProvider, PageViewModel> CreateViewModel,
    Func<Control> CreateView);

/// <summary>Registration helpers for sections.</summary>
internal static class PageRegistrationExtensions
{
    /// <summary>
    /// Registers <typeparamref name="TViewModel"/> as the view model of <paramref name="key"/> and
    /// <typeparamref name="TView"/> as its view. View models are constructed from the container
    /// without being tracked by it: the navigation service owns each instance and disposes it when the
    /// section becomes unreachable.
    /// </summary>
    public static IServiceCollection AddPage<
        [System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicConstructors)] TViewModel,
        TView>(this IServiceCollection services, PageKey key)
        where TViewModel : PageViewModel
        where TView : Control, new()
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton(new PageRegistration(
            key,
            typeof(TViewModel),
            static provider => ActivatorUtilities.CreateInstance<TViewModel>(provider),
            static () => new TView()));
        return services;
    }
}
