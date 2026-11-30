namespace Stratum;

/// <summary>A retained sequence boundary for reads from one database.</summary>
/// <remarks>Disposal releases retention. Sequence and creation time remain readable after disposal.</remarks>
public abstract class Snapshot : IDisposable
{
    /// <summary>Initializes a snapshot supplied by the engine.</summary>
    private protected Snapshot()
    {
    }

    /// <summary>Gets the published sequence captured at acquisition.</summary>
    public abstract ulong Sequence { get; }

    /// <summary>Gets the acquisition time.</summary>
    public abstract DateTimeOffset CreatedAt { get; }

    /// <summary>Gets whether retention has been released.</summary>
    public abstract bool IsDisposed { get; }

    /// <summary>Releases retention; repeated calls have no effect.</summary>
    public abstract void Dispose();
}
