using Stratum.Studio.Services.Engine;
using Stratum.Studio.Services.Sessions;
using Stratum.Studio.Services.Threading;
using Stratum.Studio.Tests.Infrastructure;

namespace Stratum.Studio.Tests.Services;

public sealed class MonitorReviewTests
{
    [Fact]
    public Task Periodic_polling_publishes_on_the_real_ui_dispatcher() => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new();
        AvaloniaUiDispatcher dispatcher = new();
        await using DatabaseSession session = new(dispatcher, fixture.Recent, fixture.Events, TimeProvider.System);
        await session.OpenAsync(new(fixture.DatabasePath, OpenMode.CreateNew, DatabaseOptionsModel.Default));
        FakeTimeProvider time = new();
        using EngineMonitor monitor = new(session, fixture.Events, dispatcher, time);
        await time.TimerCreated.Task.WaitAsync(TestContext.Current.CancellationToken);
        TaskCompletionSource sample = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool onUi = false;
        monitor.StatusChanged += (_, _) => { onUi = dispatcher.CheckAccess(); sample.TrySetResult(); };
        time.Advance(TimeSpan.FromSeconds(1));
        await sample.Task.WaitAsync(TestContext.Current.CancellationToken);
        Assert.True(onUi); Assert.NotNull(monitor.Current); Assert.Equal(session.SessionId, monitor.Current.SessionId);
        await session.CloseAsync(); Assert.Null(monitor.Current);
    });

    [Fact]
    public Task Refresh_bursts_share_one_inflight_sample_and_close_discards_it() => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new(); await fixture.OpenAsync();
        GatedDispatcher dispatcher = new();
        using EngineMonitor monitor = new(fixture.Session, fixture.Events, dispatcher, TimeProvider.System);
        Task first = monitor.RefreshAsync();
        await dispatcher.Arrived.Task.WaitAsync(TestContext.Current.CancellationToken);
        Task[] burst = Enumerable.Range(0, 100).Select(_ => monitor.RefreshAsync()).ToArray();
        Assert.All(burst, task => Assert.Same(first, task));
        Assert.Equal(1, dispatcher.Invocations);
        await fixture.Session.CloseAsync();
        dispatcher.Resume(); await first; await Task.WhenAll(burst);
        Assert.Null(monitor.Current); Assert.Equal(1, dispatcher.Invocations);
    });

    [Fact]
    public Task Background_job_event_burst_posts_one_refresh_to_the_ui() => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new(); await fixture.OpenAsync();
        GatedDispatcher dispatcher = new(); FakeTimeProvider time = new();
        using EngineMonitor monitor = new(fixture.Session, fixture.Events, dispatcher, time);
        await time.TimerCreated.Task.WaitAsync(TestContext.Current.CancellationToken);
        JobEventData job = new(91, JobStatus.Running, [], [], 1234, 0, TimeSpan.Zero);
        await Task.Run(() =>
        {
            for (ulong index = 1; index <= 100; index++) { fixture.Events.OnEvent(new(index, DateTimeOffset.UtcNow, "default", 1, EngineEventKind.FlushBegin, job, null, null, null)); }
        }, TestContext.Current.CancellationToken);
        await dispatcher.Posted.Task.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, dispatcher.Posts); Assert.True(dispatcher.PostWasOnUi);
        time.Advance(TimeSpan.FromMilliseconds(100));
        await dispatcher.Arrived.Task.WaitAsync(TestContext.Current.CancellationToken);
        await fixture.Session.CloseAsync(); dispatcher.Resume();
        Assert.Null(monitor.Current);
    });

    private sealed class GatedDispatcher : IUiDispatcher
    {
        private readonly AvaloniaUiDispatcher _ui = new();
        private readonly TaskCompletionSource _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Action? _pending;
        public TaskCompletionSource Arrived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Invocations { get; private set; }
        public int Posts { get; private set; }
        public bool PostWasOnUi { get; private set; }
        public TaskCompletionSource Posted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool CheckAccess() => _ui.CheckAccess();
        public void Post(Action action)
        {
            Interlocked.Increment(ref _posts);
            _ui.Post(() => { Posts = _posts; PostWasOnUi = _ui.CheckAccess(); action(); Posted.TrySetResult(); });
        }
        private int _posts;
        public Task InvokeAsync(Action action)
        {
            Invocations++; _pending = action; Arrived.TrySetResult(); return _completed.Task;
        }
        public void Resume() { _pending!(); _completed.SetResult(); }
    }
}
