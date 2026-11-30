using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Stratum.Studio.Services.Navigation;

namespace Stratum.Studio.ViewModels.Shell;

/// <summary>One entry of the navigation pane.</summary>
internal sealed partial class NavigationItemViewModel : ObservableObject
{
    private readonly INavigationService _navigation;

    /// <summary>Creates the entry for <paramref name="descriptor"/>.</summary>
    public NavigationItemViewModel(PageDescriptor descriptor, INavigationService navigation)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(navigation);
        Descriptor = descriptor;
        _navigation = navigation;
        IsAvailable = navigation.CanNavigate(descriptor.Key);
    }

    /// <summary>Gets the section description.</summary>
    public PageDescriptor Descriptor { get; }

    /// <summary>Gets the section.</summary>
    public PageKey Key => Descriptor.Key;

    /// <summary>Gets the title.</summary>
    public string Title => Descriptor.Title;

    /// <summary>Gets the <c>Icon.*</c> resource key.</summary>
    public string IconResourceKey => Descriptor.IconResourceKey;

    /// <summary>Gets a value indicating whether the section can be opened now.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(NavigateCommand))]
    public partial bool IsAvailable { get; set; }

    /// <summary>Gets a value indicating whether the section is the current page.</summary>
    [ObservableProperty]
    public partial bool IsCurrent { get; set; }

    /// <summary>Re-reads availability from the navigation service.</summary>
    public void RefreshAvailability() => IsAvailable = _navigation.CanNavigate(Key);

    [RelayCommand(CanExecute = nameof(IsAvailable))]
    private async Task NavigateAsync(CancellationToken cancellationToken) =>
        await _navigation.NavigateAsync(Key, null, cancellationToken);
}
