namespace Stratum.Engine.Write;

/// <summary>One admitted unit of work for the writer loop: an owned batch copy, a flush barrier or a sync
/// boundary.</summary>
internal sealed class WriteRequest
{
    private int _finished;

    private WriteRequest(byte[]? buffer, int length, int count, SyncMode mode, long startTimestamp,
        bool isSyncBoundary = false)
    {
        IsSyncBoundary = isSyncBoundary;
        Buffer = buffer;
        Length = length;
        Count = count;
        Mode = mode;
        IsFlush = buffer is null;
        StartTimestamp = startTimestamp;
    }

    /// <summary>Gets the pooled buffer holding the representation, header included; null for a flush barrier or
    /// after <see cref="TakeBuffer"/>.</summary>
    public byte[]? Buffer { get; private set; }

    /// <summary>Gets the representation length, which is also the number of admission bytes the request holds.</summary>
    public int Length { get; }

    /// <summary>Gets the number of operations.</summary>
    public int Count { get; }

    /// <summary>Gets the durability requirement of the request.</summary>
    public SyncMode Mode { get; }

    /// <summary>Gets a value indicating whether this request is a control request (a flush barrier or a sync
    /// boundary) rather than a write: it holds no buffer and no admission permits.</summary>
    public bool IsFlush { get; }

    /// <summary>Gets a value indicating whether this control request is a sync boundary, which syncs the active
    /// segment without rotating it.</summary>
    public bool IsSyncBoundary { get; }

    /// <summary>Gets or sets the boundary a completed sync-boundary request captured.</summary>
    public WalBoundary SyncBoundary { get; set; }

    /// <summary>Gets the timestamp of the invocation that created the request, for the write latency.</summary>
    public long StartTimestamp { get; }

    /// <summary>Gets or sets the key and value bytes of the request, counted by the writer loop when it applies
    /// the request.</summary>
    public long UserBytes { get; set; }

    /// <summary>Gets or sets the barrier boundary of a flush barrier: every MemTable whose WAL number is at most
    /// this value must be installed as a table before the barrier is satisfied.</summary>
    public ulong BarrierWalNumber { get; set; }

    /// <summary>Gets the completion observed by the caller; continuations never run on the writer loop.</summary>
    public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Creates a write request that owns <paramref name="buffer"/>.</summary>
    /// <param name="buffer">A pooled buffer holding the representation.</param>
    /// <param name="length">The representation length.</param>
    /// <param name="count">The number of operations; positive.</param>
    /// <param name="mode">The durability requirement.</param>
    /// <param name="startTimestamp">The invocation timestamp.</param>
    /// <returns>The request.</returns>
    public static WriteRequest ForBatch(byte[] buffer, int length, int count, SyncMode mode, long startTimestamp) =>
        new(buffer, length, count, mode, startTimestamp);

    /// <summary>Creates a flush barrier.</summary>
    /// <returns>The request.</returns>
    public static WriteRequest ForFlush() => new(null, 0, 0, SyncMode.Always, 0);

    /// <summary>Creates a sync boundary request.</summary>
    /// <returns>The request.</returns>
    public static WriteRequest ForSyncBoundary() => new(null, 0, 0, SyncMode.Always, 0, isSyncBoundary: true);

    /// <summary>Marks the request as finished.</summary>
    /// <returns>True for the first call only, so a request is completed and releases its permits once.</returns>
    public bool TryMarkFinished() => Interlocked.Exchange(ref _finished, 1) == 0;

    /// <summary>Takes ownership of the buffer away from the request.</summary>
    /// <returns>The buffer, or null when it was already taken or the request is a barrier.</returns>
    public byte[]? TakeBuffer()
    {
        byte[]? buffer = Buffer;
        Buffer = null;
        return buffer;
    }
}
