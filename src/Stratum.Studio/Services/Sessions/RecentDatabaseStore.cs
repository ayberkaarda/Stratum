using System.Text.Json;
using System.Text.Json.Serialization;
using Stratum.Studio.Services.Threading;

namespace Stratum.Studio.Services.Sessions;

[JsonSerializable(typeof(RecentDatabase[]))]
[JsonSerializable(typeof(RecentDatabase))]
internal sealed partial class RecentDatabaseJson : JsonSerializerContext;

internal static class DatabasePath
{
    public static StringComparer Comparer { get; } = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    public static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
}

internal sealed class RecentDatabaseStore(IUiDispatcher dispatcher, string? storagePath = null) : IRecentDatabaseStore, IDisposable
{
    private readonly string _path = storagePath ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Stratum Studio", "recent-databases.json");
    private readonly SemaphoreSlim _gate = new(1, 1);
    public IReadOnlyList<RecentDatabase> Items { get; private set; } = [];
    public string? LoadError { get; private set; }
    public event EventHandler? Changed;
    public void Dispose() => _gate.Dispose();

    private async Task<(RecentDatabase[] Entries, string? Error)> ReadAsync(CancellationToken token)
    {
        try
        {
            if (!File.Exists(_path)) { return ([], null); }
            await using FileStream stream = new(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using JsonDocument document = await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
            List<RecentDatabase> entries = [];
            bool invalid = false;
            foreach (JsonElement element in document.RootElement.EnumerateArray())
            {
                try
                {
                    RecentDatabase? entry = element.Deserialize(RecentDatabaseJson.Default.RecentDatabase);
                    if (entry is null || string.IsNullOrWhiteSpace(entry.DirectoryPath) || entry.Name is null || !Enum.IsDefined(entry.State)) { invalid = true; continue; }
                    entries.Add(entry with { DirectoryPath = DatabasePath.Normalize(entry.DirectoryPath) });
                }
                catch (Exception error) when (error is JsonException or ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException) { invalid = true; }
            }
            return (Normalize(entries), invalid ? "Invalid recent database entries were skipped." : null);
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            return ([], error.Message);
        }
    }

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            (RecentDatabase[] Entries, string? Error) result = await Task.Run(() => ReadAsync(cancellationToken), cancellationToken);
            await dispatcher.InvokeAsync(() => { Items = result.Entries; LoadError = result.Error; Changed?.Invoke(this, EventArgs.Empty); });
        }
        finally { _gate.Release(); }
    }

    public Task RecordAsync(RecentDatabase entry, CancellationToken cancellationToken = default) =>
        SaveAsync(items => items.Where(item => !DatabasePath.Comparer.Equals(item.DirectoryPath, DatabasePath.Normalize(entry.DirectoryPath))).Append(entry with { DirectoryPath = DatabasePath.Normalize(entry.DirectoryPath) }), cancellationToken);

    public Task RemoveAsync(string directoryPath, CancellationToken cancellationToken = default) =>
        SaveAsync(items => items.Where(item => !DatabasePath.Comparer.Equals(item.DirectoryPath, DatabasePath.Normalize(directoryPath))), cancellationToken);

    private async Task SaveAsync(Func<IReadOnlyList<RecentDatabase>, IEnumerable<RecentDatabase>> update, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            RecentDatabase[] entries = await Task.Run(async () =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
                // Serialize the read/merge/replace transaction across processes.
                await using FileStream transaction = await LockAsync(token).ConfigureAwait(false);
                (RecentDatabase[] Entries, string? Error) disk = await ReadAsync(token).ConfigureAwait(false);
                if (disk.Error is not null && File.Exists(_path)) { File.Copy(_path, _path + ".bak", true); }
                RecentDatabase[] merged = Normalize(update(Normalize(disk.Entries.Concat(Items))));
                string temporary = _path + "." + Path.GetRandomFileName();
                try
                {
                    await using (FileStream stream = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        await JsonSerializer.SerializeAsync(stream, merged, RecentDatabaseJson.Default.RecentDatabaseArray, token).ConfigureAwait(false);
                        await stream.FlushAsync(token).ConfigureAwait(false);
                    }
                    for (int attempt = 0; ; attempt++)
                    {
                        try { File.Move(temporary, _path, true); break; }
                        catch (IOException) when (attempt < 5) { await Task.Delay(25, token).ConfigureAwait(false); }
                    }
                }
                finally { if (File.Exists(temporary)) { File.Delete(temporary); } }
                return merged;
            }, token);
            await dispatcher.InvokeAsync(() => { Items = entries; LoadError = null; Changed?.Invoke(this, EventArgs.Empty); });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            await dispatcher.InvokeAsync(() => { LoadError = "Recent databases could not be saved: " + error.Message; Changed?.Invoke(this, EventArgs.Empty); });
            throw;
        }
        finally { _gate.Release(); }
    }

    private async Task<FileStream> LockAsync(CancellationToken token)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { return new FileStream(_path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (attempt < 100) { await Task.Delay(25, token).ConfigureAwait(false); }
        }
    }

    private static RecentDatabase[] Normalize(IEnumerable<RecentDatabase> entries) => entries
        .OrderByDescending(entry => entry.LastUsedAt).DistinctBy(entry => entry.DirectoryPath, DatabasePath.Comparer).Take(12).ToArray();
}
