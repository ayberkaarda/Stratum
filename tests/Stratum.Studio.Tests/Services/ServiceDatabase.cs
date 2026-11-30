using Stratum.Studio.Services.Engine;
using Stratum.Studio.Services.Keys;
using Stratum.Studio.Services.Sessions;
using Stratum.Studio.Services.Snapshots;
using Stratum.Studio.Services.Writes;
using Stratum.Studio.Tests.Infrastructure;

namespace Stratum.Studio.Tests.Services;

internal sealed class ServiceDatabase : IAsyncDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("stratum-studio-");
    public string Root => _directory.FullName;
    public string DatabasePath => Path.Combine(Root, "database");
    public InlineUiDispatcher Dispatcher { get; } = new();
    public FakeRecentDatabaseStore Recent { get; } = new();
    public EngineEventHub Events { get; } = new();
    public DatabaseSession Session { get; }
    public SnapshotService Snapshots { get; }
    public KeyBrowser Browser { get; }
    public KeyWriter Writer { get; }
    public ServiceDatabase()
    {
        Session = new(Dispatcher, Recent, Events, TimeProvider.System);
        Snapshots = new(Session, Dispatcher);
        Browser = new(Session, Snapshots, Dispatcher);
        Writer = new(Session);
    }
    public Task<OpenOutcome> OpenAsync(OpenMode mode = OpenMode.CreateNew, DatabaseOptionsModel? options = null) => Session.OpenAsync(new(DatabasePath, mode, options ?? DatabaseOptionsModel.Default));
    public async ValueTask DisposeAsync()
    {
        await Session.DisposeAsync();
        if (!_directory.Name.StartsWith("stratum-studio-", StringComparison.Ordinal) || _directory.Parent?.FullName != Path.TrimEndingDirectorySeparator(Path.GetTempPath())) { throw new InvalidOperationException("Unexpected test directory."); }
        _directory.Delete(true);
    }
}
