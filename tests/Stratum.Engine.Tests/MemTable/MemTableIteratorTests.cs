using Stratum.Engine.MemTable;
using Stratum.Engine.Primitives.Comparers;

namespace Stratum.Engine.Tests.MemTable;

public sealed class MemTableIteratorTests
{
    [Fact]
    public void Accessors_throw_when_the_cursor_is_invalid()
    {
        var table = new SkipListMemTable(InternalKeyComparer.Bytewise, 1);
        table.Add(1, EntryType.Put, "a"u8, "1"u8);
        MemTableIterator cursor = table.CreateIterator();

        Assert.False(cursor.IsValid);
        Assert.Throws<InvalidOperationException>(() => cursor.UserKey.Length);
        Assert.Throws<InvalidOperationException>(() => cursor.Value.Length);
        Assert.Throws<InvalidOperationException>(() => cursor.Trailer);
    }

    [Fact]
    public void Prev_from_the_first_entry_and_Next_from_the_last_become_invalid()
    {
        var table = new SkipListMemTable(InternalKeyComparer.Bytewise, 2);
        table.Add(1, EntryType.Put, "a"u8, "1"u8);
        table.Add(2, EntryType.Put, "b"u8, "2"u8);
        MemTableIterator cursor = table.CreateIterator();

        cursor.SeekToFirst();
        Assert.Equal("a"u8, cursor.UserKey);
        cursor.Prev();
        Assert.False(cursor.IsValid);

        cursor.SeekToLast();
        Assert.Equal("b"u8, cursor.UserKey);
        Assert.Equal("2"u8, cursor.Value);
        cursor.Next();
        Assert.False(cursor.IsValid);
    }

    [Fact]
    public void Cursor_sees_entries_linked_during_its_use()
    {
        var table = new SkipListMemTable(InternalKeyComparer.Bytewise, 3);
        table.Add(1, EntryType.Put, "a"u8, "1"u8);
        table.Add(2, EntryType.Put, "c"u8, "3"u8);
        MemTableIterator cursor = table.CreateIterator();
        cursor.SeekToFirst();

        table.Add(3, EntryType.Put, "b"u8, "2"u8);
        cursor.Next();

        Assert.Equal("b"u8, cursor.UserKey);
        Assert.Equal(3UL << 8 | 1, cursor.Trailer);
    }
}
