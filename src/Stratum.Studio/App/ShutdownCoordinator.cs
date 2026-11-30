using System.Globalization;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Logging;
using CommunityToolkit.Mvvm.ComponentModel;
using Stratum.Studio.Services.Sessions;

namespace Stratum.Studio.App;

/// <summary>
/// Holds application shutdown until it is safe. The first request asks for confirmation when a
/// pending batch would be lost (the shared pending-work interaction shows the in-window dialog);
/// keeping the batch cancels the shutdown. Otherwise the coordinator reports that the Studio is
/// closing, disposes the service container (the session drains its bounded background work and
/// awaits the final database disposal) and then resumes the shutdown, with exit code 1 when
/// disposal failed. Every request is canceled while confirmation or disposal is in progress.
/// </summary>
internal sealed partial class ShutdownCoordinator : ObservableObject
{
    private readonly Func<CancellationToken, Task<bool>> _confirm;
    private readonly Func<ValueTask> _dispose;
    private readonly Action<int> _shutdown;
    private readonly IDatabaseSession? _session;
    private Task? _running;
    private bool _completed;

    /// <summary>Creates the coordinator.</summary>
    /// <param name="confirm">Asks whether pending work may be discarded; <see langword="false"/> keeps the Studio open.</param>
    /// <param name="dispose">Releases the services; runs once.</param>
    /// <param name="shutdown">Resumes the shutdown with an exit code.</param>
    /// <param name="session">The session whose drain progress is reported while closing.</param>
    public ShutdownCoordinator(Func<CancellationToken, Task<bool>> confirm, Func<ValueTask> dispose, Action<int> shutdown, IDatabaseSession? session = null)
    {
        ArgumentNullException.ThrowIfNull(confirm);
        ArgumentNullException.ThrowIfNull(dispose);
        ArgumentNullException.ThrowIfNull(shutdown);
        _confirm = confirm;
        _dispose = dispose;
        _shutdown = shutdown;
        _session = session;
    }

    /// <summary>Gets a value indicating whether the Studio is closing; drives the closing indicator.</summary>
    [ObservableProperty]
    public partial bool IsClosing { get; private set; }

    /// <summary>Gets what the close is waiting for, for example the pending writes being drained.</summary>
    [ObservableProperty]
    public partial string ClosingText { get; private set; } = "Closing the database";

    /// <summary>Gets a value indicating whether disposal finished and shutdown may proceed.</summary>
    public bool IsCompleted => _completed;

    /// <summary>Gets the error disposal ended with, if any.</summary>
    public Exception? DisposalError { get; private set; }

    /// <summary>
    /// Handles one shutdown request: cancels it unless disposal already completed, and starts the
    /// confirmation and disposal on the first request. Returns the running task so callers can
    /// observe completion.
    /// </summary>
    public Task OnShutdownRequested(ShutdownRequestedEventArgs request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_completed)
        {
            return Task.CompletedTask;
        }

        request.Cancel = true;

        // An attempt that ended without closing (the batch was kept, or another confirmation was
        // already open) is finished; the next request starts a fresh one. Once closing started,
        // every request joins it.
        if (_running is null || (_running.IsCompleted && !IsClosing))
        {
            _running = ConfirmThenShutdownAsync();
        }

        return _running;
    }

    private async Task ConfirmThenShutdownAsync()
    {
        if (!await _confirm(CancellationToken.None))
        {
            // The pending batch is kept; the Studio stays open and the next request asks again.
            return;
        }

        IsClosing = true;
        UpdateClosingText();
        if (_session is not null)
        {
            _session.StatusChanged += OnSessionStatusChanged;
        }

        int exitCode = 0;
        try
        {
            await _dispose();
        }
        catch (Exception error)
        {
            DisposalError = error;
            exitCode = 1;
            Logger.TryGet(LogEventLevel.Error, LogArea.Control)?.Log(this, "Closing the database during shutdown failed: {Error}", error);
        }
        finally
        {
            if (_session is not null)
            {
                _session.StatusChanged -= OnSessionStatusChanged;
            }
        }

        _completed = true;
        _shutdown(exitCode);
    }

    private void OnSessionStatusChanged(object? sender, EventArgs e) => UpdateClosingText();

    private void UpdateClosingText()
    {
        PendingWork work = _session?.Status.ClosingWork ?? PendingWork.None;
        ClosingText = work.IsIdle
            ? "Closing the database"
            : string.Create(
                CultureInfo.InvariantCulture,
                $"Draining {work.WriteRequests:N0} pending writes · {work.ImmutableMemTables} immutable MemTables · {work.RunningJobs} running jobs");
    }
}
