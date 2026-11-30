namespace Stratum;

/// <summary>
/// Raised when a database directory is already held by another open database, in this or another process.
/// </summary>
public sealed class DatabaseLockedException : StratumException
{
    /// <summary>
    /// Initializes a new instance.
    /// </summary>
    /// <param name="message">A description of the lock conflict.</param>
    /// <param name="innerException">The underlying operating-system error, if any.</param>
    public DatabaseLockedException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }

    /// <summary>Gets <see cref="StratumErrorCode.Locked"/>.</summary>
    public override StratumErrorCode Code => StratumErrorCode.Locked;
}
