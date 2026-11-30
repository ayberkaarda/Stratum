using System.Text;
using Stratum.Engine.Primitives;
using Stratum.Engine.Version;

namespace Stratum.Engine.Tests.Version;

/// <summary>Builds internal keys and file metadata for version-layer tests.</summary>
internal static class VersionTestKeys
{
    public static byte[] Key(string userKey, ulong sequence = 1, EntryType type = EntryType.Put)
    {
        byte[] user = Encoding.UTF8.GetBytes(userKey);
        byte[] key = new byte[user.Length + InternalKey.TrailerSize];
        InternalKey.Encode(key, user, sequence, type);
        return key;
    }

    public static FileMetadata File(ulong number, string smallest, string largest, long size = 100,
        ulong smallestSequence = 1, ulong largestSequence = 2) =>
        new(number, size, Key(smallest, largestSequence), Key(largest, smallestSequence), smallestSequence, largestSequence);
}
