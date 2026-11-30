namespace Stratum.Studio.Services.Sessions;

internal sealed class DatabaseOperationException(string message, Exception innerException) : InvalidOperationException(message, innerException);
