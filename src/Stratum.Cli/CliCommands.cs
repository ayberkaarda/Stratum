using System.Buffers;
using System.Buffers.Binary;
using System.CommandLine;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Stratum.Cli;

internal static class CliCommands
{
    internal static async Task<int> ExecuteAsync(string name, ParseResult parsed, Utf8JsonWriter? json,
        TextWriter output, TextWriter error, CancellationToken ct)
    {
        string keyEncoding = parsed.GetValue<string>("--key-encoding") ?? "utf8";
        string valueEncoding = parsed.GetValue<string>("--value-encoding") ?? "utf8";
        byte[]? Key(string option) => parsed.GetValue<string>(option) is { } text ? CliApplication.Decode(text, keyEncoding) : null;
        if (name is "verify" or "repair" or "dump-wal" or "dump-manifest")
        {
            return await MaintenanceCommands.ExecuteAsync(name, parsed, json, output, ct).ConfigureAwait(false);
        }
        if (name == "dump-sst")
        {
            return await DumpAsync(parsed, json, output, ct).ConfigureAwait(false);
        }
        // Decode user input before opening a writable session.
        byte[]? key = name is "put" or "get" or "del" ? Key("key") : null;
        byte[]? value = null;
        if (name == "put")
        {
            value = parsed.GetValue<string>("--value-file") is { } file
                ? await File.ReadAllBytesAsync(file, ct).ConfigureAwait(false)
                : CliApplication.Decode(parsed.GetValue<string>("value")!, valueEncoding);
        }
        byte[]? lower = Key(name == "compact" ? "--start" : "--from");
        byte[]? upper = Key(name == "compact" ? "--end" : "--to");
        if (name == "scan" && Key("--prefix") is { } prefix)
        {
            if (lower is null || lower.AsSpan().SequenceCompareTo(prefix) < 0) { lower = prefix; }
            byte[]? successor = Successor(prefix);
            if (successor is not null && (upper is null || upper.AsSpan().SequenceCompareTo(successor) > 0)) { upper = successor; }
        }
        StratumDb db = await StratumDb.OpenAsync(parsed.GetValue<string>("db")!, new StratumOptions
        {
            ReadOnly = name is "get" or "scan" or "stats",
            CreateIfMissing = name is "put" or "bench",
        }, ct).ConfigureAwait(false);
        await using ConfiguredAsyncDisposable databaseLifetime = db.ConfigureAwait(false);
        switch (name)
        {
            case "get":
                var destination = new ArrayBufferWriter<byte>();
                bool found = db.TryGet(key, destination);
                json?.WriteBoolean("found", found);
                if (found)
                {
                    if (parsed.GetValue<string>("--out") is { } path)
                    {
                        await File.WriteAllBytesAsync(path, destination.WrittenMemory.ToArray(), ct).ConfigureAwait(false);
                    }
                    else if (json is null) { output.WriteLine(CliApplication.Encode(destination.WrittenSpan, valueEncoding)); }
                    json?.WriteBase64String("value", destination.WrittenSpan);
                }
                else if (json is null) { error.WriteLine("Key not found."); }
                break;
            case "put":
            case "del":
                var options = new WriteOptions { SyncMode = Enum.Parse<SyncMode>(parsed.GetValue<string>("--sync")!, true) };
                if (name == "put") { await db.PutAsync(key!, value!, options, ct).ConfigureAwait(false); }
                else { await db.DeleteAsync(key!, options, ct).ConfigureAwait(false); }
                json?.WriteBoolean("written", true);
                if (json is null) { output.WriteLine("OK"); }
                break;
            case "scan":
                using (StratumIterator iterator = db.CreateIterator(new ReadOptions { LowerBound = Memory(lower), UpperBound = Memory(upper) }))
                {
                    bool reverse = parsed.GetValue<bool>("--reverse");
                    bool keysOnly = parsed.GetValue<bool>("--keys-only");
                    int limit = parsed.GetValue<int>("--limit");
                    if (reverse) { iterator.SeekToLast(); } else { iterator.SeekToFirst(); }
                    json?.WriteStartArray("entries");
                    try
                    {
                        for (int i = 0; iterator.IsValid && i < limit; i++)
                        {
                            ct.ThrowIfCancellationRequested();
                            if (json is null)
                            {
                                output.Write(CliApplication.Encode(iterator.Key, keyEncoding));
                                if (!keysOnly) { output.Write("\t" + CliApplication.Encode(iterator.Value, valueEncoding)); }
                                output.WriteLine();
                            }
                            else
                            {
                                json.WriteStartObject();
                                json.WriteBase64String("key", iterator.Key);
                                if (!keysOnly) { json.WriteBase64String("value", iterator.Value); }
                                json.WriteString("sequence", iterator.Sequence.ToString(CultureInfo.InvariantCulture));
                                json.WriteEndObject();
                                json.Flush();
                            }
                            if (reverse) { iterator.Prev(); } else { iterator.Next(); }
                        }
                    }
                    finally { json?.WriteEndArray(); }
                }
                break;
            case "stats":
                EngineStats stats = db.GetStats();
                VersionDescription version = db.DescribeCurrentVersion();
                if (json is null)
                {
                    output.WriteLine(FormattableString.Invariant($"Sequence: {stats.VisibleSequence}; L0 files: {stats.L0FileCount}; live files: {version.Files.Count}"));
                    CliRendering.WriteDescription("stats", stats, CliJsonContext.Default.EngineStats, output);
                    CliRendering.WriteDescription("version", version, CliJsonContext.Default.VersionDescription, output);
                }
                else
                {
                    json.WritePropertyName("stats");
                    JsonSerializer.Serialize(json, stats, CliJsonContext.Default.EngineStats);
                    json.WritePropertyName("version");
                    JsonSerializer.Serialize(json, version, CliJsonContext.Default.VersionDescription);
                }
                break;
            case "flush":
                await db.FlushAsync(ct).ConfigureAwait(false);
                json?.WriteBoolean("flushed", true);
                if (json is null) { output.WriteLine("Flushed."); }
                break;
            case "compact":
                await db.CompactRangeAsync(Memory(lower), Memory(upper), ct).ConfigureAwait(false);
                json?.WriteBoolean("compacted", true);
                if (json is null) { output.WriteLine("Compacted."); }
                break;
            case "bench":
                BenchResult result = await BenchmarkAsync(db, parsed, ct).ConfigureAwait(false);
                if (json is null)
                {
                    output.WriteLine(FormattableString.Invariant($"Operations: {result.Operations}; seconds: {result.ElapsedSeconds:F6}; operations/second: {result.OperationsPerSecond:F2}; p50 us: {result.P50Microseconds:F2}; p99 us: {result.P99Microseconds:F2}; seed: {result.Seed}"));
                }
                else
                {
                    json.WritePropertyName("benchmark");
                    JsonSerializer.Serialize(json, result, CliJsonContext.Default.BenchResult);
                }
                break;
        }
        return ExitCodes.Success;
    }

