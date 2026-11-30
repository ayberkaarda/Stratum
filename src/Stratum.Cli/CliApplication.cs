using System.Buffers;
using System.CommandLine;
using System.CommandLine.Help;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Stratum.Cli;

/// <summary>Builds and runs the command line interface.</summary>
internal static class CliApplication
{
    public static Option<bool> JsonOption { get; } = new("--json") { Recursive = true, Description = "Write JSON." };
    private static readonly string[] Names = ["get", "put", "del", "scan", "stats", "flush", "compact", "dump-sst", "bench", "verify", "repair", "dump-wal", "dump-manifest"];

    public static RootCommand CreateRootCommand()
    {
        var root = new RootCommand("Inspect, query and maintain a Stratum database.");
        root.Options.Add(JsonOption);
        foreach (string name in Names)
        {
            var command = new Command(name, $"Run {name}.");
            command.Arguments.Add(new Argument<string>(name switch
            {
                "dump-sst" or "dump-wal" => "file",
                "dump-manifest" => "file-or-db",
                _ => "db",
            }));
            if (name is "get" or "put" or "del")
            {
                command.Arguments.Add(new Argument<string>("key"));
            }
            if (name == "put")
            {
                command.Arguments.Add(new Argument<string?>("value") { Arity = ArgumentArity.ZeroOrOne });
                command.Options.Add(new Option<string>("--value-file"));
            }
            if (name is "get" or "put" or "del" or "scan" or "compact")
            {
                command.Options.Add(new Option<string>("--key-encoding") { DefaultValueFactory = _ => "utf8" });
            }
            if (name is "get" or "put" or "scan")
            {
                command.Options.Add(new Option<string>("--value-encoding") { DefaultValueFactory = _ => "utf8" });
            }
            if (name is "put" or "del")
            {
                command.Options.Add(new Option<string>("--sync") { DefaultValueFactory = _ => "interval" });
            }
            switch (name)
            {
                case "get": command.Options.Add(new Option<string>("--out")); break;
                case "scan":
                    foreach (string option in new[] { "from", "to", "prefix" })
                    {
                        command.Options.Add(new Option<string>("--" + option));
                    }
                    command.Options.Add(new Option<bool>("--reverse"));
                    command.Options.Add(new Option<bool>("--keys-only"));
                    command.Options.Add(new Option<int>("--limit") { DefaultValueFactory = _ => int.MaxValue });
                    break;
                case "compact":
                    command.Options.Add(new Option<string>("--start"));
                    command.Options.Add(new Option<string>("--end"));
                    break;
                case "dump-sst":
                    command.Options.Add(new Option<bool>("--entries"));
                    command.Options.Add(new Option<ulong?>("--block"));
                    command.Options.Add(new Option<bool>("--verify"));
                    break;
                case "dump-wal":
                case "dump-manifest":
                    command.Options.Add(new Option<bool>("--verify"));
                    break;
                case "repair":
                    command.Options.Add(new Option<string>("--report"));
                    break;
                case "bench":
                    command.Options.Add(new Option<string>("--workload") { Required = true });
                    command.Options.Add(new Option<int>("--count") { DefaultValueFactory = _ => 1000 });
                    command.Options.Add(new Option<int>("--seed") { DefaultValueFactory = _ => 42 });
                    command.Options.Add(new Option<int>("--key-size") { DefaultValueFactory = _ => 16 });
                    command.Options.Add(new Option<int>("--value-size") { DefaultValueFactory = _ => 100 });
                    break;
            }
            root.Subcommands.Add(command);
        }
        return root;
    }

    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, CancellationToken ct = default)
    {
        bool json = args.Contains("--json", StringComparer.Ordinal);
        ParseResult parsed = CreateRootCommand().Parse(args.Length == 0 ? ["--help"] : args);
        string name = Names.Contains(parsed.CommandResult.Command.Name, StringComparer.Ordinal)
            ? parsed.CommandResult.Command.Name : "";
        using var stream = new OutputStream(output);
        using var writer = new Utf8JsonWriter(stream);
        bool resultStarted = false;
        if (json)
        {
            writer.WriteStartObject();
            writer.WriteString("command", name);
        }
        int exit = ExitCodes.Success;
        CliError? failure = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            if (parsed.Errors.Count > 0)
            {
                throw new ArgumentException(string.Join(Environment.NewLine, parsed.Errors.Select(e => e.Message)));
            }
            if (args.Contains("--help", StringComparer.Ordinal) || args.Contains("-h", StringComparer.Ordinal) || args.Contains("-?", StringComparer.Ordinal) || name.Length == 0)
            {
                using var help = new StringWriter(CultureInfo.InvariantCulture);
                await (name.Length == 0 ? CreateRootCommand().Parse(["--help"]) : parsed).InvokeAsync(new InvocationConfiguration
                {
                    Output = help,
                    Error = error,
                    ProcessTerminationTimeout = null,
                    EnableDefaultExceptionHandler = false,
                }, ct).ConfigureAwait(false);
                if (json)
                {
                    writer.WriteStartObject("result");
                    resultStarted = true;
                    writer.WriteString("help", help.ToString());
                    writer.WriteEndObject();
                }
                else
                {
                    output.Write(help.ToString());
                }
                exit = name.Length == 0 && args.Length == 0 ? ExitCodes.InvalidArguments : ExitCodes.Success;
            }
            else
            {
                Validate(parsed, name);
                if (json)
                {
                    writer.WriteStartObject("result");
                    resultStarted = true;
                }
                exit = await CliCommands.ExecuteAsync(name, parsed, json ? writer : null, output, error, ct).ConfigureAwait(false);
                if (json)
                {
                    writer.WriteEndObject();
                }
            }
        }
        catch (Exception exception)
        {
            (exit, string code) = exception switch
            {
                DatabaseLockedException => (ExitCodes.Locked, "Locked"),
                OperationCanceledException when ct.IsCancellationRequested => (ExitCodes.Canceled, "Canceled"),
                ArgumentException or FormatException => (ExitCodes.InvalidArguments, "InvalidArguments"),
                StratumException storage => (ExitCodes.Failure, storage.Code.ToString()),
                IOException or UnauthorizedAccessException or InvalidOperationException => (ExitCodes.Failure, "Io"),
                _ => (ExitCodes.Failure, "Internal"),
            };
            failure = new CliError(code, exception.Message,
                (exception as StratumCorruptionException)?.FileName, (exception as StratumCorruptionException)?.Offset);
            if (!json)
            {
                error.WriteLine(exception.Message);
            }
        }
        if (json)
        {
            while (writer.CurrentDepth > 1)
            {
                // Command handlers close arrays in finally blocks before returning control here.
                writer.WriteEndObject();
            }
            if (!resultStarted)
            {
                writer.WriteNull("result");
            }
            writer.WriteBoolean("success", exit == ExitCodes.Success);
            writer.WriteNumber("exitCode", exit);
            writer.WritePropertyName("error");
            JsonSerializer.Serialize(writer, failure, CliJsonContext.Default.CliError);
            writer.WriteEndObject();
            writer.Flush();
        }
        return exit;
    }

    private static void Validate(ParseResult parsed, string name)
    {
        string key = parsed.GetValue<string>("--key-encoding") ?? "utf8";
        string value = parsed.GetValue<string>("--value-encoding") ?? "utf8";
        if (key is not ("utf8" or "hex") || value is not ("utf8" or "hex" or "base64"))
        {
            throw new ArgumentException("Unsupported encoding.");
        }
        if (name == "put" && (parsed.GetValue<string>("value") is null) == (parsed.GetValue<string>("--value-file") is null))
        {
            throw new ArgumentException("Specify exactly one value or --value-file.");
        }
        if (name is "put" or "del" && parsed.GetValue<string>("--sync") is not ("none" or "interval" or "always"))
        {
            throw new ArgumentException("Unsupported sync mode.");
        }
        if (name == "scan" && parsed.GetValue<int>("--limit") < 0)
        {
            throw new ArgumentException("Limit must be nonnegative.");
        }
        if (name == "bench")
        {
            if (parsed.GetValue<string>("--workload") is not ("fill-seq" or "fill-random" or "overwrite" or "read-random" or "read-seq" or "seek-random") ||
                parsed.GetValue<int>("--count") is < 1 or > 10000000 || parsed.GetValue<int>("--key-size") != 16 || parsed.GetValue<int>("--value-size") != 100)
            {
                throw new ArgumentException("Choose a supported workload, count 1..10000000, key size 16 and value size 100.");
            }
        }
    }

    internal static byte[] Decode(string value, string encoding) => encoding switch
    {
        "hex" => Convert.FromHexString(value),
        "base64" => Convert.FromBase64String(value),
        _ => new UTF8Encoding(false, true).GetBytes(value),
    };

    internal static string Encode(ReadOnlySpan<byte> value, string encoding) => encoding switch
    {
        "hex" => Convert.ToHexString(value),
        "base64" => Convert.ToBase64String(value),
        _ => Encoding.UTF8.GetString(value),
    };

    private sealed class OutputStream(TextWriter output) : Stream
    {
        private readonly Decoder _decoder = Encoding.UTF8.GetDecoder();
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => output.Flush();
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            char[] chars = ArrayPool<char>.Shared.Rent(Encoding.UTF8.GetMaxCharCount(buffer.Length));
            try
            {
                int count = _decoder.GetChars(buffer, chars, false);
                output.Write(chars.AsSpan(0, count));
            }
            finally { ArrayPool<char>.Shared.Return(chars); }
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}



