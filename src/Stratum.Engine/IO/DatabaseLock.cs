using Microsoft.Win32.SafeHandles;

namespace Stratum.Engine.IO;

/// <summary>Reserves the canonical directory before acquiring its lifetime exclusive OS handle.</summary>
internal sealed class DatabaseLock : IDisposable
{
    private static readonly Dictionary<string, WeakReference<DatabaseLock>> HeldDirectories = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private static readonly object RegistryGate = new();
    private readonly string _directory;
    private readonly SafeFileHandle _handle;
    private int _disposed;

    private DatabaseLock(string directory, SafeFileHandle handle)
    {
        _directory = directory;
        _handle = handle;
    }

    internal static DatabaseLock Acquire(string directory, bool readOnly)
    {
        if (!OperatingSystem.IsWindows())
        {
            string? disabled = Environment.GetEnvironmentVariable("DOTNET_SYSTEM_IO_DISABLEFILELOCKING");
            if ((AppContext.TryGetSwitch("System.IO.DisableFileLocking", out bool lockingDisabled) && lockingDisabled)
                || string.Equals(disabled, "1", StringComparison.Ordinal)
                || string.Equals(disabled, "true", StringComparison.OrdinalIgnoreCase))
            {
                throw new PlatformNotSupportedException("Database locking requires runtime file locking to be enabled.");
            }
        }

        string canonical = CanonicalDirectory(directory);
        lock (RegistryGate)
        {
            foreach (string stale in HeldDirectories.Where(pair => !pair.Value.TryGetTarget(out DatabaseLock? value)
                || value._handle.IsClosed).Select(pair => pair.Key).ToArray())
            {
                HeldDirectories.Remove(stale);
            }

            if (HeldDirectories.TryGetValue(canonical, out WeakReference<DatabaseLock>? entry)
                && entry.TryGetTarget(out DatabaseLock? held) && !held._handle.IsClosed)
            {
                throw new DatabaseLockedException("The database directory is already open.");
            }

            SafeFileHandle handle;
            try
            {
                handle = File.OpenHandle(Path.Combine(canonical, "LOCK"),
                    readOnly ? FileMode.Open : FileMode.OpenOrCreate,
                    readOnly ? FileAccess.Read : FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException error) when (IsLockConflict(error))
            {
                throw new DatabaseLockedException("The database directory is already open.", error);
            }

            var result = new DatabaseLock(canonical, handle);
            HeldDirectories[canonical] = new WeakReference<DatabaseLock>(result);
            return result;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        lock (RegistryGate)
        {
            _handle.Dispose();
            HeldDirectories.Remove(_directory);
        }
    }

    private static bool IsLockConflict(IOException error)
    {
        int code = error.HResult & 0xFFFF;
        return OperatingSystem.IsWindows() ? code is 32 or 33
            : OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD() ? code == 35 : code == 11;
    }

    private static string CanonicalDirectory(string directory)
    {
        string full = Path.GetFullPath(directory);
        string root = Path.GetPathRoot(full) ?? throw new ArgumentException("A directory is required.", nameof(directory));
        string current = root;
        foreach (string component in full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            var info = new DirectoryInfo(Path.Combine(current, component));
            if (!info.Exists)
            {
                throw new DirectoryNotFoundException("The database directory must exist before locking.");
            }

            current = (info.Attributes & FileAttributes.ReparsePoint) != 0
                ? info.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? info.FullName
                : info.FullName;
        }

        return Path.TrimEndingDirectorySeparator(current);
    }
}