    private static ReadOnlyMemory<byte>? Memory(byte[]? bytes) => bytes is null ? (ReadOnlyMemory<byte>?)null : new ReadOnlyMemory<byte>(bytes);

    private static byte[]? Successor(byte[] prefix)
    {
        byte[] next = (byte[])prefix.Clone();
        for (int i = next.Length - 1; i >= 0; i--)
        {
            if (next[i] != byte.MaxValue) { next[i]++; return next[..(i + 1)]; }
        }
        return null;
    }

    private static async Task<int> DumpAsync(ParseResult parsed, Utf8JsonWriter? json, TextWriter output, CancellationToken ct)
    {
        SstInspection inspection = await StratumInspection.OpenSstAsync(parsed.GetValue<string>("file")!, ct: ct).ConfigureAwait(false);
        await using ConfiguredAsyncDisposable inspectionLifetime = inspection.ConfigureAwait(false);
        if (json is null)
        {
            output.WriteLine(FormattableString.Invariant($"Format: {inspection.Footer.FormatVersion}; entries: {inspection.Properties.Entries}; blocks: {inspection.Blocks.Count}"));
            CliRendering.WriteDescription("footer", inspection.Footer, CliJsonContext.Default.SstFooter, output);
            CliRendering.WriteDescription("properties", inspection.Properties, CliJsonContext.Default.SstProperties, output);
            CliRendering.WriteDescription("blocks", inspection.Blocks, CliJsonContext.Default.IReadOnlyListBlockDescription, output);
            CliRendering.WriteDescription("index", inspection.Index, CliJsonContext.Default.IReadOnlyListIndexEntry, output);
            CliRendering.WriteDescription("bloom", inspection.Bloom, CliJsonContext.Default.BloomDescription, output);
        }
        else
        {
            json.WritePropertyName("footer"); JsonSerializer.Serialize(json, inspection.Footer, CliJsonContext.Default.SstFooter);
            json.WritePropertyName("properties"); JsonSerializer.Serialize(json, inspection.Properties, CliJsonContext.Default.SstProperties);
            json.WritePropertyName("blocks"); JsonSerializer.Serialize(json, inspection.Blocks, CliJsonContext.Default.IReadOnlyListBlockDescription);
            json.WritePropertyName("index"); JsonSerializer.Serialize(json, inspection.Index, CliJsonContext.Default.IReadOnlyListIndexEntry);
            json.WritePropertyName("bloom"); JsonSerializer.Serialize(json, inspection.Bloom, CliJsonContext.Default.BloomDescription);
        }
        ulong? offset = parsed.GetValue<ulong?>("--block");
        if (offset.HasValue && !inspection.Blocks.Any(b => b.Handle.Offset == offset)) { throw new ArgumentException("Block offset is not present in the table."); }
        if (parsed.GetValue<bool>("--entries") || offset.HasValue)
        {
            json?.WriteStartArray("entries");
            try
            {
                foreach (BlockDescription block in inspection.Blocks.Where(b => offset.HasValue ? b.Handle.Offset == offset : b.Kind == BlockKind.Data))
                {
                    await foreach (InspectedEntry entry in inspection.ReadBlockAsync(block.Handle, ct).ConfigureAwait(false))
                    {
                        if (json is null) { output.WriteLine($"{Convert.ToHexString(entry.Key.Span)}\t{Convert.ToHexString(entry.Value.Span)}"); }
                        else { JsonSerializer.Serialize(json, entry, CliJsonContext.Default.InspectedEntry); json.Flush(); }
                    }
                }
            }
            finally { json?.WriteEndArray(); }
        }
        if (parsed.GetValue<bool>("--verify"))
        {
            VerifyReport report = await inspection.VerifyAsync(ct).ConfigureAwait(false);
            if (json is null) { output.WriteLine(report.IsValid && report.Complete ? "Valid." : "Invalid or incomplete."); }
            else { json.WritePropertyName("verification"); JsonSerializer.Serialize(json, report, CliJsonContext.Default.VerifyReport); }
            return report.IsValid && report.Complete ? ExitCodes.Success : ExitCodes.Failure;
        }
        return ExitCodes.Success;
    }

