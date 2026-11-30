using System.Diagnostics;
using Stratum.Engine.IO;

namespace Stratum.Engine.Tests.IO;

public sealed class DatabaseLockProcessTests
{
    [Fact]
    public async Task Lock_is_exclusive_across_processes_and_runtime_disabling_is_rejected()
    {
        string? directory = Environment.GetEnvironmentVariable("STRATUM_LOCK_TEST_DIRECTORY");
        string? mode = Environment.GetEnvironmentVariable("STRATUM_LOCK_TEST_MODE");
        if (directory is not null)
        {
            if (mode == "conflict")
            {
                Assert.Throws<DatabaseLockedException>(() => DatabaseLock.Acquire(directory, readOnly: false));
            }
            else if (mode is "environment" or "switch")
            {
                if (mode == "switch") { AppContext.SetSwitch("System.IO.DisableFileLocking", true); }
                Assert.Throws<PlatformNotSupportedException>(() => DatabaseLock.Acquire(directory, readOnly: false));
            }
            else
            {
                using IDisposable held = DatabaseLock.Acquire(directory, readOnly: false);
            }

            return;
        }

        using var fixture = new FileSystemFixture(physical: true);
        using (fixture.FileSystem.AcquireLock(fixture.DirectoryPath))
        {
            await RunChild(fixture.DirectoryPath, "conflict");
        }

        await RunChild(fixture.DirectoryPath, "acquire");
        if (!OperatingSystem.IsWindows())
        {
            await RunChild(fixture.DirectoryPath, "environment");
            await RunChild(fixture.DirectoryPath, "switch");
        }
    }

    private static async Task RunChild(string directory, string mode)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add(typeof(DatabaseLockProcessTests).Assembly.Location);
        start.ArgumentList.Add("-method");
        start.ArgumentList.Add(typeof(DatabaseLockProcessTests).FullName + "." + nameof(Lock_is_exclusive_across_processes_and_runtime_disabling_is_rejected));
        start.Environment["STRATUM_LOCK_TEST_DIRECTORY"] = directory;
        start.Environment["STRATUM_LOCK_TEST_MODE"] = mode;
        if (mode == "environment") { start.Environment["DOTNET_SYSTEM_IO_DISABLEFILELOCKING"] = "1"; }
        using Process child = Process.Start(start) ?? throw new IOException("Unable to start lock test process.");
        Task<string> output = child.StandardOutput.ReadToEndAsync();
        Task<string> error = child.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await child.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            child.Kill(entireProcessTree: true);
            throw;
        }

        Assert.True(child.ExitCode == 0, await output + await error);
    }
}
