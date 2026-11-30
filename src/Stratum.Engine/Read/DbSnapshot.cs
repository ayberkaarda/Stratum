namespace Stratum.Engine.Read;

/// <summary>A database-owned sequence registration, without a version or MemTable pin.</summary>
internal sealed class DbSnapshot(object owner, SnapshotRegistry registry, SnapshotRegistration registration,
    DateTimeOffset createdAt) : Snapshot
{
    public override ulong Sequence => registration.Sequence;
    public override DateTimeOffset CreatedAt => createdAt;
    public override bool IsDisposed => !registration.IsRegistered;

    public static ulong Resolve(Snapshot snapshot, object owner)
    {
        if (snapshot is not DbSnapshot resolved || !ReferenceEquals(resolved.Owner, owner))
        {
            throw new ArgumentException("Snapshot belongs to another database.", nameof(snapshot));
        }

        ObjectDisposedException.ThrowIf(resolved.IsDisposed, snapshot);
        return resolved.Sequence;
    }

    private object Owner { get; } = owner;
    public override void Dispose() => registry.Unregister(registration);
    internal void Invalidate() => Dispose();
}