    private static async Task<BenchResult> BenchmarkAsync(StratumDb db, ParseResult parsed, CancellationToken ct)
    {
        int count = parsed.GetValue<int>("--count");
        int seed = parsed.GetValue<int>("--seed");
        string workload = parsed.GetValue<string>("--workload")!;
        Random random = new(seed);
        double[] latencies = new double[count];
        byte[] key = new byte[16];
        byte[] value = new byte[100];
        random.NextBytes(value);
        using StratumIterator? iterator = workload is "read-seq" or "seek-random" ? db.CreateIterator() : null;
        var destination = new ArrayBufferWriter<byte>();
        iterator?.SeekToFirst();
        int[]? order = workload == "fill-random" ? Enumerable.Range(0, count).ToArray() : null;
        if (order is not null) { random.Shuffle(order); }
        int operations = 0;
        long start = Stopwatch.GetTimestamp();
        for (int i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (workload == "read-seq" && !iterator!.IsValid) { break; }
            int index = order is not null ? order[i] : workload is "read-random" or "seek-random" ? random.Next(count) : i;
            BinaryPrimitives.WriteInt64BigEndian(key.AsSpan(8), index);
            long before = Stopwatch.GetTimestamp();
            switch (workload)
            {
                case "fill-seq":
                case "fill-random":
                case "overwrite":
                    await db.PutAsync(key, value, ct: ct).ConfigureAwait(false); break;
                case "read-random": destination.Clear(); db.TryGet(key, destination); break;
                case "seek-random": iterator!.Seek(key); break;
                case "read-seq": _ = iterator!.Key.Length; _ = iterator.Value.Length; iterator.Next(); break;
            }
            latencies[operations++] = Stopwatch.GetElapsedTime(before).TotalMicroseconds;
        }
        double elapsed = Stopwatch.GetElapsedTime(start).TotalSeconds;
        Array.Sort(latencies, 0, operations);
        return new BenchResult(operations, elapsed, operations / elapsed,
            operations == 0 ? 0 : latencies[(operations - 1) / 2],
            operations == 0 ? 0 : latencies[(int)Math.Ceiling(operations * 0.99) - 1], seed);
    }
}





