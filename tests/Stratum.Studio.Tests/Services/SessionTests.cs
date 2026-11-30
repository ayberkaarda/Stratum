using Stratum.Studio.Services.Sessions;
using Stratum.Studio.Tests.Infrastructure;
using Xunit;

namespace Stratum.Studio.Tests.Services;

public sealed class SessionTests
{
    [Fact]
    public Task Creates_opens_maps_failures_and_announces_transitions() => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new();
        List<SessionState> states = [];
        fixture.Session.StatusChanged += (_, _) => states.Add(fixture.Session.Status.State);
        Assert.Equal(OpenFailureKind.NotFound, (await fixture.OpenAsync(OpenMode.OpenExisting)).Failure?.Kind);
        Assert.True((await fixture.OpenAsync()).Succeeded);
        long id = fixture.Session.SessionId;
        Assert.Equal(1, id);
        Assert.Equal(RecentDatabaseState.NotClosedCleanly, Assert.Single(fixture.Recent.Items).State);
        await using DatabaseSession other = new(fixture.Dispatcher, new FakeRecentDatabaseStore(), new(), TimeProvider.System);
        Assert.Equal(OpenFailureKind.Locked, (await other.OpenAsync(new(fixture.DatabasePath, OpenMode.OpenExisting, DatabaseOptionsModel.Default))).Failure?.Kind);
        CloseSummary? close = await fixture.Session.CloseAsync();
        Assert.True(close?.Clean); Assert.True(fixture.Session.Status.ClosingWork.IsIdle);
        Assert.Equal(RecentDatabaseState.ClosedCleanly, Assert.Single(fixture.Recent.Items).State);
        Assert.Equal(OpenFailureKind.AlreadyExists, (await fixture.OpenAsync()).Failure?.Kind);
        Assert.True((await fixture.OpenAsync(OpenMode.OpenExisting)).Succeeded);
        Assert.Equal(id + 1, fixture.Session.SessionId);
        Assert.Contains(SessionState.Opening, states); Assert.Contains(SessionState.Closing, states);
    });

    [Fact]
    public Task Probes_without_taking_the_lock_and_validates_each_property() => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new();
        Assert.Equal(DirectoryProbeKind.Missing, (await fixture.Session.ProbeAsync(fixture.DatabasePath)).Kind);
        Directory.CreateDirectory(fixture.DatabasePath);
        Assert.Equal(DirectoryProbeKind.Empty, (await fixture.Session.ProbeAsync(fixture.DatabasePath)).Kind);
        string foreign = Path.Combine(fixture.Root, "foreign"); Directory.CreateDirectory(foreign);
        await File.WriteAllTextAsync(Path.Combine(foreign, "text.txt"), "content", TestContext.Current.CancellationToken);
        Assert.Equal(DirectoryProbeKind.NotADatabase, (await fixture.Session.ProbeAsync(foreign)).Kind);
        Assert.True((await fixture.OpenAsync()).Succeeded);
        DirectoryProbe probe = await fixture.Session.ProbeAsync(fixture.DatabasePath);
        Assert.Equal(DirectoryProbeKind.Database, probe.Kind); Assert.Equal("stratum.bytewise", probe.ComparerName);
        Assert.NotEmpty(probe.WalFileNames);
        IReadOnlyList<OptionIssue> issues = fixture.Session.Validate(DatabaseOptionsModel.Default with { BlockCacheShards = 3, MemTableBytes = 0, SyncInterval = TimeSpan.Zero });
        Assert.Equal(3, issues.Count); Assert.Contains(issues, issue => issue.OptionName == "BlockCacheShards" && issue.Message == "Must be a power of two");
        Assert.Equal(OpenFailureKind.InvalidOptions, (await fixture.OpenAsync(options: DatabaseOptionsModel.Default with { BlockCacheShards = 3 })).Failure?.Kind);
    });

    [Fact]
    public Task Maps_identity_mismatch_using_public_extension_contract() => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new();
        await using (StratumDb database = await StratumDb.OpenAsync(fixture.DatabasePath, new StratumOptions { Comparer = new NamedComparer() }))
        {
            await database.PutAsync("a"u8.ToArray(), "b"u8.ToArray());
        }
        Assert.Equal(OpenFailureKind.IdentityMismatch, (await fixture.OpenAsync(OpenMode.OpenExisting)).Failure?.Kind);
    });

    [Fact]
    public Task Close_releases_resources_in_reverse_order_and_drains_writes() => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new();
        await fixture.OpenAsync();
        List<int> order = [];
        fixture.Session.Register(new ReleaseRecord(order, 1)); fixture.Session.Register(new ReleaseRecord(order, 2));
        TaskCompletionSource submitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<int> writes = fixture.Session.RunAsync<int>(async (database, token) =>
        {
            Task[] pending = Enumerable.Range(0, 100).Select(index => database.PutAsync(BitConverter.GetBytes(index), new byte[4096], new WriteOptions { SyncMode = SyncMode.Always }, token).AsTask()).ToArray();
            submitted.SetResult();
            await Task.WhenAll(pending);
            return pending.Length;
        }, TestContext.Current.CancellationToken);
        await submitted.Task.WaitAsync(TestContext.Current.CancellationToken);
        List<PendingWork> samples = [];
        fixture.Session.StatusChanged += (_, _) => { if (fixture.Session.Status.State == SessionState.Closing) { samples.Add(fixture.Session.Status.ClosingWork); } };
        CloseSummary? summary = await fixture.Session.CloseAsync();
        Assert.Equal(100, await writes); Assert.NotEmpty(samples);
        Assert.True(summary?.Clean); Assert.Collection(order, value => Assert.Equal(2, value), value => Assert.Equal(1, value));
        await fixture.OpenAsync(OpenMode.OpenExisting);
        await using Stratum.Studio.Services.Keys.IKeyBrowseSession browse = await fixture.Browser.StartAsync(Stratum.Studio.Services.Keys.KeyQuery.All, null, 200);
        Assert.Equal(100, (await browse.FirstAsync()).Rows.Count);
    });

    [Fact]
    public Task Canceled_open_is_a_typed_closed_outcome() => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new();
        using CancellationTokenSource cancellation = new(); cancellation.Cancel();
        OpenOutcome result = await fixture.Session.OpenAsync(new(fixture.DatabasePath, OpenMode.CreateNew, DatabaseOptionsModel.Default), cancellation.Token);
        Assert.Equal(OpenFailureKind.Canceled, result.Failure?.Kind); Assert.Equal(SessionState.Closed, fixture.Session.Status.State);
        Assert.Equal(0, fixture.Session.SessionId);
    });

    private sealed class ReleaseRecord(List<int> order, int number) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() { order.Add(number); return ValueTask.CompletedTask; }
    }
    private sealed class NamedComparer : IKeyComparer
    {
        public string Name => "studio.test.bytewise";
        public int Compare(ReadOnlySpan<byte> x, ReadOnlySpan<byte> y) => x.SequenceCompareTo(y);
        public void FindShortestSeparator(ReadOnlySpan<byte> start, ReadOnlySpan<byte> limit, System.Buffers.IBufferWriter<byte> destination) => BytewiseKeyComparer.Instance.FindShortestSeparator(start, limit, destination);
        public void FindShortSuccessor(ReadOnlySpan<byte> key, System.Buffers.IBufferWriter<byte> destination) => BytewiseKeyComparer.Instance.FindShortSuccessor(key, destination);
    }
}
