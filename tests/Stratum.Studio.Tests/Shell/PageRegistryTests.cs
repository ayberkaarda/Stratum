using Microsoft.Extensions.DependencyInjection;
using Stratum.Studio.App;
using Stratum.Studio.Services.Navigation;
using Stratum.Studio.Tests.Infrastructure;

namespace Stratum.Studio.Tests.Shell;

public sealed class PageRegistryTests
{
    [Fact]
    public Task Registered_sections_create_their_view_model_and_view() => Headless.RunAsync(() =>
    {
        ServiceCollection services = new();
        services.AddPage<TestSstInspectorPage, TestPageView>(PageKey.SstInspector);
        using ServiceProvider provider = services.BuildServiceProvider();
        PageRegistry registry = new(provider, provider.GetServices<PageRegistration>());

        Assert.True(registry.IsRegistered(PageKey.SstInspector));
        Assert.False(registry.IsRegistered(PageKey.WalInspector));
        PageViewModel page = registry.Create(PageKey.SstInspector);
        Assert.IsType<TestSstInspectorPage>(page);
        Assert.Equal("SSTable inspector", page.Title);
        Assert.True(registry.Match(page));
        Assert.False(registry.Match("not a page"));
        Assert.IsType<TestPageView>(registry.Build(page));
        Assert.Null(registry.Build("not a page"));
        Assert.Throws<InvalidOperationException>(() => registry.Create(PageKey.WalInspector));
    });

    [Fact]
    public void Duplicate_sections_are_rejected()
    {
        ServiceCollection services = new();
        services.AddPage<TestConnectionPage, TestPageView>(PageKey.Connection);
        services.AddPage<TestConnectionPage, TestPageView>(PageKey.Connection);
        using ServiceProvider provider = services.BuildServiceProvider();

        Assert.Throws<InvalidOperationException>(() => new PageRegistry(provider, provider.GetServices<PageRegistration>()));
    }

    [Fact]
    public void View_model_registered_under_another_key_is_rejected()
    {
        ServiceCollection services = new();
        services.AddPage<TestConnectionPage, TestPageView>(PageKey.KeyExplorer);
        using ServiceProvider provider = services.BuildServiceProvider();
        PageRegistry registry = new(provider, provider.GetServices<PageRegistration>());

        Assert.Throws<InvalidOperationException>(() => registry.Create(PageKey.KeyExplorer));
    }

    [Fact]
    public void Catalog_lists_every_section_once()
    {
        Assert.Equal(Enum.GetValues<PageKey>(), PageCatalog.All.Select(static d => d.Key));
        Assert.Throws<ArgumentOutOfRangeException>(() => PageCatalog.Get((PageKey)99));
    }
}
