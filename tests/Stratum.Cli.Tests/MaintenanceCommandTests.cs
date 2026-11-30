using System.Buffers;
using System.Globalization;
using System.Text.Json;
using Stratum.Cli;

namespace Stratum.Cli.Tests;

public sealed class MaintenanceCommandTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "stratum-maintenance-" + Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(_root, "db");
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public MaintenanceCommandTests() => Directory.CreateDirectory(_root);
    public void Dispose() => Directory.Delete(_root, true);

    private static async Task<(int Exit, string Output, string Error)> Run(params string[] args)
    {
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        using var error = new StringWriter(CultureInfo.InvariantCulture);
        int exit = await CliApplication.RunAsync(args, output, error, Token);
        return (exit, output.ToString(), error.ToString());
    }

    private async Task Prepare(bool flush = false)
    {
        await using StratumDb db = await StratumDb.OpenAsync(Database, new StratumOptions(), Token);
        await db.PutAsync("key"u8.ToArray(), "value"u8.ToArray(), ct: Token);
        if (flush) { await db.FlushAsync(Token); }
    }

    private static JsonDocument Envelope((int Exit, string Output, string Error) result, int exit)
    {
        Assert.Equal(exit, result.Exit);
        Assert.Empty(result.Error);
        var document = JsonDocument.Parse(result.Output);
        Assert.Equal(exit, document.RootElement.GetProperty("exitCode").GetInt32());
        Assert.Equal(exit == 0, document.RootElement.GetProperty("success").GetBoolean());
        return document;
    }

    [Fact]
    public async Task Verify_HealthyAndCorruptedCopy_ReturnReportsWithoutChangingFiles()
    {
        await Prepare(flush: true);
        string copy = Path.Combine(_root, "copy");
        Directory.CreateDirectory(copy);
        foreach (string file in Directory.GetFiles(Database)) { File.Copy(file, Path.Combine(copy, Path.GetFileName(file))); }
        Dictionary<string, byte[]> original = Directory.GetFiles(Database).ToDictionary(file => Path.GetFileName(file), File.ReadAllBytes);
        Assert.Contains("Valid; files:", (await Run("verify", Database)).Output, StringComparison.Ordinal);
        using (JsonDocument healthy = Envelope(await Run("verify", Database, "--json"), 0))
        {
            JsonElement report = healthy.RootElement.GetProperty("result").GetProperty("verification");
            Assert.True(report.GetProperty("complete").GetBoolean());
            Assert.True(report.GetProperty("isValid").GetBoolean());
            Assert.True(report.GetProperty("filesChecked").GetInt64() >= 3);
        }
        foreach (string file in Directory.GetFiles(Database)) { Assert.Equal(original[Path.GetFileName(file)], File.ReadAllBytes(file)); }
        await File.WriteAllTextAsync(Path.Combine(copy, "CURRENT"), "invalid\n", Token);
        using JsonDocument corrupt = Envelope(await Run("verify", copy, "--json"), 1);
        JsonElement invalid = corrupt.RootElement.GetProperty("result").GetProperty("verification");
        Assert.False(invalid.GetProperty("isValid").GetBoolean());
        Assert.Contains(invalid.GetProperty("findings").EnumerateArray(), f => f.GetProperty("code").GetString() == "current-invalid");
        Assert.Equal(1, (await Run("verify", copy)).Exit);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Repair_InstallsAndWritesExternalReport(bool json)
    {
        await Prepare(flush: true);
        await File.WriteAllTextAsync(Path.Combine(Database, "CURRENT"), "invalid\n", Token);
        string report = Path.Combine(_root, "repair.json");
        string[] args = ["repair", Database, "--report", report];
        (int Exit, string Output, string Error) result = await Run(json ? [.. args, "--json"] : args);
        Assert.Equal(0, result.Exit);
        if (json)
        {
            using JsonDocument document = Envelope(result, 0);
            JsonElement repair = document.RootElement.GetProperty("result").GetProperty("repair");
            Assert.True(repair.GetProperty("installed").GetBoolean());
            Assert.Equal(JsonValueKind.String, repair.GetProperty("newManifestNumber").ValueKind);
            Assert.True(repair.GetProperty("recoveredEntries").GetInt64() > 0);
        }
        else { Assert.Contains("Installed: True", result.Output, StringComparison.Ordinal); }
        using var saved = JsonDocument.Parse(await File.ReadAllTextAsync(report, Token));
        Assert.True(saved.RootElement.GetProperty("installed").GetBoolean());
        Assert.Equal(0, (await Run("verify", Database)).Exit);
        await using StratumDb db = await StratumDb.OpenAsync(Database, new StratumOptions { CreateIfMissing = false }, Token);
        var value = new ArrayBufferWriter<byte>();
        Assert.True(db.TryGet("key"u8, value));
        Assert.Equal("value"u8.ToArray(), value.WrittenSpan.ToArray());
    }

    [Fact]
    public async Task Repair_RejectsInternalReportAndReportsNothingToSalvage()
    {
        await Prepare();
        using (JsonDocument invalid = Envelope(await Run("repair", Database, "--report", Path.Combine(Database, "report.json"), "--json"), 2))
        {
            Assert.Equal("InvalidArguments", invalid.RootElement.GetProperty("error").GetProperty("code").GetString());
        }
        string empty = Path.Combine(_root, "empty");
        Directory.CreateDirectory(empty);
        using JsonDocument failure = Envelope(await Run("repair", empty, "--json"), 1);
        Assert.False(failure.RootElement.GetProperty("result").GetProperty("repair").GetProperty("installed").GetBoolean());
        Assert.Equal(1, (await Run("repair", empty)).Exit);
    }

    [Fact]
    public async Task DumpWal_DecodesBytesAndSequenceAndChecksDamage()
    {
        await Prepare();
        string wal = Assert.Single(Directory.GetFiles(Database, "*.log"));
        Assert.Contains("first sequence: 1", (await Run("dump-wal", wal, "--verify")).Output, StringComparison.Ordinal);
        using (JsonDocument document = Envelope(await Run("dump-wal", wal, "--verify", "--json"), 0))
        {
            JsonElement result = document.RootElement.GetProperty("result");
            Assert.Equal("Wal", result.GetProperty("kind").GetString());
            JsonElement record = Assert.Single(result.GetProperty("records").EnumerateArray());
            Assert.Equal("1", record.GetProperty("firstSequence").GetString());
            JsonElement entry = Assert.Single(record.GetProperty("entries").EnumerateArray());
            Assert.Equal("a2V5", entry.GetProperty("key").GetString());
            Assert.Equal("dmFsdWU=", entry.GetProperty("value").GetString());
            Assert.Equal("1", entry.GetProperty("sequence").GetString());
            Assert.True(result.GetProperty("verification").GetProperty("isValid").GetBoolean());
        }
        await DamageAndCheck("dump-wal", wal);
    }

    [Fact]
    public async Task DumpManifest_AcceptsFileAndDirectoryAndChecksDamage()
    {
        await Prepare(flush: true);
        string manifest = Path.Combine(Database, (await File.ReadAllTextAsync(Path.Combine(Database, "CURRENT"), Token)).Trim());
        foreach (string path in new[] { Database, manifest })
        {
            Assert.Contains("Snapshot: True", (await Run("dump-manifest", path, "--verify")).Output, StringComparison.Ordinal);
            using JsonDocument document = Envelope(await Run("dump-manifest", path, "--verify", "--json"), 0);
            JsonElement result = document.RootElement.GetProperty("result");
            Assert.Equal("Manifest", result.GetProperty("kind").GetString());
            Assert.Contains(result.GetProperty("records").EnumerateArray(), r => r.GetProperty("versionEdit").GetProperty("isSnapshot").GetBoolean());
            Assert.True(result.GetProperty("verification").GetProperty("isValid").GetBoolean());
        }
        await DamageAndCheck("dump-manifest", manifest);
        await File.WriteAllTextAsync(Path.Combine(Database, "CURRENT"), "invalid\n", Token);
        using JsonDocument malformed = Envelope(await Run("dump-manifest", Database, "--json"), 1);
        Assert.NotEqual(JsonValueKind.Null, malformed.RootElement.GetProperty("error").ValueKind);
    }

    private async Task DamageAndCheck(string command, string path)
    {
        byte[] bytes = await File.ReadAllBytesAsync(path, Token);
        bytes[0] ^= 1;
        string copy = Path.Combine(_root, "damaged-" + Path.GetFileName(path));
        await File.WriteAllBytesAsync(copy, bytes, Token);
        using (JsonDocument uncheckedDump = Envelope(await Run(command, copy, "--json"), 0))
        {
            Assert.NotEmpty(uncheckedDump.RootElement.GetProperty("result").GetProperty("records").EnumerateArray());
        }
        using JsonDocument checkedDump = Envelope(await Run(command, copy, "--verify", "--json"), 1);
        Assert.False(checkedDump.RootElement.GetProperty("result").GetProperty("verification").GetProperty("isValid").GetBoolean());
        Assert.Equal(1, (await Run(command, copy, "--verify")).Exit);
    }

    [Theory]
    [InlineData("verify")]
    [InlineData("repair")]
    [InlineData("dump-wal")]
    [InlineData("dump-manifest")]
    public async Task Errors_ParseMissingAndCanceled_HaveStableEnvelopes(string command)
    {
        using (JsonDocument invalid = Envelope(await Run(command, "--json"), 2))
        {
            Assert.Equal(command, invalid.RootElement.GetProperty("command").GetString());
            Assert.Equal("InvalidArguments", invalid.RootElement.GetProperty("error").GetProperty("code").GetString());
        }
        using (JsonDocument missing = Envelope(await Run(command, Path.Combine(_root, "missing"), "--json"), 1))
        {
            Assert.NotEqual(JsonValueKind.Null, missing.RootElement.GetProperty("error").ValueKind);
        }
        Assert.Equal(1, (await Run(command, Path.Combine(_root, "missing"))).Exit);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(130, await CliApplication.RunAsync([command, Database, "--json"], output, error, cancellation.Token));
        using var canceled = JsonDocument.Parse(output.ToString());
        Assert.Equal("Canceled", canceled.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("verify")]
    [InlineData("repair")]
    public async Task OfflineMaintenance_HeldDatabaseLock_ExitsThree(string command)
    {
        await using StratumDb db = await StratumDb.OpenAsync(Database, new StratumOptions(), Token);
        using JsonDocument locked = Envelope(await Run(command, Database, "--json"), 3);
        Assert.Equal("Locked", locked.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(3, (await Run(command, Database)).Exit);
    }
}
