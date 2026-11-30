using Stratum.Studio.Services.Sessions;
using Stratum.Studio.Services.Writes;
using Stratum.Studio.Tests.Infrastructure;

namespace Stratum.Studio.Tests.Services;

public sealed class RecheckSessionTests
{
    [Fact]
    public Task Recent_failure_notice_can_be_dismissed_and_clears_on_clean_reopen() => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new();
        string path = Path.Combine(fixture.Root, "recent.json");
        using RecentDatabaseStore recent = new(fixture.Dispatcher, path);
        await using DatabaseSession session = new(fixture.Dispatcher, recent, new(), TimeProvider.System);
        using (FileStream held = new(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.True((await session.OpenAsync(new(fixture.DatabasePath, OpenMode.CreateNew, DatabaseOptionsModel.Default))).Succeeded);
            Assert.NotNull(session.Notice);
            session.DismissNotice(); Assert.Null(session.Notice);
            await session.CloseAsync(); Assert.NotNull(session.Notice);
        }
        Assert.True((await session.OpenAsync(new(fixture.DatabasePath, OpenMode.OpenExisting, DatabaseOptionsModel.Default))).Succeeded);
        Assert.Null(session.Notice);
        await session.CloseAsync(); Assert.Null(session.Notice);
    });

    [Fact]
    public Task Close_deadline_cancellation_after_submission_reports_unknown_even_when_durable() => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new();
        FakeTimeProvider time = new();
        await using DatabaseSession session = new(fixture.Dispatcher, fixture.Recent, new(), time);
        Assert.True((await session.OpenAsync(new(fixture.DatabasePath, OpenMode.CreateNew, DatabaseOptionsModel.Default))).Succeeded);
        TaskCompletionSource accepted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        KeyWriter writer = new(session, async (database, batch, options, token) =>
        {
            await database.WriteAsync(batch, options, token);
            accepted.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        });
        Task<WriteOutcome> pending = writer.PutAsync("key"u8.ToArray(), "value"u8.ToArray());
        await accepted.Task.WaitAsync(TestContext.Current.CancellationToken);
        BlockingResource resource = new(); session.Register(resource);
        Task close = session.CloseAsync(); await resource.Entered.Task;
        time.Advance(TimeSpan.FromSeconds(5));
        WriteOutcome outcome = await pending;
        Assert.False(outcome.Succeeded); Assert.Equal(WriteFailureKind.OutcomeUnknown, outcome.Failure);
        Assert.Contains("outcome unknown", outcome.Message, StringComparison.Ordinal);
        Assert.Contains("may be durable", outcome.Message, StringComparison.Ordinal);
        resource.Resume.SetResult(); await close;
        Assert.True((await session.OpenAsync(new(fixture.DatabasePath, OpenMode.OpenExisting, DatabaseOptionsModel.Default))).Succeeded);
        Assert.Equal("value"u8.ToArray(), await session.RunAsync((database, _) =>
        {
            using StratumIterator iterator = database.CreateIterator(); iterator.Seek("key"u8);
            Assert.True(iterator.IsValid); Assert.Equal("key"u8.ToArray(), iterator.Key.ToArray());
            return iterator.Value.ToArray();
        }));
    });

    private sealed class BlockingResource : IAsyncDisposable
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async ValueTask DisposeAsync() { Entered.SetResult(); await Resume.Task; }
    }
}
