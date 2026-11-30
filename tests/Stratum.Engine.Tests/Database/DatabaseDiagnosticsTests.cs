using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Stratum.Engine.Diagnostics;
using Stratum.Engine.IO;
using static Stratum.Engine.Tests.Database.DatabaseTestKit;
using static Stratum.Engine.Tests.Database.LsmTestSupport;

namespace Stratum.Engine.Tests.Database;

[Collection(MeterListenerGroup.Name)]
public sealed class DatabaseDiagnosticsTests
{
    [Fact]
    public async Task Events_and_metrics_describe_writes_flushes_and_compactions()
    {
        var listener = new RecordingListener();
        string label = "diag-" + Guid.NewGuid().ToString("N");
        var totals = new ConcurrentDictionary<string, double>(StringComparer.Ordinal);
        var observed = new ConcurrentDictionary<string, double>(StringComparer.Ordinal);
        using var meters = new MeterListener();
        meters.InstrumentPublished = (instrument, subscriber) =>
        {
            if (instrument.Meter.Name == EngineMetrics.MeterName)
            {
                subscriber.EnableMeasurementEvents(instrument);
            }
        };
        meters.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Record(instrument, value, tags));
        meters.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Record(instrument, value, tags));
        meters.Start();

        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        var model = new SortedDictionary<string, string>(StringComparer.Ordinal);
        StratumOptions options = Small(listener) with { MetricsLabel = label };
        await using (StratumDb db = await OpenAsync(fileSystem, path, options))
        {
            await ApplyWorkloadAsync(db, model, 21, 200, 100);
            await db.CompactRangeAsync(null, null, Token);
            AssertMatches(db, model, 100);
            meters.RecordObservableInstruments();

            EngineStats stats = db.GetStats();
            Assert.False(stats.IsFaulted);
            Assert.Null(stats.LastBackgroundError);
            Assert.Null(stats.LastListenerError);
            Assert.Equal(db.VisibleSequence, stats.VisibleSequence);
            Assert.Equal(7, stats.Levels.Count);
            Assert.Equal(stats.Levels[0].FileCount, stats.L0FileCount);
            Assert.True(stats.Levels[6].Bytes > 0);
            Assert.True(stats.PinnedVersionCount >= 1);
            Assert.Equal(0, stats.PendingWriteRequests);
            Assert.Equal(0, stats.PendingWriteBytes);
            Assert.Contains(stats.Metrics, sample => sample.Name == "stratum.write.operations" && sample.Value > 0);

            // The full forward scan in AssertMatches established the logical-bytes baseline.
            Assert.True(stats.LogicalBytesEstimateValid);
            Assert.NotNull(stats.LogicalBytesEstimatedAt);
            Assert.True(stats.LogicalBytesEstimate > 0);

            VersionDescription version = db.DescribeCurrentVersion();
            Assert.Equal(version.Files.Count, stats.Levels.Sum(level => level.FileCount));
            Assert.Equal(stats.VisibleSequence, version.VisibleSequence);
        }

        Assert.True(totals["stratum.write.operations"] >= 200);
        Assert.True(totals["stratum.write.user.bytes"] > 0);
        Assert.True(totals["stratum.wal.bytes"] > totals["stratum.write.user.bytes"]);
        Assert.True(totals["stratum.flush.bytes"] > 0);
        Assert.True(totals["stratum.compaction.write.bytes"] > 0);
        Assert.True(totals["stratum.read.operations"] >= 100);
        Assert.True(totals["stratum.iterator.entries"] > 0);
        Assert.True(observed["stratum.write.amplification"] > 1);
        Assert.True(observed["stratum.space.amplification"] > 0);
        Assert.True(observed["stratum.memtable.bytes"] > 0);
        Assert.True(observed.ContainsKey("stratum.l0.files"));
        Assert.True(observed.ContainsKey("stratum.compaction.pending.bytes"));
        Assert.True(observed.ContainsKey("stratum.memtable.immutable.count"));
        Assert.True(observed.ContainsKey("stratum.write.queue.requests"));
        Assert.True(observed.ContainsKey("stratum.write.queue.bytes"));
        Assert.True(observed.ContainsKey("stratum.snapshots"));
        Assert.True(observed["stratum.versions.pinned"] >= 1);
        Assert.True(observed["stratum.table.cache.entries"] >= 0);
        Assert.True(observed.ContainsKey("stratum.table.cache.metadata.bytes"));
        Assert.True(observed.ContainsKey("stratum.cache.resident.bytes"));
        Assert.True(observed.ContainsKey("stratum.cache.pinned.bytes"));
        Assert.True(observed["stratum.cache.requests"] > 0);

        EngineEvent[] events = listener.Events;
        for (int index = 1; index < events.Length; index++)
        {
            Assert.True(events[index].Id > events[index - 1].Id);
        }

        Assert.All(events, item => Assert.Equal(label, item.DatabaseLabel));
        Assert.NotEmpty(listener.OfKind(EngineEventKind.WalRolled));
        Assert.Contains(listener.OfKind(EngineEventKind.FlushEnd), item => item.Job!.Status == JobStatus.Succeeded);
        Assert.Contains(listener.OfKind(EngineEventKind.CompactionEnd), item => item.Job!.Outputs.Count > 0);
        Assert.Empty(listener.OfKind(EngineEventKind.BackgroundError));

        void Record(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                if (tag.Key == EngineMetrics.DatabaseTagName && Equals(tag.Value, label))
                {
                    totals.AddOrUpdate(instrument.Name, value, (_, total) => total + value);
                    observed[instrument.Name] = value;
                    return;
                }
            }
        }
    }

    [Fact]
    public async Task Recovery_discards_are_reported_as_background_error_events()
    {
        var listener = new RecordingListener();
        var fileSystem = new InMemoryFileSystem();
        string path = NewPath();
        SeedManifest(fileSystem, path, 1);
        long[] offsets = WriteLog(fileSystem, path, 1, Record(1, ("a", "1")), Record(2, ("b", "2")));
        Truncate(fileSystem, LogPath(path, 1), offsets[2] - 3);

        await using (StratumDb db = await OpenAsync(fileSystem, path, new StratumOptions { EventListener = listener }))
        {
            Assert.Equal("1", Get(db, "a"));
        }

        EngineEvent recovery = Assert.Single(listener.OfKind(EngineEventKind.BackgroundError));
        Assert.Equal("recovery", recovery.Error!.Operation);
        Assert.Equal(nameof(StratumErrorCode.Corruption), recovery.Error.Code);
        Assert.Equal("000001.log", recovery.Error.FileName);
        Assert.Equal(offsets[1], recovery.Error.Offset);
        Assert.Equal(offsets[2] - 3 - offsets[1], recovery.Error.DiscardedBytes);
    }

    [Fact]
    public async Task Listener_failures_are_isolated_and_exposed_in_statistics()
    {
        var fileSystem = new InMemoryFileSystem();
        await using StratumDb db = await OpenAsync(fileSystem, NewPath(),
            new StratumOptions { EventListener = new ThrowingListener() });
        await PutAsync(db, "a", "1");
        await db.FlushAsync(Token);
        await WaitUntilAsync(() => db.GetStats().LastListenerError is not null, "the listener failure is recorded");
        Assert.Contains(nameof(InvalidOperationException), db.GetStats().LastListenerError, StringComparison.Ordinal);
        Assert.False(db.GetStats().IsFaulted);
        await PutAsync(db, "b", "2");
    }

    private sealed class ThrowingListener : IEngineEventListener
    {
        public void OnEvent(EngineEvent value) => throw new InvalidOperationException("Listener failure.");
    }
}

/// <summary>Runs tests with process-wide meter listeners alone: a listener observes every database's instruments and
/// would disturb the allocation measurements of tests running in parallel.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class MeterListenerGroup
{
    public const string Name = "Meter listeners";
}
