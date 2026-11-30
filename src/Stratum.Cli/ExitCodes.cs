namespace Stratum.Cli;

/// <summary>The process exit codes of the command line tool (ARCHITECTURE 16).</summary>
internal static class ExitCodes
{
    /// <summary>The command completed.</summary>
    public const int Success = 0;

    /// <summary>A storage operation failed or verification found the database invalid.</summary>
    public const int Failure = 1;

    /// <summary>The command line could not be parsed or an argument value is invalid.</summary>
    public const int InvalidArguments = 2;

    /// <summary>The database directory is locked by another session.</summary>
    public const int Locked = 3;

    /// <summary>The command was canceled (Ctrl+C).</summary>
    public const int Canceled = 130;
}
