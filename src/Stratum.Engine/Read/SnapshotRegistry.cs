using System.Diagnostics;

namespace Stratum.Engine.Read;

/// <summary>One sequence retention owned by a snapshot or an iterator.</summary>
internal sealed class SnapshotRegistration(SnapshotRegistry registry, ulong sequence, bool isExplicit)
{
    internal SnapshotRegistry Registry { get; } = registry;
    private int _registered = 1;
    public ulong Sequence { get; } = sequence;
    public bool IsExplicit { get; } = isExplicit;
    public bool IsRegistered => Volatile.Read(ref _registered) != 0;
    internal void MarkReleased() => Volatile.Write(ref _registered, 0);
}

/// <summary>Sequence-ordered retention multiset serialized with metadata publication.</summary>
internal sealed class SnapshotRegistry(Lock metadataLock)
{
    private readonly Lock _metadataLock = metadataLock;
    private readonly SortedSet<ulong> _sequences = [];
    private readonly Dictionary<ulong, int> _counts = [];
    private int _explicitCount;

    public int ExplicitCount => Volatile.Read(ref _explicitCount);
    public ulong? OldestSequence
    {
        get
        {
            Debug.Assert(_metadataLock.IsHeldByCurrentThread);
            return _sequences.Count == 0 ? null : _sequences.Min;
        }
    }

    public SnapshotRegistration Register(ulong sequence, bool isExplicit)
    {
        Debug.Assert(_metadataLock.IsHeldByCurrentThread);
        var registration = new SnapshotRegistration(this, sequence, isExplicit);
        _counts.TryGetValue(sequence, out int count);
        _counts[sequence] = count + 1;
        _sequences.Add(sequence);
        if (isExplicit)
        {
            Interlocked.Increment(ref _explicitCount);
        }

        return registration;
    }

    public void Unregister(SnapshotRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(registration);
        if (!ReferenceEquals(registration.Registry, this))
        {
            throw new ArgumentException("Retention belongs to another registry.", nameof(registration));
        }

        lock (_metadataLock)
        {
            if (!registration.IsRegistered)
            {
                return;
            }

            int count = _counts[registration.Sequence];
            if (count == 1)
            {
                _counts.Remove(registration.Sequence);
                _sequences.Remove(registration.Sequence);
            }
            else
            {
                _counts[registration.Sequence] = count - 1;
            }

            registration.MarkReleased();
            if (registration.IsExplicit)
            {
                Interlocked.Decrement(ref _explicitCount);
            }
        }
    }
}
