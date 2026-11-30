namespace Stratum.Cli;

/// <summary>Process entry point of the <c>stratum</c> command line tool.</summary>
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler handler = (_, e) =>
        {
            // The first Ctrl+C requests a cooperative stop: the running command stops admitting work and disposes
            // its database safely instead of the process being terminated mid-installation.
            e.Cancel = true;
            cancellation.Cancel();
        };
        Console.CancelKeyPress += handler;
        try
        {
            return await CliApplication.RunAsync(args, Console.Out, Console.Error, cancellation.Token)
                .ConfigureAwait(false);
        }
        finally
        {
            Console.CancelKeyPress -= handler;
        }
    }
}
