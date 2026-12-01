using Stratum.Studio.Controls;
using Stratum.Studio.Services.Workloads;
using Stratum.Studio.Tests.Infrastructure;
using Stratum.Studio.ViewModels.Lsm;
using Stratum.Studio.ViewModels.Workloads;

namespace Stratum.Studio.Tests.ViewModels;

public sealed partial class EnginePagesViewModelTests
{
    [Fact]
    public async Task Lsm_refresh_keeps_maintenance_error_until_superseded()
    {
        FakeDatabaseSession session = new(); session.OpenSession("db", "db");
        ProjectionDouble projection = new(); MaintenanceDouble maintenance = new() { Outcome = new(false, "Flush failed.") };
        using LsmViewModel model = new(projection, maintenance, new InspectionDouble(), session, new NavigationDouble(), TimeProvider.System);
        await model.FlushCommand.ExecuteAsync(null);
        await model.RefreshCommand.ExecuteAsync(null); await model.RefreshCommand.ExecuteAsync(null);
        Assert.Equal("Flush failed.", model.ErrorMessage);
        projection.LastError = "Projection failed."; await model.RefreshCommand.ExecuteAsync(null);
        Assert.Equal("Projection failed.", model.ErrorMessage);
        projection.LastError = null; await model.RefreshCommand.ExecuteAsync(null);
        Assert.Equal("Projection failed.", model.ErrorMessage);
        maintenance.Outcome = new(false, "Compaction failed."); await model.CompactRangeCommand.ExecuteAsync(null);
        await model.RefreshCommand.ExecuteAsync(null); Assert.Equal("Compaction failed.", model.ErrorMessage);
        maintenance.Outcome = new(true, null); await model.FlushCommand.ExecuteAsync(null);
        Assert.Null(model.ErrorMessage);
    }

    [Theory]
    [InlineData((int)WorkloadRunState.Succeeded, "Completed", (int)BadgeKind.Valid)]
    [InlineData((int)WorkloadRunState.Canceled, "Canceled", (int)BadgeKind.Neutral)]
    [InlineData((int)WorkloadRunState.Failed, "Failed: disk full", (int)BadgeKind.Corruption)]
    public async Task Workload_idle_badge_keeps_latest_outcome(int stateValue, string text, int kind)
    {
        var state = (WorkloadRunState)stateValue;
        FakeDatabaseSession session = new(); session.OpenSession("db", "db"); WorkloadDouble runner = new();
        using WorkloadLabViewModel model = new(runner, session, new NavigationDouble(), new FileDouble(), TimeProvider.System);
        Assert.Null(model.LastOutcome); Assert.Null(model.RunBadge);
        List<string?> changed = []; model.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        model.ConfirmTargetCommand.Execute(null); await model.RunCommand.ExecuteAsync(null);
        runner.Outcome = state; runner.Error = state == WorkloadRunState.Failed ? "disk full" : null;
        await model.RunCommand.ExecuteAsync(null);
        Assert.Equal(WorkloadRunState.Idle, model.RunState); Assert.False(model.IsBusy);
        Assert.Same(runner.Results[0], model.LastOutcome); Assert.NotNull(model.LastOutcome); Assert.Equal(state, model.LastOutcome.State);
        Assert.Equal(text, model.RunBadge!.Text); Assert.Equal((BadgeKind)kind, model.RunBadge.Kind);
        Assert.Contains(nameof(model.LastOutcome), changed); Assert.Contains(nameof(model.RunBadge), changed);
        runner.Progress = null;
        Assert.Contains("Run #2", model.RunTitle, StringComparison.Ordinal);
        runner.Drain(); Assert.Equal("Draining", model.RunBadge.Text);
        Assert.Equal(state, model.LastOutcome.State);
    }
}
