namespace Stratum;

/// <summary>
/// Raised when persisted or compressed bytes fail validation. It identifies the location of the damage, never key or
/// value content.
/// </summary>
public sealed class StratumCorruptionException : StratumException
{
    /// <summary>
    /// Initializes a new instance.
    /// </summary>
    /// <param name="message">A description of the damage that contains no key or value content.</param>
    /// <param name="fileName">The file name relative to the database directory, or <see langword="null"/> when the
    /// damaged bytes are not associated with a file.</param>
    /// <param name="offset">The byte offset of the damage within <paramref name="fileName"/>, or <see langword="null"/>
    /// when unknown.</param>
    /// <param name="innerException">The underlying cause, if any.</param>
    /// <exception cref="ArgumentException"><paramref name="fileName"/> is empty or rooted.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="offset"/> is negative.</exception>
    public StratumCorruptionException(
        string message,
        string? fileName = null,
        long? offset = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        if (fileName is not null && (fileName.Length == 0 || Path.IsPathRooted(fileName)))
        {
            throw new ArgumentException("The file name must be a non-empty relative name.", nameof(fileName));
        }

        if (offset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(offset), offset, "The offset must not be negative.");
        }

        FileName = fileName;
        Offset = offset;
    }

    /// <summary>Gets <see cref="StratumErrorCode.Corruption"/>.</summary>
    public override StratumErrorCode Code => StratumErrorCode.Corruption;

    /// <summary>Gets the damaged file name relative to the database directory, if known.</summary>
    public string? FileName { get; }

    /// <summary>Gets the byte offset of the damage within <see cref="FileName"/>, if known.</summary>
    public long? Offset { get; }
}
