using Stratum.Engine.IO;
using Stratum.Engine.Primitives;
using Stratum.Engine.Wal;

namespace Stratum.Engine.Version;

/// <summary>Scans every possible fragment start after damage, including within the damaged block.</summary>
internal static class ManifestTail
{
    internal static bool ExceedsRecordLimit(IRandomAccessFile file, long offset, long limit)
    {
        byte[] fragment = new byte[LogFormat.BlockSize];
        long total = 0;
        bool first = true;
        while (offset < file.Length)
        {
            int remaining = LogFormat.BlockSize - (int)(offset % LogFormat.BlockSize);
            if (remaining < LogFormat.HeaderSize) { offset += remaining; continue; }
            int count = 0;
            while (count < remaining)
            {
                int read = file.Read(fragment.AsSpan(count, remaining - count), offset + count);
                if (read == 0) { break; }
                count += read;
            }
            if (count < LogFormat.HeaderSize) { return false; }
            int size = FixedWidth.ReadUInt16(fragment.AsSpan(4));
            byte type = fragment[6];
            if ((first ? type is not (1 or 2) : type is not (3 or 4))
                || size + LogFormat.HeaderSize > count
                || FixedWidth.ReadUInt32(fragment) != Checksum.Compute(type, fragment.AsSpan(LogFormat.HeaderSize, size)))
            { return false; }
            total += size;
            if (total > limit) { return true; }
            if (type is 1 or 4) { return false; }
            first = false;
            offset += LogFormat.HeaderSize + size;
        }
        return false;
    }

    public static bool HasCompleteRecordAfter(IRandomAccessFile file, long defect)
    {
        byte[] block = new byte[LogFormat.BlockSize];
        long length = file.Length;
        bool partial = false;
        long assembled = 0;
        for (long blockOffset = defect / LogFormat.BlockSize * LogFormat.BlockSize; blockOffset < length; blockOffset += block.Length)
        {
            int count = 0;
            while (count < block.Length)
            {
                int read = file.Read(block.AsSpan(count), blockOffset + count);
                if (read == 0) { break; }
                count += read;
            }
            int start = (int)Math.Max(0, defect + 1 - blockOffset);
            for (int position = start; position + LogFormat.HeaderSize <= count; position++)
            {
                ReadOnlySpan<byte> header = block.AsSpan(position, LogFormat.HeaderSize);
                int size = FixedWidth.ReadUInt16(header[4..]);
                byte type = header[6];
                if (type is < 1 or > 4 || position + LogFormat.HeaderSize + size > count
                    || FixedWidth.ReadUInt32(header) != Checksum.Compute(type, block.AsSpan(position + LogFormat.HeaderSize, size)))
                { partial = false; continue; }
                if (type == 1 && size > 0) { return true; }
                if (type == 2) { partial = true; assembled = size; }
                else if (partial)
                {
                    assembled += size;
                    if (assembled > 1024L * 1024 * 1024) { partial = false; }
                    else if (type == 4 && assembled > 0) { return true; }
                }
                position += LogFormat.HeaderSize + size - 1;
            }
        }
        return false;
    }
}
