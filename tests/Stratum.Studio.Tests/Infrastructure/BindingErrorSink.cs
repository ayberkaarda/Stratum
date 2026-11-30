using Avalonia.Logging;

namespace Stratum.Studio.Tests.Infrastructure;

/// <summary>
/// Collects binding warnings and errors reported by Avalonia, so view tests can assert that every
/// binding of a rendered view resolved. Install it with <see cref="Capture"/> around a render.
/// </summary>
internal sealed class BindingErrorSink : ILogSink
{
    private readonly List<string> _messages = [];
    private readonly ILogSink? _previous;

    private BindingErrorSink(ILogSink? previous)
    {
        _previous = previous;
    }

    /// <summary>Gets the messages collected so far.</summary>
    public IReadOnlyList<string> Messages => _messages;

    /// <summary>Installs a sink and returns it; dispose the scope to restore the previous sink.</summary>
    public static Scope Capture()
    {
        BindingErrorSink sink = new(Logger.Sink);
        Logger.Sink = sink;
        return new Scope(sink);
    }

    public bool IsEnabled(LogEventLevel level, string area) =>
        (level >= LogEventLevel.Warning && area == LogArea.Binding) || (_previous?.IsEnabled(level, area) ?? false);

    public void Log(LogEventLevel level, string area, object? source, string messageTemplate) =>
        Log(level, area, source, messageTemplate, []);

    public void Log(LogEventLevel level, string area, object? source, string messageTemplate, params object?[] propertyValues)
    {
        if (level >= LogEventLevel.Warning && area == LogArea.Binding)
        {
            string values = string.Join(" | ", propertyValues.Select(static v => v?.ToString() ?? "null"));
            _messages.Add($"{messageTemplate} :: {values} :: {source?.GetType().Name}");
        }

        _previous?.Log(level, area, source, messageTemplate, propertyValues);
    }

    /// <summary>Restores the previous sink on dispose.</summary>
    internal sealed class Scope(BindingErrorSink sink) : IDisposable
    {
        public IReadOnlyList<string> Messages => sink.Messages;

        /// <summary>Fails with every collected message when any binding failed.</summary>
        public void AssertNone()
        {
            if (sink.Messages.Count > 0)
            {
                Assert.Fail(string.Join(Environment.NewLine, sink.Messages));
            }
        }

        public void Dispose() => Logger.Sink = sink._previous;
    }
}
