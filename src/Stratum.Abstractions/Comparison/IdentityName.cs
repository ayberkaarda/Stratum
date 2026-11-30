using System.Text;

namespace Stratum;

/// <summary>
/// Validation of persisted comparer and prefix-extractor identity names.
/// </summary>
internal static class IdentityName
{
    /// <summary>The largest accepted UTF-8 length of an identity name, in bytes.</summary>
    internal const int MaxBytes = 255;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// Returns whether <paramref name="name"/> is a non-empty, well-formed name of at most 255 UTF-8 bytes.
    /// </summary>
    /// <param name="name">The candidate name.</param>
    /// <returns><see langword="true"/> when the name is valid.</returns>
    internal static bool IsValid(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        try
        {
            return StrictUtf8.GetByteCount(name) <= MaxBytes;
        }
        catch (EncoderFallbackException)
        {
            return false;
        }
    }

    /// <summary>
    /// Throws an <see cref="ArgumentException"/> when <paramref name="name"/> is not a valid identity name.
    /// </summary>
    /// <param name="name">The candidate name.</param>
    /// <param name="paramName">The parameter that carries the name.</param>
    /// <param name="description">A description of the member that supplied the name.</param>
    internal static void Validate(string? name, string paramName, string description)
    {
        if (!IsValid(name))
        {
            throw new ArgumentException(
                $"{description} must be a non-empty, well-formed UTF-8 string of at most {MaxBytes} bytes.",
                paramName);
        }
    }
}
