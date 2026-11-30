namespace Stratum.Engine.Write;

/// <summary>The published visible sequence of a database: the last sequence of the last fully applied group.</summary>
/// <remarks>The writer loop publishes with release semantics only after every entry of a group is linked; readers load
/// it with acquire semantics before they search, so a reader never observes part of a group.</remarks>
internal sealed class SequenceCeiling(ulong initial)
{
    private ulong _value = initial;

    /// <summary>Gets the published sequence.</summary>
    public ulong Value => Volatile.Read(ref _value);

    /// <summary>Publishes a new sequence; only the writer loop calls it.</summary>
    /// <param name="sequence">The last sequence of the group just applied.</param>
    public void Publish(ulong sequence) => Volatile.Write(ref _value, sequence);
}
