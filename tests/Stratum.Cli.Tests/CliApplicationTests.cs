using Stratum.Cli;

namespace Stratum.Cli.Tests;

public sealed class CliApplicationTests
{
    [Fact]
    public async Task Help_WritesUsageAndSucceeds()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();

        int exitCode = await CliApplication.RunAsync(["--help"], output, error, TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Contains("--json", output.ToString(), StringComparison.Ordinal);
        Assert.Empty(error.ToString());
    }

    [Fact]
    public async Task NoCommand_WritesUsageAndReportsInvalidArguments()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();

        int exitCode = await CliApplication.RunAsync([], output, error, TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.InvalidArguments, exitCode);
        Assert.Contains("--json", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnknownToken_WritesDiagnosticAndReportsInvalidArguments()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();

        int exitCode = await CliApplication.RunAsync(["no-such-command"], output, error,
            TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.InvalidArguments, exitCode);
        Assert.Contains("no-such-command", error.ToString(), StringComparison.Ordinal);
        Assert.Empty(output.ToString());
    }

    [Fact]
    public async Task CanceledToken_ReportsCancellation()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        int exitCode = await CliApplication.RunAsync([], output, error, cancellation.Token);

        Assert.Equal(ExitCodes.Canceled, exitCode);
    }
}
