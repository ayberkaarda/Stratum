namespace Stratum.Studio.ViewModels.Shell;

/// <summary>A titled group of navigation entries.</summary>
internal sealed record NavigationGroupViewModel(string Title, IReadOnlyList<NavigationItemViewModel> Items);
