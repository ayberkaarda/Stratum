using System.Runtime.CompilerServices;

namespace Stratum.Engine.Primitives;

/// <summary>
/// Release/acquire access to the link slots and slab directories of the single-writer skip list (ADR 0002).
/// </summary>
/// <remarks>
/// <para>
/// A link slot is an <see cref="int"/> element of an append-only managed slab that holds a node ID, where
/// <see cref="Null"/> means no successor. The single writer fully initializes a node and every slot it publishes
/// before storing its ID with <see cref="Store"/>; readers load IDs with <see cref="Load"/> and therefore observe the
/// initialized node. Readers never store.
/// </para>
/// <para>
/// A directory is an immutable array of slabs. The writer fills a grown copy and publishes it with
/// <see cref="PublishDirectory{T}"/> before publishing any ID that resolves through it; readers resolve slabs through
/// <see cref="LoadDirectory{T}"/>.
/// </para>
/// <para>
/// Volatile access applies to the shared slot itself, never to a decoded local copy.
/// </para>
/// </remarks>
internal static class VolatileLinks
{
    /// <summary>The node ID that marks an absent link.</summary>
    public const int Null = 0;

    /// <summary>Loads a link slot with acquire semantics.</summary>
    /// <param name="links">The slab that holds the slot.</param>
    /// <param name="index">The slot index.</param>
    /// <returns>The stored node ID.</returns>
    /// <exception cref="NullReferenceException"><paramref name="links"/> is <see langword="null"/>.</exception>
    /// <exception cref="IndexOutOfRangeException"><paramref name="index"/> lies outside the slab.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Load(int[] links, int index) => Volatile.Read(ref links[index]);

    /// <summary>Stores a link slot with release semantics; only the single writer calls it.</summary>
    /// <param name="links">The slab that holds the slot.</param>
    /// <param name="index">The slot index.</param>
    /// <param name="nodeId">The node ID to publish; every write that initializes the node must precede this
    /// call.</param>
    /// <exception cref="NullReferenceException"><paramref name="links"/> is <see langword="null"/>.</exception>
    /// <exception cref="IndexOutOfRangeException"><paramref name="index"/> lies outside the slab.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Store(int[] links, int index, int nodeId) => Volatile.Write(ref links[index], nodeId);

    /// <summary>Loads a published directory with acquire semantics.</summary>
    /// <typeparam name="T">The slab element type.</typeparam>
    /// <param name="location">The field that holds the current directory.</param>
    /// <returns>The current directory.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T[] LoadDirectory<T>(ref T[] location) => Volatile.Read(ref location);

    /// <summary>Publishes a directory with release semantics; only the single writer calls it.</summary>
    /// <typeparam name="T">The slab element type.</typeparam>
    /// <param name="location">The field that holds the current directory.</param>
    /// <param name="directory">The new directory; it must be fully initialized and is never mutated in a slot that a
    /// published ID already resolves through.</param>
    /// <exception cref="ArgumentNullException"><paramref name="directory"/> is <see langword="null"/>.</exception>
    public static void PublishDirectory<T>(ref T[] location, T[] directory)
    {
        ArgumentNullException.ThrowIfNull(directory);
        Volatile.Write(ref location, directory);
    }
}
