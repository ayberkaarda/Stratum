using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Stratum.Cli;

namespace Stratum.Cli.Tests;

public sealed class CommandTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "stratum-cli-" + Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(_root, "db");
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public CommandTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, true);

    private static async Task<(int Exit, string Output, string Error)> Run(params string[] args)
    {
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        using var error = new StringWriter(CultureInfo.InvariantCulture);
        int exit = await CliApplication.RunAsync(args, output, error, Token);
        return (exit, output.ToString(), error.ToString());
    }

    private static async Task<JsonDocument> Json(params string[] args)
    {
        (int Exit, string Output, string Error) result = await Run([.. args, "--json"]);
        Assert.Equal(0, result.Exit);
        Assert.Empty(result.Error);
        var document = JsonDocument.Parse(result.Output);
        Assert.True(document.RootElement.GetProperty("success").GetBoolean());
        Assert.Equal(JsonValueKind.Null, document.RootElement.GetProperty("error").ValueKind);
        return document;
    }

    [Theory]
    [InlineData("get")]
    [InlineData("put")]
    [InlineData("del")]
    [InlineData("scan")]
    [InlineData("stats")]
    [InlineData("flush")]
    [InlineData("compact")]
    [InlineData("dump-sst")]
    [InlineData("bench")]
    [InlineData("verify")]
    [InlineData("repair")]
    [InlineData("dump-wal")]
    [InlineData("dump-manifest")]
    public async Task Help_EachCommandHasHumanAndJsonOutput(string command)
    {
        (int Exit, string Output, string Error) human = await Run(command, "--help");
        Assert.Equal(0, human.Exit);
        Assert.Contains("--json", human.Output, StringComparison.Ordinal);
        using JsonDocument json = await Json(command, "--help");
        Assert.Contains(command, json.RootElement.GetProperty("result").GetProperty("help").GetString()!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WritesReadsDeletes_HumanAndJsonAndAbsentResults()
    {
        Assert.Equal(0, (await Run("put", Database, "hello", "world", "--sync", "always")).Exit);
        Assert.Equal("world" + Environment.NewLine, (await Run("get", Database, "hello")).Output);
        using (JsonDocument found = await Json("get", Database, "hello"))
        {
            Assert.Equal("d29ybGQ=", found.RootElement.GetProperty("result").GetProperty("value").GetString());
        }
        using (JsonDocument write = await Json("put", Database, "other", "new", "--sync", "none"))
        {
            Assert.True(write.RootElement.GetProperty("result").GetProperty("written").GetBoolean());
        }
        using (JsonDocument deleted = await Json("del", Database, "hello", "--sync", "interval"))
        {
            Assert.True(deleted.RootElement.GetProperty("result").GetProperty("written").GetBoolean());
        }
        (int Exit, string Output, string Error) absent = await Run("get", Database, "hello");
        Assert.Equal(0, absent.Exit);
        Assert.Empty(absent.Output);
        Assert.Contains("not found", absent.Error, StringComparison.Ordinal);
        using JsonDocument missing = await Json("get", Database, "hello");
        Assert.False(missing.RootElement.GetProperty("result").GetProperty("found").GetBoolean());
        Assert.Equal(0, (await Run("del", Database, "other")).Exit);
    }

    [Fact]
    public async Task EncodingsAndFiles_PreserveOpaqueBytes()
    {
        string input = Path.Combine(_root, "input.bin");
        string output = Path.Combine(_root, "output.bin");
        byte[] bytes = [0, 255, 128, 10];
        await File.WriteAllBytesAsync(input, bytes, Token);
        using (JsonDocument put = await Json("put", Database, "00FF", "--key-encoding", "hex", "--value-file", input)) { }
        Assert.Equal("00FF800A" + Environment.NewLine,
            (await Run("get", Database, "00FF", "--key-encoding", "hex", "--value-encoding", "hex")).Output);
        Assert.Equal(Convert.ToBase64String(bytes) + Environment.NewLine,
            (await Run("get", Database, "00FF", "--key-encoding", "hex", "--value-encoding", "base64")).Output);
        using (JsonDocument get = await Json("get", Database, "00FF", "--key-encoding", "hex", "--out", output)) { }
        Assert.Equal(bytes, await File.ReadAllBytesAsync(output, Token));
        Assert.Equal(0, (await Run("get", Database, "00FF", "--key-encoding", "hex", "--out", output)).Exit);
        Assert.Equal(0, (await Run("put", Database, "binary", "AP8=", "--value-encoding", "base64")).Exit);
        Assert.Equal(0, (await Run("put", Database, "hex", "00FF", "--value-encoding", "hex")).Exit);
    }

    [Fact]
    public async Task Scan_BoundsPrefixReverseLimitAndSequenceStrings()
    {
        await using (StratumDb db = await StratumDb.OpenAsync(Database, new StratumOptions(), Token))
        {
            foreach (string key in new[] { "a", "aa", "ab", "b", "c" })
            {
                await db.PutAsync(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes("v"), ct: Token);
            }
        }
        (int Exit, string Output, string Error) human = await Run("scan", Database, "--from", "aa", "--to", "c", "--reverse", "--limit", "2");
        Assert.Equal("b\tv" + Environment.NewLine + "ab\tv" + Environment.NewLine, human.Output);
        using (JsonDocument scan = await Json("scan", Database, "--prefix", "a", "--from", "aa", "--to", "b", "--reverse", "--limit", "1", "--keys-only"))
        {
            JsonElement rows = scan.RootElement.GetProperty("result").GetProperty("entries");
            Assert.Single(rows.EnumerateArray());
            Assert.Equal("YWI=", rows[0].GetProperty("key").GetString());
            Assert.Equal(JsonValueKind.String, rows[0].GetProperty("sequence").ValueKind);
            Assert.False(rows[0].TryGetProperty("value", out _));
        }
        Assert.Equal("a" + Environment.NewLine + "aa" + Environment.NewLine + "ab" + Environment.NewLine,
            (await Run("scan", Database, "--prefix", "a", "--keys-only")).Output);
        using JsonDocument all = await Json("scan", Database);
        Assert.Equal(5, all.RootElement.GetProperty("result").GetProperty("entries").GetArrayLength());
        using JsonDocument empty = await Json("scan", Database, "--limit", "0");
        Assert.Empty(empty.RootElement.GetProperty("result").GetProperty("entries").EnumerateArray());
    }

    [Fact]
    public async Task MaintenanceStatsAndTableInspection_WorkInBothModes()
    {
        await Run("put", Database, "k", "v");
        Assert.Equal(0, (await Run("flush", Database)).Exit);
        using (JsonDocument flush = await Json("flush", Database)) { }
        Assert.Equal(0, (await Run("compact", Database, "--start", "a", "--end", "z")).Exit);
        using (JsonDocument compact = await Json("compact", Database)) { }
        Assert.Contains("Sequence:", (await Run("stats", Database)).Output, StringComparison.Ordinal);
        using (JsonDocument stats = await Json("stats", Database))
        {
            Assert.Equal(JsonValueKind.String, stats.RootElement.GetProperty("result").GetProperty("stats").GetProperty("visibleSequence").ValueKind);
        }
        string table = Directory.GetFiles(Database, "*.sst")[0];
        Assert.Contains("entries:", (await Run("dump-sst", table, "--entries", "--verify")).Output, StringComparison.Ordinal);
        using (JsonDocument dump = await Json("dump-sst", table, "--entries", "--verify"))
        {
            Assert.True(dump.RootElement.GetProperty("result").GetProperty("verification").GetProperty("isValid").GetBoolean());
            Assert.NotEmpty(dump.RootElement.GetProperty("result").GetProperty("entries").EnumerateArray());
        }
        await using SstInspection inspection = await StratumInspection.OpenSstAsync(table, ct: Token);
        ulong offset = inspection.Blocks.First(b => b.Kind == BlockKind.Data).Handle.Offset;
        using JsonDocument block = await Json("dump-sst", table, "--block", offset.ToString(CultureInfo.InvariantCulture));
        Assert.NotEmpty(block.RootElement.GetProperty("result").GetProperty("entries").EnumerateArray());
        (int Exit, string Output, string Error) invalid = await Run("dump-sst", table, "--block", ulong.MaxValue.ToString(CultureInfo.InvariantCulture), "--json");
        Assert.Equal(2, invalid.Exit);
        using var invalidJson = JsonDocument.Parse(invalid.Output);
        Assert.False(invalidJson.RootElement.GetProperty("success").GetBoolean());
    }

    [Theory]
    [InlineData("fill-seq")]
    [InlineData("fill-random")]
    [InlineData("overwrite")]
    [InlineData("read-random")]
    [InlineData("read-seq")]
    [InlineData("seek-random")]
    public async Task Bench_AllWorkloadsReturnMeasuredResults(string workload)
    {
        await Run("bench", Database, "--workload", "fill-seq", "--count", "5");
        (int Exit, string Output, string Error) human = await Run("bench", Database, "--workload", workload, "--count", "5");
        Assert.Equal(0, human.Exit);
        Assert.Contains("Operations: 5", human.Output, StringComparison.Ordinal);
        using JsonDocument json = await Json("bench", Database, "--workload", workload, "--count", "5", "--seed", "123");
        JsonElement result = json.RootElement.GetProperty("result").GetProperty("benchmark");
        Assert.Equal(5, result.GetProperty("operations").GetInt32());
        Assert.Equal(123, result.GetProperty("seed").GetInt32());
        Assert.True(result.GetProperty("elapsedSeconds").GetDouble() > 0);
        Assert.True(result.GetProperty("operationsPerSecond").GetDouble() > 0);
    }

    [Theory]
    [InlineData("put", "db", "key")]
    [InlineData("put", "db", "key", "value", "--value-file", "file")]
    [InlineData("get", "db", "key", "--key-encoding", "bad")]
    [InlineData("get", "db", "key", "--value-encoding", "bad")]
    [InlineData("put", "db", "x", "v", "--key-encoding", "hex")]
    [InlineData("put", "db", "k", "x", "--value-encoding", "base64")]
    [InlineData("put", "db", "k", "v", "--sync", "bad")]
    [InlineData("scan", "db", "--limit", "-1")]
    [InlineData("scan", "db", "--limit", "bad")]
    [InlineData("bench", "db", "--workload", "bad")]
    [InlineData("bench", "db", "--workload", "fill-seq", "--count", "0")]
    [InlineData("bench", "db", "--workload", "fill-seq", "--key-size", "8")]
    [InlineData("unknown")]
    public async Task InvalidArguments_ReturnEnvelopeAndExitTwo(params string[] args)
    {
        (int Exit, string Output, string Error) json = await Run([.. args, "--json"]);
        Assert.Equal(2, json.Exit);
        using var document = JsonDocument.Parse(json.Output);
        Assert.Equal("InvalidArguments", document.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.False(document.RootElement.GetProperty("success").GetBoolean());
        (int Exit, string Output, string Error) human = await Run(args);
        Assert.Equal(2, human.Exit);
        Assert.NotEmpty(human.Error);
        Assert.False(Directory.Exists(Database));
    }

    [Fact]
    public async Task LockStorageAndCancellation_HaveStableExitCodes()
    {
        await using (StratumDb db = await StratumDb.OpenAsync(Database, new StratumOptions(), Token))
        {
            (int Exit, string Output, string Error) locked = await Run("get", Database, "k", "--json");
            Assert.Equal(3, locked.Exit);
            using var json = JsonDocument.Parse(locked.Output);
            Assert.Equal("Locked", json.RootElement.GetProperty("error").GetProperty("code").GetString());
        }
        (int Exit, string Output, string Error) missing = await Run("get", Path.Combine(_root, "missing"), "k", "--json");
        Assert.Equal(1, missing.Exit);
        using (var json = JsonDocument.Parse(missing.Output)) { Assert.Equal("Io", json.RootElement.GetProperty("error").GetProperty("code").GetString()); }
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(130, await CliApplication.RunAsync(["scan", Database, "--json"], output, error, cancellation.Token));
        using var canceled = JsonDocument.Parse(output.ToString());
        Assert.Equal("Canceled", canceled.RootElement.GetProperty("error").GetProperty("code").GetString());
    }
    [Fact]
    public async Task BinaryPrefixes_IncludeUnboundedSuccessorAndEmptyPrefix()
    {
        await Run("put", Database, "FF", "first", "--key-encoding", "hex");
        await Run("put", Database, "FFFF", "last", "--key-encoding", "hex");
        await Run("put", Database, "00", "zero", "--key-encoding", "hex");
        using JsonDocument prefix = await Json("scan", Database, "--prefix", "FF", "--key-encoding", "hex");
        Assert.Equal(2, prefix.RootElement.GetProperty("result").GetProperty("entries").GetArrayLength());
        using JsonDocument empty = await Json("scan", Database, "--prefix", "");
        Assert.Equal(3, empty.RootElement.GetProperty("result").GetProperty("entries").GetArrayLength());
    }

    [Fact]
    public async Task DamagedTable_ReturnsFailureWithValidEnvelopeAfterPartialOutput()
    {
        await Run("put", Database, "key", "value");
        await Run("flush", Database);
        string table = Directory.GetFiles(Database, "*.sst")[0];
        ulong offset;
        await using (SstInspection inspection = await StratumInspection.OpenSstAsync(table, ct: Token))
        {
            offset = inspection.Blocks.First(b => b.Kind == BlockKind.Data).Handle.Offset;
        }
        byte[] bytes = await File.ReadAllBytesAsync(table, Token);
        bytes[(int)offset] ^= 1;
        string corrupt = Path.Combine(_root, "corrupt.sst");
        await File.WriteAllBytesAsync(corrupt, bytes, Token);
        foreach (string option in new[] { "--verify", "--entries" })
        {
            (int Exit, string Output, string Error) result = await Run("dump-sst", corrupt, option, "--json");
            Assert.Equal(1, result.Exit);
            using var json = JsonDocument.Parse(result.Output);
            Assert.False(json.RootElement.GetProperty("success").GetBoolean());
        }
        Assert.Equal(1, (await Run("dump-sst", corrupt, "--verify")).Exit);
    }

    [Fact]
    public async Task RandomFill_InsertsEveryKeyAndSequentialReadStopsAtEnd()
    {
        using (JsonDocument fill = await Json("bench", Database, "--workload", "fill-random", "--count", "20")) { }
        using JsonDocument scan = await Json("scan", Database);
        Assert.Equal(20, scan.RootElement.GetProperty("result").GetProperty("entries").GetArrayLength());
        using JsonDocument read = await Json("bench", Database, "--workload", "read-seq", "--count", "30");
        Assert.Equal(20, read.RootElement.GetProperty("result").GetProperty("benchmark").GetProperty("operations").GetInt64());
    }
}



