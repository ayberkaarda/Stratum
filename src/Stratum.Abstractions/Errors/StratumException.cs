namespace Stratum;

/// <summary>
/// Base type of all storage errors raised by the engine. Argument errors use the standard argument exceptions instead.
/// </summary>
public class StratumException : Exception
{
    private readonly StratumErrorCode _code;

    /// <summary>
    /// Initializes a new instance with a code other than <see cref="StratumErrorCode.Locked"/> and
    /// <see cref="StratumErrorCode.Corruption"/>, which have dedicated exception types.
    /// </summary>
    /// <param name="code">The stable error code.</param>
    /// <param name="message">A description that contains no key or value content.</param>
    /// <param name="innerException">The underlying cause, if any.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="code"/> is undefined,
    /// <see cref="StratumErrorCode.Locked"/> or <see cref="StratumErrorCode.Corruption"/>.</exception>
    public StratumException(StratumErrorCode code, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        if (!Enum.IsDefined(code) || code is StratumErrorCode.Locked or StratumErrorCode.Corruption)
        {
            throw new ArgumentOutOfRangeException(
                nameof(code),
                code,
                "Locked and Corruption errors use DatabaseLockedException and StratumCorruptionException.");
        }

        _code = code;
    }

    /// <summary>
    /// Initializes a new instance for a specialized exception type, which supplies its code by overriding <see cref="Code"/>.
    /// </summary>
    /// <param name="message">A description that contains no key or value content.</param>
    /// <param name="innerException">The underlying cause, if any.</param>
    private protected StratumException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Gets the stable error code.</summary>
    public virtual StratumErrorCode Code => _code;
}
