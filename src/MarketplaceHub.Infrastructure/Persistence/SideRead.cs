using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

// A small reading or write that stands beside a request or a job (which allowance it has, whose address it came to, who waits with it) and
// must never stop it: it has two seconds (or the time its caller names), and a database that is away or slow is told to the log instead of thrown.
internal static class SideRead
{
    private static readonly TimeSpan Longest = TimeSpan.FromSeconds(2);

    // Read false: the caller goes on with what it knew. Only the caller's own cancellation is thrown.
    internal static async Task<(bool Read, T? Value)> TryAsync<T>(string what, Func<CancellationToken, Task<T>> read, ILogger? logger, CancellationToken cancellationToken, bool onCallersContext = false,
        TimeSpan? longest = null)
    {
        using var time = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        time.CancelAfter(longest ?? Longest);
        // A server that takes the connection and says nothing is not left by the token alone (Npgsql waits out its own time): the read is left behind,
        // so it opens its own scope. One that uses the caller's context is waited for to its end, as that context can do one thing at a time.
        try { return (true, onCallersContext ? await read(time.Token) : await read(time.Token).WaitAsync(time.Token)); }
        catch (Exception exception) when (DatabaseFaults.IsStoreFault(exception) || exception is TimeoutException || exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger?.LogWarning(exception, "{What} could not be read or written; what is known stays", what);
            return (false, default);
        }
    }
}
