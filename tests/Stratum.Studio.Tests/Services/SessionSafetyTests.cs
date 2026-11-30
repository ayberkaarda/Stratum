using Stratum.Studio.Services.Keys;
using Stratum.Studio.Services.Sessions;
using Stratum.Studio.Services.Snapshots;
using Stratum.Studio.Services.Writes;
using Stratum.Studio.Tests.Infrastructure;
using Xunit;

namespace Stratum.Studio.Tests.Services;

public sealed class SessionSafetyTests
{
    [Fact]
    public Task Discards_snapshot_acquisition_after_session_replacement() => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new(); await fixture.OpenAsync();
        DelayedAccess delayed = new(fixture.Session);
        SnapshotService snapshots = new(delayed, fixture.Dispatcher);
        Task<SnapshotInfo> pending = snapshots.AcquireAsync("old");
        await delayed.Arrived.Task.WaitAsync(TestContext.Current.CancellationToken);
        await fixture.Session.CloseAsync(); await fixture.OpenAsync(OpenMode.OpenExisting);
        delayed.Resume.SetResult();
        await Assert.ThrowsAsync<SessionClosedException>(() => pending);
        Assert.Empty(snapshots.Snapshots);
        Assert.Equal(0, await fixture.Session.RunAsync((database, _) => database.GetStats().SnapshotCount));
    });

    [Fact]
    public Task Rejects_oversized_batches_without_partial_writes_and_maps_cancellation() => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new();
        await fixture.OpenAsync(options: DatabaseOptionsModel.Default with { MaxBatchBytes = 128, GroupCommitBytes = 128 });
        WriteOutcome failed = await fixture.Writer.ApplyBatchAsync([new(BatchOperationKind.Put, "a"u8.ToArray(), "one"u8.ToArray()), new(BatchOperationKind.Put, "b"u8.ToArray(), new byte[256])]);
        Assert.Equal(WriteFailureKind.TooLarge, failed.Failure);
        await using IKeyBrowseSession browse = await fixture.Browser.StartAsync(KeyQuery.All, null, 10);
        Assert.Empty((await browse.FirstAsync()).Rows);
        using CancellationTokenSource cancellation = new(); cancellation.Cancel();
        Assert.Equal(WriteFailureKind.Canceled, (await fixture.Writer.PutAsync("a"u8.ToArray(), "b"u8.ToArray(), cancellationToken: cancellation.Token)).Failure);
    });

    [Fact]
    public Task Failed_recent_persistence_is_a_notice_and_does_not_fail_open_or_close() => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new();
        string invalidFile = Path.Combine(fixture.Root, "directory"); Directory.CreateDirectory(invalidFile);
        using RecentDatabaseStore recent = new(fixture.Dispatcher, invalidFile);
        await using DatabaseSession session = new(fixture.Dispatcher, recent, new(), TimeProvider.System);
        OpenOutcome result = await session.OpenAsync(new(fixture.DatabasePath, OpenMode.CreateNew, DatabaseOptionsModel.Default));
        Assert.True(result.Succeeded); Assert.Equal(SessionState.Open, session.Status.State); Assert.NotNull(session.Notice);
        Assert.True((await session.CloseAsync())?.Clean); Assert.NotNull(session.Notice);
        Assert.True((await fixture.OpenAsync(OpenMode.OpenExisting)).Succeeded);
    });

    [Fact]
    public Task Corrupt_current_file_maps_to_corruption() => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new(); await fixture.OpenAsync(); await fixture.Session.CloseAsync();
        await File.WriteAllTextAsync(Path.Combine(fixture.DatabasePath, "CURRENT"), "broken\n", TestContext.Current.CancellationToken);
        Assert.Equal(OpenFailureKind.Corruption, (await fixture.OpenAsync(OpenMode.OpenExisting)).Failure?.Kind);
    });

    private sealed class DelayedAccess(IDatabaseAccess inner) : IDatabaseAccess
    {
        public TaskCompletionSource Arrived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public long SessionId => inner.SessionId;
        public bool IsReadOnly => inner.IsReadOnly;
        public void Register(IAsyncDisposable resource) => inner.Register(resource);
        public void Unregister(IAsyncDisposable resource) => inner.Unregister(resource);
        public async Task<T> RunAsync<T>(Func<StratumDb, CancellationToken, T> work, CancellationToken cancellationToken = default)
        {
            T result = await inner.RunAsync(work, cancellationToken);
            Arrived.TrySetResult(); await Resume.Task.WaitAsync(cancellationToken); return result;
        }
        public async Task<T> RunAsync<T>(Func<StratumDb, CancellationToken, ValueTask<T>> work, CancellationToken cancellationToken = default)
        {
            T result = await inner.RunAsync(work, cancellationToken);
            Arrived.TrySetResult(); await Resume.Task.WaitAsync(cancellationToken); return result;
        }
    }
}
