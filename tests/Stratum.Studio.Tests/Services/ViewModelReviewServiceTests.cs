using System.Text.Json;
using Stratum.Studio.Services.Engine;
using Stratum.Studio.Services.Keys;
using Stratum.Studio.Services.Sessions;
using Stratum.Studio.Services.Threading;
using Stratum.Studio.Services.Writes;
using Stratum.Studio.Tests.Infrastructure;

namespace Stratum.Studio.Tests.Services;

public sealed class ViewModelReviewServiceTests
{
    [Fact]
    public Task Recent_invalid_entries_are_skipped_and_original_is_backed_up() => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new();
        string file = Path.Combine(fixture.Root, "recent.json");
        RecentDatabase valid = new(fixture.DatabasePath, "valid", DateTimeOffset.UtcNow, null, RecentDatabaseState.ClosedCleanly);
        string original = "[" + JsonSerializer.Serialize(valid, RecentDatabaseJson.Default.RecentDatabase) + ",null,{\"DirectoryPath\":\"\"},{\"State\":\"bad\"}]";
        await File.WriteAllTextAsync(file, original, TestContext.Current.CancellationToken);
        using RecentDatabaseStore recent = new(fixture.Dispatcher, file);
        await recent.LoadAsync();
        Assert.Equal("valid", Assert.Single(recent.Items).Name); Assert.NotNull(recent.LoadError);
        await recent.RecordAsync(valid with { DirectoryPath = Path.Combine(fixture.Root, "second"), Name = "second" });
        Assert.Equal(2, recent.Items.Count);
        Assert.Equal(original, await File.ReadAllTextAsync(file + ".bak", TestContext.Current.CancellationToken));
    });

    [Fact]
    public Task Recent_saves_merge_across_instances_and_ignore_the_old_fixed_temp_name() => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new();
        string file = Path.Combine(fixture.Root, "recent.json");
        using RecentDatabaseStore first = new(fixture.Dispatcher, file);
        using RecentDatabaseStore second = new(fixture.Dispatcher, file);
        await first.LoadAsync(); await second.LoadAsync();
        await using FileStream held = File.Create(file + ".tmp");
        RecentDatabase a = new(fixture.DatabasePath, "a", DateTimeOffset.UtcNow, null, RecentDatabaseState.ClosedCleanly);
        await Task.WhenAll(first.RecordAsync(a), second.RecordAsync(a with { DirectoryPath = Path.Combine(fixture.Root, "b"), Name = "b" }));
        await first.LoadAsync(); Assert.Equal(2, first.Items.Count);
        Assert.Contains(first.Items, item => item.Name == "a"); Assert.Contains(first.Items, item => item.Name == "b");
        Assert.DoesNotContain(Directory.GetFiles(fixture.Root), path => Path.GetFileName(path).StartsWith("recent.json.", StringComparison.Ordinal) && !path.EndsWith(".lock", StringComparison.Ordinal) && !path.EndsWith(".tmp", StringComparison.Ordinal));
    });

    [Fact]
    public Task Recent_keys_normalize_relative_paths_separators_and_windows_case() => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new();
        using RecentDatabaseStore recent = new(fixture.Dispatcher, Path.Combine(fixture.Root, "recent.json"));
        RecentDatabase a = new(fixture.DatabasePath, "a", DateTimeOffset.UtcNow, null, RecentDatabaseState.ClosedCleanly);
        await recent.RecordAsync(a);
        await recent.RecordAsync(a with { DirectoryPath = Path.GetRelativePath(Environment.CurrentDirectory, fixture.DatabasePath) + Path.DirectorySeparatorChar });
        if (OperatingSystem.IsWindows()) { await recent.RecordAsync(a with { DirectoryPath = fixture.DatabasePath.ToUpperInvariant() }); }
        Assert.Single(recent.Items);
        await recent.RemoveAsync(fixture.DatabasePath + Path.DirectorySeparatorChar); Assert.Empty(recent.Items);
    });

    [Fact]
    public Task Close_does_not_wait_for_a_job_backlog_before_engine_cancellation() => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new(); await fixture.OpenAsync();
        fixture.Events.OnEvent(new(1, DateTimeOffset.UtcNow, "default", 1, EngineEventKind.CompactionBegin,
            new JobEventData(12, JobStatus.Running, [], [], 1234, 0, TimeSpan.Zero), null, null, null));
        CloseSummary? closed = await fixture.Session.CloseAsync().WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.True(closed?.Clean); Assert.Equal(SessionState.Closed, fixture.Session.Status.State);
        Assert.True((await fixture.OpenAsync(OpenMode.OpenExisting)).Succeeded);
    });

    [Fact]
    public Task Close_deadline_really_cancels_inflight_work_before_disposal() => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new(); FakeTimeProvider time = new();
        await using DatabaseSession session = new(fixture.Dispatcher, fixture.Recent, fixture.Events, time);
        await session.OpenAsync(new(fixture.DatabasePath, OpenMode.CreateNew, DatabaseOptionsModel.Default));
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<int> work = session.RunAsync<int>(async (_, token) => { started.SetResult(); await Task.Delay(Timeout.InfiniteTimeSpan, token); return 1; });
        await started.Task.WaitAsync(TestContext.Current.CancellationToken);
        CancelableResource resource = new(work); session.Register(resource);
        Task<CloseSummary?> close = session.CloseAsync();
        Assert.False(close.IsCompleted); time.Advance(TimeSpan.FromSeconds(5));
        await close.WaitAsync(TestContext.Current.CancellationToken);
        Assert.True(resource.Canceled); Assert.NotNull(session.Notice); Assert.Equal(SessionState.Closed, session.Status.State);
        Assert.True((await fixture.OpenAsync(OpenMode.OpenExisting)).Succeeded);
    });

    [Fact]
    public Task Probe_wraps_engine_errors_at_the_service_boundary() => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new(); await fixture.OpenAsync(); await fixture.Session.CloseAsync();
        // Inspection accepts directory paths too; an invalid nested CURRENT raises engine corruption.
        string nested = Path.Combine(fixture.DatabasePath, "nested"); Directory.CreateDirectory(nested);
        await File.WriteAllTextAsync(Path.Combine(fixture.DatabasePath, "CURRENT"), "nested\n", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(nested, "CURRENT"), "bad\n", TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<DatabaseOperationException>(() => fixture.Session.ProbeAsync(fixture.DatabasePath, TestContext.Current.CancellationToken));
    });

    [Fact]
    public Task Unexpected_open_failure_cleans_up_the_handle_and_leaves_closed_state() => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new();
        await using DatabaseSession session = new(fixture.Dispatcher, fixture.Recent, new(), new ThrowOnceClock());
        OpenOutcome outcome = await session.OpenAsync(new(fixture.DatabasePath, OpenMode.CreateNew, DatabaseOptionsModel.Default));
        Assert.False(outcome.Succeeded); Assert.Equal(SessionState.Closed, session.Status.State);
        Assert.True((await fixture.OpenAsync(OpenMode.OpenExisting)).Succeeded);
    });

    [Fact]
    public Task Committed_write_keeps_success_when_session_changes_before_delivery() => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new(); await fixture.OpenAsync();
        ChangedAccess access = new(fixture.Session);
        WriteOutcome outcome = await new KeyWriter(access).PutAsync("a"u8.ToArray(), "b"u8.ToArray());
        Assert.True(outcome.Succeeded); Assert.True(outcome.SessionChanged); Assert.Contains("committed", outcome.Message, StringComparison.Ordinal);
        await using IKeyBrowseSession browse = await fixture.Browser.StartAsync(KeyQuery.All, null, 10);
        Assert.Single((await browse.FirstAsync()).Rows);
    });

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(11)]
    [InlineData(40)]
    [InlineData(45)]
    public Task Complete_forward_reverse_walk_and_seek_previous(int count) => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new(); await fixture.OpenAsync();
        await fixture.Writer.ApplyBatchAsync(Enumerable.Range(0, count).Select(index => new BatchOperation(BatchOperationKind.Put, new byte[] { (byte)index }, new byte[] { 1 })).ToArray());
        await using IKeyBrowseSession browse = await fixture.Browser.StartAsync(KeyQuery.All, null, 10);
        List<int> forward = []; KeyPage page = await browse.FirstAsync();
        while (true)
        {
            forward.AddRange(page.Rows.Select(row => (int)row.Key.Span[0]));
            Assert.All(page.Rows, row => Assert.Equal((long)row.Key.Span[0] + 1, row.Ordinal));
            if (!page.HasNext) { break; }
            page = await browse.NextAsync();
        }
        Assert.Equal(Enumerable.Range(0, count), forward);
        List<int> backward = []; page = await browse.LastAsync();
        while (true) { backward.InsertRange(0, page.Rows.Select(row => (int)row.Key.Span[0])); if (!page.HasPrevious) { break; } page = await browse.PreviousAsync(); }
        Assert.Equal(forward, backward);
        if (count > 11)
        {
            await browse.SeekAsync(new byte[] { 11 });
            Assert.Equal(Enumerable.Range(1, 10), (await browse.PreviousAsync()).Rows.Select(row => (int)row.Key.Span[0]));
        }
    });

    [Theory]
    [InlineData(97)]
    [InlineData(255)]
    public Task Prefix_with_trailing_ff_works_without_a_configured_extractor(byte start) => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new(); await fixture.OpenAsync();
        byte[] prefix = [start, 255];
        await fixture.Writer.ApplyBatchAsync(Enumerable.Range(0, 25).Select(index => new BatchOperation(BatchOperationKind.Put, new byte[] { start, 255, (byte)index }, new byte[] { 1 })).Append(new(BatchOperationKind.Put, new byte[] { start, 254 }, new byte[] { 2 })).ToArray());
        await using IKeyBrowseSession browse = await fixture.Browser.StartAsync(new(KeyScanMode.Prefix, null, null, prefix, null), null, 10);
        KeyPage first = await browse.FirstAsync(); Assert.Equal(10, first.Rows.Count); Assert.Equal(0, first.Rows[0].Key.Span[2]);
        KeyPage next = await browse.NextAsync(); Assert.Equal(10, next.Rows[0].Key.Span[2]);
        KeyPage last = await browse.LastAsync(); Assert.Equal(24, last.Rows[^1].Key.Span[2]);
        Assert.All(last.Rows, row => Assert.True(row.Key.Span.StartsWith(prefix)));
    });

    private sealed class ChangedAccess(IDatabaseAccess inner) : IDatabaseAccess
    {
        private bool _changed;
        public long SessionId => inner.SessionId + (_changed ? 1 : 0);
        public bool IsReadOnly => inner.IsReadOnly;
        public void Register(IAsyncDisposable resource) => inner.Register(resource);
        public void Unregister(IAsyncDisposable resource) => inner.Unregister(resource);
        public Task<T> RunAsync<T>(Func<StratumDb, CancellationToken, T> work, CancellationToken cancellationToken = default) => inner.RunAsync(work, cancellationToken);
        public async Task<T> RunAsync<T>(Func<StratumDb, CancellationToken, ValueTask<T>> work, CancellationToken cancellationToken = default)
        {
            T result = await inner.RunAsync(work, cancellationToken); _changed = true; return result;
        }
    }
    private sealed class ThrowOnceClock : TimeProvider
    {
        private bool _thrown;
        public override DateTimeOffset GetUtcNow()
        {
            if (!_thrown) { _thrown = true; throw new NotSupportedException("clock unavailable"); }
            return DateTimeOffset.UtcNow;
        }
    }
    private sealed class CancelableResource(Task work) : IAsyncDisposable
    {
        public bool Canceled { get; private set; }
        public async ValueTask DisposeAsync()
        {
            try { await work; }
            catch (OperationCanceledException) { Canceled = true; }
        }
    }
}
