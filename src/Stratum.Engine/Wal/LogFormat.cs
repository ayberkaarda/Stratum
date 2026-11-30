namespace Stratum.Engine.Wal;

internal enum LogFragmentType : byte
{
    Reserved = 0,
    Full = 1,
    First = 2,
    Middle = 3,
    Last = 4,
}

internal static class LogFormat
{
    public const int WalRecordLimit = 64 * 1024 * 1024;
    public const int BlockSize = 32768;
    public const int HeaderSize = 7;
    public const int MaxFragmentPayload = BlockSize - HeaderSize;
}
