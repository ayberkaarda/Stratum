using Stratum.Engine.Cache;
using Stratum.Engine.Diagnostics;
using Stratum.Engine.IO;
using Stratum.Engine.Primitives.Comparers;
using Stratum.Engine.Version;

namespace Stratum.Engine.Compaction;

/// <summary>The dependencies shared by the flush and compaction workers of one database instance.</summary>
/// <param name="FileSystem">The file system that holds the database.</param>
/// <param name="Directory">The database directory.</param>
/// <param name="Options">The validated database options.</param>
/// <param name="Comparer">The database internal key comparer.</param>
/// <param name="Versions">The version coordinator; the only route to the version layer.</param>
/// <param name="TableCache">The table cache that opens compaction inputs.</param>
/// <param name="Events">The event sink; never blocks.</param>
/// <param name="Metrics">The metrics recorder, or <see langword="null"/> in unit tests.</param>
/// <param name="OldestRetainedSequence">The compaction retention boundary: the oldest registered snapshot
/// sequence, else the visible sequence. Called only while holding the coordinator's metadata lock.</param>
/// <param name="ReportFailure">Reports a job failure other than cancellation as the database's background failure;
/// called outside every lock, once per failed job.</param>
/// <param name="TimeProvider">The clock for table creation times and job durations.</param>
internal sealed record BackgroundJobContext(
    IFileSystem FileSystem,
    string Directory,
    StratumOptions Options,
    InternalKeyComparer Comparer,
    IVersionCoordinator Versions,
    TableCache TableCache,
    IEngineEventSink Events,
    EngineMetrics? Metrics,
    Func<ulong> OldestRetainedSequence,
    Action<Exception> ReportFailure,
    TimeProvider TimeProvider);
