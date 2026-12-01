using Stratum.Studio.Services.Inspection;
using Stratum.Studio.Services.Navigation;
using Stratum.Studio.Services.Ui;
using Stratum.Studio.Services.Workloads;
using Stratum.Studio.Tests.Infrastructure;
using Stratum.Studio.ViewModels.Inspection;
using Stratum.Studio.ViewModels.Lsm;
using Stratum.Studio.ViewModels.Workloads;

namespace Stratum.Studio.Tests.ViewModels;

public sealed partial class EnginePagesViewModelTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Export_failures_are_user_facing_including_stream_disposal(bool disposal)
    {
        FakeDatabaseSession session = new(); session.OpenSession("database", "database");
        ThrowingSaver saver = new(disposal);
        await using WalInspectorViewModel wal = new(new DesignInspection(), new FileDouble(), saver, session, new NavigationDouble());
        await wal.OnNavigatedToAsync(new LogTarget.Path("file.log"), TestContext.Current.CancellationToken);
        await wal.ExportFindingsCommand.ExecuteAsync(null);
        Assert.Equal("export probe", wal.ErrorMessage);
        WorkloadDouble runner = new();
        using WorkloadLabViewModel lab = new(runner, session, new NavigationDouble(), saver, TimeProvider.System);
        lab.ConfirmTargetCommand.Execute(null); await lab.RunCommand.ExecuteAsync(null);
        await lab.ExportAllCommand.ExecuteAsync(null);
        Assert.Equal("export probe", lab.ErrorMessage);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Verification_failure_or_cancel_resets_the_badge(bool cancel)
    {
        FakeDatabaseSession session = new(); session.OpenSession("database", "database");
        VerifyProbe inspector = new(cancel);
        await using SstInspectorViewModel sst = new(inspector, new FileDouble(), new NavigationDouble(), session);
        await sst.OnNavigatedToAsync(new SstTarget.Path("file.sst"), TestContext.Current.CancellationToken);
        Task verify = sst.VerifyCommand.ExecuteAsync(null);
        await inspector.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        if (cancel) { sst.VerifyCommand.Cancel(); }
        await verify;
        Assert.Null(sst.VerifyBadge); Assert.False(sst.IsVerifying);
        Assert.Equal(cancel ? null : "verify probe", sst.ErrorMessage);
        VerifyProbe logInspector = new(cancel);
        await using WalInspectorViewModel wal = new(logInspector, new FileDouble(), new FileDouble(), session, new NavigationDouble());
        await wal.OnNavigatedToAsync(new LogTarget.Path("file.log"), TestContext.Current.CancellationToken);
        Task logVerify = wal.VerifyCommand.ExecuteAsync(null);
        await logInspector.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        if (cancel) { wal.VerifyCommand.Cancel(); }
        await logVerify;
        Assert.False(wal.IsBusy); Assert.Equal(cancel ? null : "verify probe", wal.ErrorMessage);
    }
    [Fact]
    public async Task Opening_another_file_cancels_verification_before_release()
    {
        FakeDatabaseSession session = new(); session.OpenSession("database", "database");
        VerifyProbe inspector = new(true);
        await using SstInspectorViewModel sst = new(inspector, new FileDouble(), new NavigationDouble(), session);
        await sst.OnNavigatedToAsync(new SstTarget.Path("file.sst"), TestContext.Current.CancellationToken);
        Task verify = sst.VerifyCommand.ExecuteAsync(null);
        await inspector.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await sst.OnNavigatedToAsync(new SstTarget.Path("other.sst"), TestContext.Current.CancellationToken);
        await verify.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        Assert.Null(sst.ErrorMessage);
    }
    [Fact]
    public async Task Closing_the_session_cancels_live_verification()
    {
        FakeDatabaseSession session = new(); session.OpenSession("database", "database");
        VerifyProbe inspector = new(true, true);
        await using SstInspectorViewModel sst = new(inspector, new FileDouble(), new NavigationDouble(), session);
        await sst.OnNavigatedToAsync(new SstTarget.Live(1), TestContext.Current.CancellationToken);
        Task verify = sst.VerifyCommand.ExecuteAsync(null);
        await inspector.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await session.CloseAsync(TestContext.Current.CancellationToken);
        await verify.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        Assert.Null(sst.VerifyBadge); Assert.Null(sst.ErrorMessage);
    }
    [Fact]
    public async Task Wal_list_refreshes_when_a_database_opens_while_visible()
    {
        FakeDatabaseSession session = new();
        await using WalInspectorViewModel wal = new(new InspectionDouble(), new FileDouble(), new FileDouble(), session, new NavigationDouble());
        session.OpenSession("database", "database");
        Assert.Single(wal.LiveFiles);
    }
    [Fact]
    public void Invalid_input_has_one_message_per_field_and_unknown_units_are_rejected()
    {
        FakeDatabaseSession session = new();
        using WorkloadLabViewModel lab = new(new WorkloadDouble(), session, new NavigationDouble(), new FileDouble(), TimeProvider.System);
        lab.WorkersText = "bad";
        Assert.Single(lab.Issues, i => i.Field == "Workers");
        lab.DurationText = "1 ms";
        Assert.Single(lab.Issues, i => i.Field == "Duration");
    }
    [Fact]
    public async Task Unchanged_projection_does_not_reset_or_recreate_event_rows()
    {
        FakeDatabaseSession session = new();
        ProjectionDouble projection = new() { RecentEvents = [new(5, DateTimeOffset.UnixEpoch, EngineEventKind.WalRolled, "roll")] };
        using LsmViewModel lsm = new(projection, new MaintenanceDouble(), new InspectionDouble(), session, new NavigationDouble(), TimeProvider.System);
        object original = Assert.Single(lsm.Events); int changes = 0;
        lsm.Events.CollectionChanged += (_, _) => changes++;
        await projection.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Same(original, Assert.Single(lsm.Events)); Assert.Equal(0, changes);
        projection.RecentEvents = [new(6, DateTimeOffset.UnixEpoch, EngineEventKind.WalRolled, "next"), .. projection.RecentEvents];
        await projection.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, changes); Assert.Same(original, lsm.Events[1]);
    }
    private sealed class ThrowingSaver(bool disposal) : IFileSaver
    {
        public Task<Stream?> CreateAsync(string title, string suggestedName, FileFilter filter, CancellationToken cancellationToken = default) =>
            disposal ? Task.FromResult<Stream?>(new FailingDisposalStream()) : Task.FromException<Stream?>(new UnauthorizedAccessException("export probe"));
    }
    private sealed class FailingDisposalStream : MemoryStream
    {
        public override async ValueTask DisposeAsync() { await base.DisposeAsync(); throw new IOException("export probe"); }
    }
    private sealed class VerifyProbe(bool cancel, bool live = false) : ISstInspector, ISstInspectionSession, ILogInspector, ILogInspectionSession
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        LogOverview ILogInspectionSession.Overview => new DesignLog("file.log").Overview;
        public Task<IReadOnlyList<LogFileItem>> ListLiveAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<LogFileItem>>([]);
        public Task<InspectionOutcome<ILogInspectionSession>> OpenLiveAsync(LogFileItem file, CancellationToken cancellationToken = default) => ((ILogInspector)this).OpenFileAsync(file.FilePath, cancellationToken);
        Task<InspectionOutcome<ILogInspectionSession>> ILogInspector.OpenFileAsync(string path, CancellationToken cancellationToken) => Task.FromResult(new InspectionOutcome<ILogInspectionSession>(this, null));
        public Task<IReadOnlyList<LogEntryInfo>> ReadEntriesAsync(int recordOrdinal, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<VersionEditInfo?> ReadVersionEditAsync(int recordOrdinal, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public SstOverview Overview => new DesignSst().Overview with { Origin = live ? InspectionOrigin.LiveFile : InspectionOrigin.Standalone };
        public Task<InspectionOutcome<ISstInspectionSession>> OpenLiveAsync(ulong fileNumber, CancellationToken cancellationToken = default) => OpenFileAsync("file.sst", cancellationToken);
        public Task<InspectionOutcome<ISstInspectionSession>> OpenFileAsync(string path, CancellationToken cancellationToken = default) => Task.FromResult(new InspectionOutcome<ISstInspectionSession>(this, null));
        public Task<SstEntryPage> ReadBlockAsync(int blockOrdinal, int maxEntries = 512, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public async Task<VerifyResult> VerifyAsync(CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            if (cancel) { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); }
            throw new UnauthorizedAccessException("verify probe");
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
