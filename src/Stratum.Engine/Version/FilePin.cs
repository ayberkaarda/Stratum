namespace Stratum.Engine.Version;

/// <summary>
/// Protects a set of file numbers from obsolete-file collection (ARCHITECTURE 10: inspection sessions and
/// verification boundaries). Created by <see cref="VersionSet.PinFiles"/>. Thread-safe; disposal is idempotent.
/// </summary>
internal sealed class FilePin : IDisposable
{
    private readonly VersionSet _owner;
    private readonly ulong[] _numbers;
    private int _disposed;

    /// <summary>Initializes a pin whose numbers the owner has already registered.</summary>
    /// <param name="owner">The version set that registered the numbers.</param>
    /// <param name="numbers">The registered numbers; owned by the pin.</param>
    internal FilePin(VersionSet owner, ulong[] numbers)
    {
        _owner = owner;
        _numbers = numbers;
    }

    /// <summary>Gets the pinned numbers in the order they were given.</summary>
    public IReadOnlyList<ulong> Numbers => _numbers;

    /// <summary>Gets a value indicating whether the pin has been released.</summary>
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>Releases every number once and requests a collection pass. Calling it again has no effect.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _owner.Unpin(_numbers);
        }
    }
}
