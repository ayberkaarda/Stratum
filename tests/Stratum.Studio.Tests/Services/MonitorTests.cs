using Stratum.Studio.Services.Engine;
using Stratum.Studio.Tests.Infrastructure;
using Xunit;

namespace Stratum.Studio.Tests.Services;

public sealed class MonitorTests
{
    [Fact]
    public Task Tracks_jobs_gaps_and_current_session_samples() => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new();
        using EngineMonitor monitor = new(fixture.Session, fixture.Events, fixture.Dispatcher, TimeProvider.System);
        Assert.Null(monitor.Current); await fixture.OpenAsync();
        JobEventData job = new(91, JobStatus.Running, [], [], 1234, 0, TimeSpan.Zero);
        fixture.Events.OnEvent(new(1, DateTimeOffset.UtcNow, "default", 1, EngineEventKind.FlushBegin, job, null, null, null));
        await monitor.RefreshAsync();
        Assert.NotNull(monitor.Current); Assert.Equal(91UL, Assert.Single(monitor.Current.RunningJobs).JobId); Assert.Equal(1234, monitor.Current.RunningJobs[0].InputBytes);
        fixture.Events.OnEvent(new(4, DateTimeOffset.UtcNow, "default", 1, EngineEventKind.FlushEnd, job with { Status = JobStatus.Succeeded }, null, null, null));
        await monitor.RefreshAsync(); Assert.Empty(monitor.Current.RunningJobs); Assert.Equal(2, monitor.Current.EventsDropped); Assert.Equal(2, monitor.Current.EventsObserved);
        Assert.Equal(fixture.Session.SessionId, monitor.Current.SessionId); Assert.Equal(fixture.Session.Options.MemTableBytes, monitor.Current.MemTableBudgetBytes);
        await fixture.Session.CloseAsync(); Assert.Null(monitor.Current);
    });
}
