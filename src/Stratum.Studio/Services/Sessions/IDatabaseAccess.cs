namespace Stratum.Studio.Services.Sessions;

internal interface IDatabaseAccess
{
    long SessionId { get; }
    bool IsReadOnly { get; }
    Task<T> RunAsync<T>(Func<StratumDb, CancellationToken, T> work, CancellationToken cancellationToken = default);
    Task<T> RunAsync<T>(Func<StratumDb, CancellationToken, ValueTask<T>> work, CancellationToken cancellationToken = default);
    void Register(IAsyncDisposable resource);
    void Unregister(IAsyncDisposable resource);
}

internal sealed class SessionClosedException : InvalidOperationException
{
    public SessionClosedException() : base("The database session is closed or has changed.") { }
}
