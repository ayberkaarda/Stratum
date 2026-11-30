namespace Stratum.Studio.Services.Threading;

/// <summary>
/// Marshals work onto the UI thread. Services raise their change notifications through it, so view
/// models only ever observe state on the UI thread; tests substitute an inline implementation.
/// </summary>
internal interface IUiDispatcher
{
    /// <summary>Returns <see langword="true"/> when the caller already runs on the UI thread.</summary>
    bool CheckAccess();

    /// <summary>Queues <paramref name="action"/> on the UI thread without waiting for it.</summary>
    void Post(Action action);

    /// <summary>Runs <paramref name="action"/> on the UI thread and completes when it has run.</summary>
    Task InvokeAsync(Action action);
}
