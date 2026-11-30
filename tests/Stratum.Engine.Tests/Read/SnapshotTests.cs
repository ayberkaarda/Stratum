using Stratum.Engine.Read;

namespace Stratum.Engine.Tests.Read;

public sealed class SnapshotTests
{
    [Fact]
    public void RegistryOrdersDuplicateSequencesAndCountsOnlyExplicitSnapshots()
    {
        using var fixture = new ReadFixture();
        lock (fixture.MetadataLock) { Assert.Null(fixture.Registry.OldestSequence); }
        SnapshotRegistration last = fixture.Register(30, true);
        SnapshotRegistration first = fixture.Register(10, true);
        SnapshotRegistration duplicate = fixture.Register(10);
        SnapshotRegistration middle = fixture.Register(20);
        lock (fixture.MetadataLock) { Assert.Equal(10UL, fixture.Registry.OldestSequence); }
        Assert.Equal(2, fixture.Registry.ExplicitCount);
        Assert.True(first.IsExplicit);
        Assert.Equal(10UL, first.Sequence);
        fixture.Registry.Unregister(first);
        fixture.Registry.Unregister(first);
        Assert.False(first.IsRegistered);
        lock (fixture.MetadataLock) { Assert.Equal(10UL, fixture.Registry.OldestSequence); }
        fixture.Registry.Unregister(duplicate);
        lock (fixture.MetadataLock) { Assert.Equal(20UL, fixture.Registry.OldestSequence); }
        fixture.Registry.Unregister(middle);
        lock (fixture.MetadataLock) { Assert.Equal(30UL, fixture.Registry.OldestSequence); }
        fixture.Registry.Unregister(last);
        lock (fixture.MetadataLock) { Assert.Null(fixture.Registry.OldestSequence); }
        Assert.Equal(0, fixture.Registry.ExplicitCount);
        Assert.Throws<ArgumentNullException>(() => fixture.Registry.Unregister(null!));
        var foreign = new SnapshotRegistry(new Lock());
        Assert.Throws<ArgumentException>(() => foreign.Unregister(first));
    }

    [Fact]
    public void SnapshotIdentityDisposalAndIteratorRetentionAreIndependent()
    {
        using var fixture = new ReadFixture();
        object owner = new();
        using DbSnapshot snapshot = fixture.Snapshot(owner, 3);
        Assert.False(snapshot.IsDisposed);
        Assert.Equal(3UL, DbSnapshot.Resolve(snapshot, owner));
        Assert.Throws<ArgumentException>(() => DbSnapshot.Resolve(snapshot, new object()));
        Assert.Throws<ArgumentException>(() => DbSnapshot.Resolve(new OtherSnapshot(), owner));
        ReadView view = fixture.View();
        using DbIterator iterator = fixture.Iterator(view, snapshot.Sequence);
        Assert.Equal(2, view.ReferenceCount);
        snapshot.Dispose();
        snapshot.Invalidate();
        Assert.True(snapshot.IsDisposed);
        Assert.Equal(3UL, snapshot.Sequence);
        Assert.Equal(DateTimeOffset.UnixEpoch, snapshot.CreatedAt);
        Assert.Equal(0, fixture.Registry.ExplicitCount);
        lock (fixture.MetadataLock) { Assert.Equal(3UL, fixture.Registry.OldestSequence); }
        Assert.Throws<ObjectDisposedException>(() => DbSnapshot.Resolve(snapshot, owner));
        iterator.SeekToFirst();
        iterator.Dispose();
        lock (fixture.MetadataLock) { Assert.Null(fixture.Registry.OldestSequence); }
        Assert.Equal(1, view.ReferenceCount);
        view.Release();
    }

    private sealed class OtherSnapshot : Snapshot
    {
        public override ulong Sequence => 1;
        public override DateTimeOffset CreatedAt => DateTimeOffset.UnixEpoch;
        public override bool IsDisposed => false;
        public override void Dispose() => GC.KeepAlive(this);
    }
}
