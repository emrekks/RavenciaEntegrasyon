namespace MarketplaceHub.Application;

public interface IInstantOrderReadRunner
{
    /// <summary>
    /// Runs the read of one order now, for the request that asked for it (ARC-007 F2): the read is a job of the connection, added
    /// already leased to this call, run, and closed with its outcome. The answer is the read's own result. One request is one try;
    /// a worker runs it a second time only when the request does not finish it. The token is the server's (shutdown and the
    /// request budget's hard stop), never the client's connection.
    /// </summary>
    Task<JobExecutionResult> RunAsync(Guid tenantId, Guid connectionId, string jobType, string payloadJson, string correlationId, CancellationToken cancellationToken);
}
