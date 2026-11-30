using Avalonia;
using Avalonia.Styling;
using Microsoft.Extensions.DependencyInjection;
using Stratum.Studio.App;
using Stratum.Studio.Services.Navigation;
using Stratum.Studio.Services.Sessions;
using Stratum.Studio.Services.Theming;
using Stratum.Studio.Tests.Infrastructure;
using Stratum.Studio.Tests.Services;
using Stratum.Studio.ViewModels.Connection;
using Stratum.Studio.ViewModels.Keys;

namespace Stratum.Studio.Tests.ViewModels;

public sealed class LifetimeRegressionTests
{
    [Fact]
    public Task Explorer_navigate_away_then_close_database_releases_without_disposed_source() => Headless.RunAsync(async () =>
    {
        await using var environment = StudioEnvironment.Create();
        OpenOutcome opened = await environment.Session.OpenAsync(new(environment.DatabasePath, OpenMode.CreateNew, DatabaseOptionsModel.Default));
        Assert.True(opened.Succeeded);
        Assert.True(await environment.Navigation.NavigateAsync(PageKey.KeyExplorer));
        KeyExplorerViewModel explorer = environment.Page<KeyExplorerViewModel>();
        Assert.True(await environment.Navigation.NavigateAsync(PageKey.Connection));
        CloseSummary? closed = await environment.Session.CloseAsync();
        await ((NavigationService)environment.Navigation).ReleaseTask;
        Assert.True(closed?.Clean);
        Assert.Null(((NavigationService)environment.Navigation).ErrorMessage);
        Assert.Equal(SessionState.Closed, environment.Session.Status.State);
        Assert.Empty(explorer.Rows);
        await explorer.DisposeAsync();
        await explorer.ScanCommand.ExecuteAsync(null);
        Assert.False(explorer.IsLoading);
    });

    [Fact]
    public Task Explorer_can_return_after_deactivation_with_a_fresh_source() => Headless.RunAsync(async () =>
    {
        await using var environment = StudioEnvironment.Create();
        Assert.True((await environment.Session.OpenAsync(new(environment.DatabasePath, OpenMode.CreateNew, DatabaseOptionsModel.Default))).Succeeded);
        Assert.True((await environment.Writer.PutAsync("key"u8.ToArray(), "value"u8.ToArray())).Succeeded);
        Assert.True(await environment.Navigation.NavigateAsync(PageKey.KeyExplorer));
        KeyExplorerViewModel explorer = environment.Page<KeyExplorerViewModel>();
        Assert.Single(explorer.Rows);
        Assert.True(await environment.Navigation.NavigateAsync(PageKey.Connection));
        Assert.True(await environment.Navigation.NavigateAsync(PageKey.KeyExplorer));
        Assert.Same(explorer, environment.Page<KeyExplorerViewModel>());
        Assert.Single(explorer.Rows);
        Assert.Null(explorer.ErrorMessage);
    });

    [Fact]
    public Task Connection_disposal_is_repeatable_and_later_path_changes_do_not_restart_probes() => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new();
        ConnectionViewModel model = new(fixture.Session, fixture.Recent, new EmptyFolderPicker(), TimeProvider.System);
        model.DirectoryPath = fixture.DatabasePath;
        Task probe = model.ProbeTask;
        model.Dispose();
        model.Dispose();
        model.DirectoryPath = fixture.Root;
        Assert.Same(probe, model.ProbeTask);
        await probe;
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Theme_disposal_detaches_application_handler_including_container_ownership(bool throughContainer) => Headless.RunAsync(() =>
    {
        Application application = Application.Current!;
        ThemeVariant? previous = application.RequestedThemeVariant;
        ServiceCollection services = new();
        services.AddStudioShell(application);
        using ServiceProvider provider = services.BuildServiceProvider();
        using ThemeService theme = throughContainer ? Assert.IsType<ThemeService>(provider.GetRequiredService<IThemeService>()) : new(application);
        int notifications = 0;
        theme.Changed += (_, _) => notifications++;
        try
        {
            application.RequestedThemeVariant = ThemeVariant.Light;
            notifications = 0;
            application.RequestedThemeVariant = ThemeVariant.Dark;
            Assert.True(notifications > 0);
            if (throughContainer) { provider.Dispose(); }
            else { theme.Dispose(); }
            notifications = 0;
            application.RequestedThemeVariant = ThemeVariant.Light;
            Assert.Equal(0, notifications);
        }
        finally { application.RequestedThemeVariant = previous; }
    });

    [Fact]
    public Task Database_work_after_disposal_is_canceled_without_reading_a_disposed_source() => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new();
        await fixture.OpenAsync();
        await fixture.Session.DisposeAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Session.RunAsync((_, _) => 1, TestContext.Current.CancellationToken));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Session.RunAsync((_, _) => ValueTask.FromResult(1), TestContext.Current.CancellationToken));
    });

    private sealed class EmptyFolderPicker : Stratum.Studio.Services.Ui.IFolderPicker
    {
        public Task<string?> PickFolderAsync(string title, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
    }
}
