using Stratum.Engine.IO;
using Stratum.Engine.Wal;

namespace Stratum.Engine.Tests.Wal;

internal sealed class WalFixture : IDisposable
{
    internal WalFixture()
    {
        DirectoryPath = Path.Combine(Path.GetTempPath(), "stratum-wal-" + Guid.NewGuid().ToString("N"));
        PathName = Path.Combine(DirectoryPath, "000001.log");
        FileSystem.CreateDirectory(DirectoryPath);
        File = FileSystem.CreateFile(PathName);
        FileSystem.SyncDirectory(DirectoryPath);
    }

    internal InMemoryFileSystem FileSystem { get; } = new();
    internal string DirectoryPath { get; }
    internal string PathName { get; }
    internal IRandomAccessFile File { get; }

    internal byte[] Bytes()
    {
        byte[] bytes = new byte[(int)File.Length];
        Assert.Equal(bytes.Length, File.Read(bytes, 0));
        return bytes;
    }

    internal static byte[] Encode(params byte[][] records)
    {
        using var fixture = new WalFixture();
        using var writer = new LogWriter(fixture.File);
        foreach (byte[] record in records)
        {
            writer.AddRecord(record);
        }

        return fixture.Bytes();
    }

    internal static void ExpectRecord(LogReader reader, ReadOnlySpan<byte> expected, long offset)
    {
        Assert.Equal(LogReadResult.Record, reader.ReadRecord(out ReadOnlySpan<byte> actual));
        Assert.True(expected.SequenceEqual(actual));
        Assert.Equal(offset, reader.RecordOffset);
    }

    internal static void ExpectEnd(LogReader reader)
    {
        Assert.Equal(LogReadResult.EndOfFile, reader.ReadRecord(out ReadOnlySpan<byte> record));
        Assert.True(record.IsEmpty);
        Assert.Equal(LogReadResult.EndOfFile, reader.ReadRecord(out _));
    }

    public void Dispose() => File.Dispose();
}

/// <summary>Restricts the visible prefix and read size without copying each truncation candidate.</summary>
internal sealed class PrefixFile(byte[] bytes) : IRandomAccessFile
{
    public long Length { get; private set; } = bytes.Length;
    internal int MaxRead { get; init; } = int.MaxValue;
    internal bool ThrowOnRead { get; init; }

    public int Read(Span<byte> destination, long offset)
    {
        if (ThrowOnRead)
        {
            throw new IOException("Read failure.");
        }

        int count = (int)Math.Min(Math.Min(destination.Length, MaxRead), Math.Max(0, Length - offset));
        bytes.AsSpan((int)offset, count).CopyTo(destination);
        return count;
    }

    public void SetLength(long length) => Length = length;
    public void Write(ReadOnlySpan<byte> source, long offset) => source.CopyTo(bytes.AsSpan((int)offset));
    public void FlushToDisk() => Assert.InRange(Length, 0, bytes.Length);
    public void Dispose() => Assert.InRange(Length, 0, bytes.Length);
}
