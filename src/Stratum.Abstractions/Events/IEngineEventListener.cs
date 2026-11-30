namespace Stratum;

/// <summary>
/// Receives engine events. One listener is configured per database lifetime.
/// </summary>
/// <remarks>
/// Callbacks run serially on the event dispatcher, off all storage paths. Events are observational: they never
/// acknowledge writes or control retention, and the bounded queue may drop the oldest events. Exceptions thrown by
/// the callback are caught, counted and retained as the last listener error.
/// </remarks>
public interface IEngineEventListener
{
    /// <summary>
    /// Handles one event.
    /// </summary>
    /// <param name="value">The immutable event.</param>
    void OnEvent(EngineEvent value);
}
