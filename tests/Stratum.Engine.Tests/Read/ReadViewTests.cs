using Stratum.Engine.MemTable;
using Stratum.Engine.Primitives.Comparers;
using Stratum.Engine.Read;
using Stratum.Engine.Version;

namespace Stratum.Engine.Tests.Read;

public sealed class ReadViewTests
{
    [Fact]
    public void ViewPinsItsVersionUntilTheLastRelease()
    {
        int released = 0;
        LsmVersion version = Version(1, () => released++);
        MemTableSegment active = Segment(9);
        MemTableSegment[] immutables = [Segment(7), Segment(4)];

        var view = new ReadView(active, immutables, version, 15);
        version.Release();

        Assert.Same(active, view.Active);
        Assert.Equal(2, view.Immutables.Length);
        Assert.Same(immutables[1], view.Immutables[1]);
        Assert.Same(version, view.Version);
        Assert.Equal(15UL, view.Ceiling);
        Assert.Equal(1, version.ReferenceCount);
        Assert.True(view.TryAcquire());
        view.Release();
        Assert.Equal(0, released);
        view.Release();
        Assert.Equal(1, released);
        Assert.Equal(0, view.ReferenceCount);
        Assert.False(view.TryAcquire());
        Assert.Throws<InvalidOperationException>(view.Release);
    }

    [Fact]
    public void ImmutablesMustBeNewestFirstBelowTheActiveNumber()
    {
        LsmVersion version = Version(1);

        Assert.Throws<ArgumentException>(() => new ReadView(Segment(5), [Segment(5)], version, 0));
        Assert.Throws<ArgumentException>(() => new ReadView(Segment(9), [Segment(3), Segment(4)], version, 0));
        Assert.Throws<ArgumentNullException>(() => new ReadView(Segment(9), [null!], version, 0));
        Assert.Throws<ArgumentNullException>(() => new ReadView(null!, [], version, 0));
        Assert.Throws<ArgumentNullException>(() => new ReadView(Segment(9), null!, version, 0));
        Assert.Throws<ArgumentNullException>(() => new ReadView(Segment(9), [], null!, 0));
        Assert.Equal(1, version.ReferenceCount);
        version.Release();
        Assert.Throws<ObjectDisposedException>(() => new ReadView(Segment(9), [], version, 0));
    }

    [Fact]
    public void CeilingOnlyRises()
    {
        var view = new ReadView(Segment(2), [], Version(1), 10);

        view.PublishCeiling(10);
        view.PublishCeiling(11);
        Assert.Equal(11UL, view.Ceiling);
        Assert.Throws<ArgumentOutOfRangeException>(() => view.PublishCeiling(9));
    }

    [Fact]
    public void MemTableBytesAddUpTheSegments()
    {
        MemTableSegment active = Segment(5);
        MemTableSegment immutable = Segment(3);
        immutable.Table.Add(1, EntryType.Put, "k"u8, "v"u8);
        var view = new ReadView(active, [immutable], Version(1), 1);

        Assert.Equal(active.Table.ApproximateMemoryUsage, view.ActiveMemTableBytes);
        Assert.Equal(immutable.Table.ApproximateMemoryUsage, view.ImmutableMemTableBytes);
        Assert.True(view.ImmutableMemTableBytes > 0);
    }

    [Fact]
    public void SegmentValidatesItsArguments()
    {
        Assert.Throws<ArgumentNullException>(() => new MemTableSegment(null!, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new MemTableSegment(Table(), 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new MemTableSegment(Table(), (ulong)long.MaxValue + 1));
        Assert.Equal(3UL, new MemTableSegment(Table(), 3).WalNumber);
    }

    [Fact]
    public void SlotPublishesAndReleasesPreviousViews()
    {
        int released = 0;
        LsmVersion first = Version(1, () => released++);
        LsmVersion second = Version(2, () => released++);
        var slot = new ReadViewSlot(new ReadView(Segment(2), [], first, 0));
        first.Release();

        ReadView pinned = slot.Acquire();
        Assert.Same(pinned, slot.Current);
        Assert.Equal(2, pinned.ReferenceCount);

        var next = new ReadView(Segment(3), [Segment(2)], second, 0);
        second.Release();
        slot.Publish(next);
        Assert.Same(next, slot.Current);
        Assert.Equal(1, pinned.ReferenceCount);
        Assert.Equal(0, released);
        pinned.Release();
        Assert.Equal(1, released);
        Assert.Throws<ArgumentException>(() => slot.Publish(next));
        Assert.Throws<ArgumentNullException>(() => slot.Publish(null!));

        slot.Dispose();
        slot.Dispose();
        Assert.Equal(2, released);
        Assert.Throws<ObjectDisposedException>(() => slot.Acquire());
        Assert.Throws<ObjectDisposedException>(() => slot.Publish(new ReadView(Segment(4), [], Version(3), 0)));
        Assert.Throws<ArgumentNullException>(() => new ReadViewSlot(null!));
    }

    [Fact]
    public async Task ReadersNeverObserveAReleasedView()
    {
        int releasedVersions = 0;
        const int Publications = 2000;
        ReadView CreateView(ulong number, ulong ceiling)
        {
            LsmVersion version = Version(number, () => Interlocked.Increment(ref releasedVersions));
            var view = new ReadView(Segment(number), [], version, ceiling);
            version.Release();
            return view;
        }

        var slot = new ReadViewSlot(CreateView(1, 0));
        using var stop = new CancellationTokenSource();
        var readers = new Task[4];
        for (int index = 0; index < readers.Length; index++)
        {
            readers[index] = Task.Run(() =>
            {
                ulong lastCeiling = 0;
                while (!stop.IsCancellationRequested)
                {
                    ReadView view = slot.Acquire();
                    Assert.True(view.ReferenceCount > 0);
                    Assert.True(view.Version.ReferenceCount > 0);
                    Assert.True(view.Ceiling >= lastCeiling);
                    lastCeiling = view.Ceiling;
                    view.Release();
                }
            }, TestContext.Current.CancellationToken);
        }

        var gate = new Lock();
        for (ulong number = 2; number <= Publications; number++)
        {
            lock (gate)
            {
                slot.Publish(CreateView(number, slot.Current.Ceiling + 1));
            }
        }

        await stop.CancelAsync();
        await Task.WhenAll(readers).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Assert.Equal(Publications - 1, Volatile.Read(ref releasedVersions));
        slot.Dispose();
        Assert.Equal(Publications, Volatile.Read(ref releasedVersions));
    }

    private static SkipListMemTable Table() => new(InternalKeyComparer.Bytewise, 1);

    private static MemTableSegment Segment(ulong walNumber) => new(Table(), walNumber);

    private static LsmVersion Version(ulong id, Action? onReleased = null)
    {
        var levels = new IReadOnlyList<FileMetadata>[LsmVersion.LevelCount];
        for (int level = 0; level < levels.Length; level++)
        {
            levels[level] = [];
        }

        return new LsmVersion(id, InternalKeyComparer.Bytewise, levels, new byte[]?[LsmVersion.LevelCount],
            onReleased is null ? null : _ => onReleased());
    }
}
