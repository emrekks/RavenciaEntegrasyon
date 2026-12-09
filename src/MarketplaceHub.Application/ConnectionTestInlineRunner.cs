namespace MarketplaceHub.Application;

public interface IConnectionTestInlineRunner
{
    /// <summary>
    /// Runs a connection test now, for the request that asked for it (ARC-007): the test is queued as a job of the
    /// connection, leased for this call (the worker cannot take it a second time), run, and closed with its outcome.
    /// The answer is the test's own result. A test of the connection that already runs is answered as busy and asks the
    /// marketplace nothing; one request is one try, nothing runs it again behind the caller's back. The token is the
    /// server's (shutdown and the request budget's hard stop), never the client's connection.
    /// </summary>
    Task<JobExecutionResult> RunAsync(Guid tenantId, Guid connectionId, string jobType, bool marketplace, string correlationId, CancellationToken cancellationToken);
}
