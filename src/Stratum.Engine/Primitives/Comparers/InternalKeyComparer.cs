namespace Stratum.Engine.Primitives.Comparers;

/// <summary>
/// Orders encoded internal keys: user key ascending under the database comparer, then trailer descending, so that for
/// one user key newer sequences come first and, at equal sequence, the higher type comes first (FORMAT.md 2).
/// </summary>
/// <remarks>Instances are immutable and thread-safe when the wrapped user comparer is.</remarks>
internal sealed class InternalKeyComparer
{
    /// <summary>Initializes a new instance.</summary>
    /// <param name="userComparer">The database comparer that orders user keys.</param>
    /// <exception cref="ArgumentNullException"><paramref name="userComparer"/> is <see langword="null"/>.</exception>
    public InternalKeyComparer(IKeyComparer userComparer)
    {
        ArgumentNullException.ThrowIfNull(userComparer);
        UserComparer = userComparer;
    }

    /// <summary>Gets the internal key order over the default bytewise comparer.</summary>
    public static InternalKeyComparer Bytewise { get; } = new(BytewiseKeyComparer.Instance);

    /// <summary>Gets the database comparer that orders user keys.</summary>
    public IKeyComparer UserComparer { get; }

    /// <summary>Compares two encoded internal keys.</summary>
    /// <param name="left">The first internal key; at least <see cref="InternalKey.TrailerSize"/> bytes.</param>
    /// <param name="right">The second internal key; at least <see cref="InternalKey.TrailerSize"/> bytes.</param>
    /// <returns>A negative value when <paramref name="left"/> orders first, zero when both keys are equal, and a
    /// positive value when <paramref name="right"/> orders first.</returns>
    /// <exception cref="ArgumentOutOfRangeException">A key is shorter than the trailer.</exception>
    public int Compare(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right) =>
        Compare(
            InternalKey.ExtractUserKey(left),
            InternalKey.ExtractTrailer(left),
            InternalKey.ExtractUserKey(right),
            InternalKey.ExtractTrailer(right));

    /// <summary>Compares two internal keys given as separate user keys and trailers.</summary>
    /// <param name="leftUserKey">The first user key.</param>
    /// <param name="leftTrailer">The first trailer.</param>
    /// <param name="rightUserKey">The second user key.</param>
    /// <param name="rightTrailer">The second trailer.</param>
    /// <returns>A negative value when the first key orders first, zero when both keys are equal, and a positive value
    /// when the second key orders first.</returns>
    public int Compare(
        ReadOnlySpan<byte> leftUserKey,
        ulong leftTrailer,
        ReadOnlySpan<byte> rightUserKey,
        ulong rightTrailer)
    {
        int result = UserComparer.Compare(leftUserKey, rightUserKey);
        return result != 0 ? result : InternalKey.CompareTrailers(leftTrailer, rightTrailer);
    }

    /// <summary>Compares the user keys of two encoded internal keys, ignoring their trailers.</summary>
    /// <param name="left">The first internal key.</param>
    /// <param name="right">The second internal key.</param>
    /// <returns>The user comparer result.</returns>
    /// <exception cref="ArgumentOutOfRangeException">A key is shorter than the trailer.</exception>
    public int CompareUserKeys(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right) =>
        UserComparer.Compare(InternalKey.ExtractUserKey(left), InternalKey.ExtractUserKey(right));
}
