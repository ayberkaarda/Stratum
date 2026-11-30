using Avalonia.Headless;

[assembly: Xunit.v3.Parallelization(Mode = Xunit.Sdk.ParallelMode.None)]

namespace Stratum.Studio.Tests.Infrastructure;

/// <summary>
/// Runs test bodies on the Avalonia UI thread of one headless session per test assembly. The session
/// starts <see cref="TestAppBuilder"/> (the real Studio application on the headless platform), so
/// awaits inside a body resume on the UI thread exactly as in the desktop app.
/// </summary>
/// <remarks>
/// Avalonia.Headless.XUnit 12.2.0 is compiled against xUnit v3 3.2.2 and fails test discovery on the
/// xUnit v3 4.x line used by this repository, so tests dispatch through the session directly. The
/// session lives for the whole test process: its UI thread is a background thread, and disposing the
/// session from the runner thread after the last test blocks, so it is left to process exit.
/// </remarks>
internal static class Headless
{
    private static readonly Lazy<HeadlessUnitTestSession> Session =
        new(() => HeadlessUnitTestSession.StartNew(typeof(TestAppBuilder), AvaloniaTestIsolationLevel.PerAssembly));

    /// <summary>Runs <paramref name="body"/> on the UI thread and completes when it completed.</summary>
    public static Task RunAsync(Func<Task> body)
    {
        ArgumentNullException.ThrowIfNull(body);
        return Session.Value.Dispatch(
            async () =>
            {
                await body();
                return true;
            },
            TestContext.Current.CancellationToken);
    }

    /// <summary>Runs <paramref name="body"/> on the UI thread.</summary>
    public static Task RunAsync(Action body)
    {
        ArgumentNullException.ThrowIfNull(body);
        return Session.Value.Dispatch(body, TestContext.Current.CancellationToken);
    }
}
