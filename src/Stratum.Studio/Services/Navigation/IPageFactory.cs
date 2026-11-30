namespace Stratum.Studio.Services.Navigation;

/// <summary>Creates section view models registered in the composition root.</summary>
internal interface IPageFactory
{
    /// <summary>Returns <see langword="true"/> when a view model and a view are registered for <paramref name="key"/>.</summary>
    bool IsRegistered(PageKey key);

    /// <summary>Creates the view model of <paramref name="key"/>.</summary>
    PageViewModel Create(PageKey key);
}
