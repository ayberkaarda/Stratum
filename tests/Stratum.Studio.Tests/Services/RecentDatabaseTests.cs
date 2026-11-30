using Stratum.Studio.Services.Sessions;
using Stratum.Studio.Tests.Infrastructure;
using Xunit;

namespace Stratum.Studio.Tests.Services;

public sealed class RecentDatabaseTests
{
    [Fact]
    public Task Round_trips_orders_limits_removes_and_recovers_corruption() => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new();
        string file = Path.Combine(fixture.Root, "recent.json");
        using RecentDatabaseStore store = new(fixture.Dispatcher, file);
        for (int index = 0; index < 15; index++)
        {
            await store.RecordAsync(new(Path.Combine(fixture.Root, index.ToString(System.Globalization.CultureInfo.InvariantCulture)), $"db{index}", DateTimeOffset.UnixEpoch.AddMinutes(index), index, RecentDatabaseState.ClosedCleanly));
        }
        Assert.Equal(12, store.Items.Count); Assert.Equal("db14", store.Items[0].Name);
        using RecentDatabaseStore loaded = new(fixture.Dispatcher, file);
        await loaded.LoadAsync(); Assert.Equal(store.Items, loaded.Items);
        await loaded.RemoveAsync(loaded.Items[0].DirectoryPath); Assert.Equal(11, loaded.Items.Count);
        await File.WriteAllTextAsync(file, "{broken");
        await loaded.LoadAsync(); Assert.Empty(loaded.Items); Assert.NotNull(loaded.LoadError);
        await File.WriteAllTextAsync(file, "[null]", TestContext.Current.CancellationToken);
        await loaded.LoadAsync(); Assert.Empty(loaded.Items); Assert.NotNull(loaded.LoadError);
    });
}
