using System.Text;
using Stratum.Studio.Services.Keys;
using Stratum.Studio.Services.Sessions;
using Stratum.Studio.Services.Snapshots;
using Stratum.Studio.Services.Writes;
using Stratum.Studio.Tests.Infrastructure;
using Xunit;

namespace Stratum.Studio.Tests.Services;

public sealed class BrowsingTests
{
    private static byte[] Key(int number) => Encoding.UTF8.GetBytes(number.ToString("D4", System.Globalization.CultureInfo.InvariantCulture));
    private static async Task SeedAsync(ServiceDatabase fixture, int count)
    {
        WriteOutcome outcome = await fixture.Writer.ApplyBatchAsync(Enumerable.Range(0, count).Select(index => new BatchOperation(BatchOperationKind.Put, Key(index), Key(index))).ToArray());
        Assert.True(outcome.Succeeded, outcome.Message);
    }

    [Fact]
    public Task Pages_in_both_directions_with_ordinals_last_seek_and_bounded_cache() => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new(); await fixture.OpenAsync(); await SeedAsync(fixture, 45);
        await using IKeyBrowseSession browse = await fixture.Browser.StartAsync(KeyQuery.All, null, 10);
        KeyPage first = await browse.FirstAsync();
        Assert.Equal(1, first.PageNumber); Assert.Equal(1, first.Rows[0].Ordinal); Assert.False(first.HasPrevious); Assert.True(first.HasNext);
        for (int number = 2; number <= 4; number++) { Assert.Equal(number, (await browse.NextAsync()).PageNumber); }
        Assert.Equal(3, browse.Stats.CachedPages);
        KeyPage previous = await browse.PreviousAsync(); Assert.Equal(3, previous.PageNumber); Assert.Equal(Key(20), previous.Rows[0].Key.ToArray()); Assert.Equal(21, previous.Rows[0].Ordinal);
        Assert.Equal(40, browse.Stats.DecodedKeys);
        KeyPage last = await browse.LastAsync(); Assert.Null(last.PageNumber); Assert.All(last.Rows, row => Assert.Null(row.Ordinal)); Assert.Equal(Key(44), last.Rows[^1].Key.ToArray()); Assert.False(last.HasNext); Assert.True(last.HasPrevious);
        KeyPage seek = await browse.SeekAsync(Key(17)); Assert.Null(seek.PageNumber); Assert.Equal(Key(17), seek.Rows[0].Key.ToArray()); Assert.True(seek.RequestId > last.RequestId);
        Assert.NotNull(browse.Stats.IteratorMoveMedian);
    });

    [Fact]
    public Task Applies_range_and_prefix_bounds_in_both_directions() => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new(); await fixture.OpenAsync(); await SeedAsync(fixture, 40);
        await using IKeyBrowseSession range = await fixture.Browser.StartAsync(new(KeyScanMode.Range, Key(12), Key(18), null, null), null, 10);
        KeyPage page = await range.FirstAsync(); Assert.Equal(6, page.Rows.Count); Assert.Equal(Key(12), page.Rows[0].Key.ToArray()); Assert.Equal(Key(17), page.Rows[^1].Key.ToArray()); Assert.False(page.HasNext);
        Assert.Equal(page.Rows.Select(row => row.Key.ToArray()), (await range.LastAsync()).Rows.Select(row => row.Key.ToArray()));
        await using IKeyBrowseSession prefix = await fixture.Browser.StartAsync(new(KeyScanMode.Prefix, null, null, "002"u8.ToArray(), null), null, 20);
        Assert.Equal(10, (await prefix.FirstAsync()).Rows.Count); Assert.Equal(Key(29), (await prefix.LastAsync()).Rows[^1].Key.ToArray());
    });

    [Fact]
    public Task Retains_released_snapshot_until_explorer_closes_and_isolates_pages() => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new(); await fixture.OpenAsync(); await SeedAsync(fixture, 15);
        SnapshotInfo snapshot = await fixture.Snapshots.AcquireAsync("  before  "); Assert.Equal("before", snapshot.Label);
        IKeyBrowseSession browse = await fixture.Browser.StartAsync(KeyQuery.All, snapshot.Id, 10);
        Assert.Equal(1, Assert.Single(fixture.Snapshots.Snapshots).ExplorerCount);
        await browse.FirstAsync();
        await fixture.Snapshots.ReleaseAsync(snapshot.Id); Assert.Empty(fixture.Snapshots.Snapshots);
        await fixture.Writer.PutAsync(Key(12), "updated"u8.ToArray()); await fixture.Writer.PutAsync(Key(16), Key(16));
        KeyPage second = await browse.NextAsync(); Assert.Equal(5, second.Rows.Count);
        ValueRecord? value = await browse.ReadValueAsync(Key(12)); Assert.NotNull(value); Assert.Equal(Key(12), value.Value.ToArray()); Assert.Equal(snapshot.Sequence, value.ViewSequence);
        Assert.Equal(1, await fixture.Session.RunAsync((database, _) => database.GetStats().SnapshotCount));
        await browse.DisposeAsync(); Assert.Equal(0, await fixture.Session.RunAsync((database, _) => database.GetStats().SnapshotCount));
    });

    [Fact]
    public Task Implicit_snapshot_isolates_later_pages_and_close_disposes_browse() => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new(); await fixture.OpenAsync(); await SeedAsync(fixture, 15);
        await using IKeyBrowseSession browse = await fixture.Browser.StartAsync(KeyQuery.All, null, 10);
        await browse.FirstAsync(); await fixture.Writer.DeleteAsync(Key(12));
        Assert.Equal(5, (await browse.NextAsync()).Rows.Count);
        Assert.Equal(1, await fixture.Session.RunAsync((database, _) => database.GetStats().SnapshotCount));
        await fixture.Session.CloseAsync();
        await Assert.ThrowsAsync<SessionClosedException>(() => browse.FirstAsync(TestContext.Current.CancellationToken));
    });

    [Fact]
    public Task Writes_batches_atomically_and_refuses_read_only() => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new();
        Assert.Equal(WriteFailureKind.NoSession, (await fixture.Writer.PutAsync(Key(0), Key(0))).Failure);
        await fixture.OpenAsync();
        WriteOutcome outcome = await fixture.Writer.ApplyBatchAsync([new(BatchOperationKind.Put, Key(0), Key(0)), new(BatchOperationKind.Put, Key(1), Key(1)), new(BatchOperationKind.Delete, Key(0), default)], SyncMode.Always);
        Assert.True(outcome.Succeeded); Assert.Equal(3UL, outcome.VisibleSequenceAfter);
        await using (IKeyBrowseSession browse = await fixture.Browser.StartAsync(KeyQuery.All, null, 10)) { Assert.Equal(Key(1), Assert.Single((await browse.FirstAsync()).Rows).Key.ToArray()); }
        await fixture.Session.CloseAsync(); await fixture.OpenAsync(OpenMode.OpenExisting, DatabaseOptionsModel.Default with { ReadOnly = true });
        Assert.Equal(WriteFailureKind.ReadOnly, (await fixture.Writer.DeleteAsync(Key(1))).Failure);
        Assert.Equal(WriteFailureKind.ReadOnly, (await fixture.Writer.ApplyBatchAsync([new(BatchOperationKind.Put, Key(2), Key(2))])).Failure);
    });
}
