namespace Stratum.Engine.Write;

/// <summary>The pressure readings that decide write admission.</summary>
/// <param name="L0FileCount">The installed level-0 file count.</param>
/// <param name="ImmutableMemTableCount">The number of immutable MemTables awaiting flush.</param>
/// <param name="Failure">The database's first background failure, if any.</param>
internal readonly record struct StallInputs(int L0FileCount, int ImmutableMemTableCount, Exception? Failure);

/// <summary>What the writer loop does with the next user request.</summary>
internal enum StallAction
{
    /// <summary>Dequeue and apply the request now.</summary>
    Proceed,

    /// <summary>Wait the returned delay once, then apply the request.</summary>
    Delay,

    /// <summary>Block until background work changes the inputs, then evaluate again.</summary>
    Wait,

    /// <summary>The database has failed; fail the request.</summary>
    Fail,
}
