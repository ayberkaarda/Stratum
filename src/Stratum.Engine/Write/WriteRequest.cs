namespace Stratum.Engine.Write;

/// <summary>One admitted unit of work for the writer loop: an owned batch copy or a flush barrier.</summary>
internal sealed class WriteRequest
{
    private int _finished;

    private WriteRequest(byte[]? buffer, int length, int count, SyncMode mode)
    {
        Buffer = buffer;
        Length = length;
        Count = count;
        Mode = mode;
        IsFlush = buffer is null;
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

    /// <summary>Gets a value indicating whether this request is a flush barrier.</summary>
    public bool IsFlush { get; }

    /// <summary>Gets the completion observed by the caller; continuations never run on the writer loop.</summary>
    public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Creates a write request that owns <paramref name="buffer"/>.</summary>
    /// <param name="buffer">A pooled buffer holding the representation.</param>
    /// <param name="length">The representation length.</param>
    /// <param name="count">The number of operations; positive.</param>
    /// <param name="mode">The durability requirement.</param>
    /// <returns>The request.</returns>
    public static WriteRequest ForBatch(byte[] buffer, int length, int count, SyncMode mode) =>
        new(buffer, length, count, mode);

    /// <summary>Creates a flush barrier.</summary>
    /// <returns>The request.</returns>
    public static WriteRequest ForFlush() => new(null, 0, 0, SyncMode.Always);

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
