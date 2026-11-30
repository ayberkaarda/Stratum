using Stratum.Engine.Cache;
using Stratum.Engine.Diagnostics;
using Stratum.Engine.IO;

namespace Stratum.Engine.Version;

/// <summary>Collects unreferenced files with coalesced background passes and bounded deletion retries.</summary>
internal sealed class ObsoleteFileCollector : IAsyncDisposable
{
    private readonly IFileSystem _fileSystem;
    private readonly string _directory;
    private readonly VersionSet _versions;
    private readonly TableCache _tableCache;
    private readonly IEngineEventSink _events;
    private readonly Lock _pass = new();
    private readonly Lock _gate = new();
    private readonly ITimer _timer;
    private readonly bool _manualCollection;
    private Task _running = Task.CompletedTask;
    private int _retryMilliseconds = 100;
    private bool _requested;
    private bool _disposed;

    public ObsoleteFileCollector(IFileSystem fileSystem, string directory, VersionSet versions, TableCache tableCache,
        IEngineEventSink events, TimeProvider timeProvider, bool manualCollection = false)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        ArgumentException.ThrowIfNullOrEmpty(directory);
        ArgumentNullException.ThrowIfNull(versions);
        ArgumentNullException.ThrowIfNull(tableCache);
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(timeProvider);
        _fileSystem = fileSystem; _directory = directory; _versions = versions; _tableCache = tableCache; _events = events;
        _manualCollection = manualCollection;
        _timer = timeProvider.CreateTimer(_ => Schedule(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        versions.SetObsoleteFileListener(Schedule);
    }

    public void CollectNow()
    {
        lock (_pass)
        {
            lock (_gate) { if (_disposed || _versions.Failure is not null) { return; } }
            HashSet<ulong> live = []; HashSet<ulong> pending = [];
            _versions.CaptureLiveFiles(live, pending, out ulong log, out ulong manifest);
            bool deleted = false;
            bool failed = false;
            try
            {
                foreach (string path in _fileSystem.ListFiles(_directory))
                {
                    if (_versions.Failure is not null) { return; }
                    string name = Path.GetFileName(path);
                    if (!DatabaseFileNames.TryParse(name, out DatabaseFileKind kind, out long parsed)) { continue; }
                    ulong number = (ulong)parsed;
                    if (pending.Contains(number)) { continue; }
                    bool obsolete = kind switch
                    {
                        DatabaseFileKind.Table => !live.Contains(number),
                        DatabaseFileKind.Log => number < log,
                        DatabaseFileKind.Manifest => number != manifest,
                        DatabaseFileKind.Temporary => true,
                        _ => false,
                    };
                    if (!obsolete || !_versions.IsObsolete(kind, number)) { continue; }
                    try
                    {
                        if (kind == DatabaseFileKind.Table) { _tableCache.Evict(number); }
                        _fileSystem.DeleteFile(path); deleted = true;
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    { failed = true; Report(name); }
                }
                if (deleted) { _fileSystem.SyncDirectory(_directory); }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { failed = true; Report(null); }
            lock (_gate)
            {
                if (failed && !_disposed && _versions.Failure is null)
                {
                    _timer.Change(TimeSpan.FromMilliseconds(_retryMilliseconds), Timeout.InfiniteTimeSpan);
                    _retryMilliseconds = Math.Min(30000, _retryMilliseconds * 2);
                }
                else { _retryMilliseconds = 100; }
            }
        }
    }

    private void Report(string? name) => _events.Publish(EngineEventKind.BackgroundError,
        error: new ErrorEventData("file-deletion", "Io", "Obsolete file collection failed.", name));

    public void Schedule()
    {
        lock (_gate)
        {
            if (_disposed || _versions.Failure is not null) { return; }
            _requested = true;
            if (!_manualCollection && _running.IsCompleted) { _running = Task.Run(Run); }
        }
    }

    private void Run()
    {
        while (true)
        {
            lock (_gate)
            {
                if (_disposed || !_requested) { _running = Task.CompletedTask; return; }
                _requested = false;
            }
            CollectNow();
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task running;
        lock (_gate) { _disposed = true; running = _running; }
        await _timer.DisposeAsync().ConfigureAwait(false);
        await running.ConfigureAwait(false);
        lock (_pass) { /* Wait for a synchronous collection pass to finish. */ }
    }
}
