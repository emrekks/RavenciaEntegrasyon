namespace MarketplaceHub.Application;

// Sorun yaşam döngüsü (plan 2 Dec 2026, stage 3): one problem record per connection, kind and subject
// (ops.operational_issues with Kind set). Open: not resolved; a "Görüldü" mark only takes it off the counters. History:
// resolved within the retention (30 days), with how it closed (AUTO, USER, STALE).
public sealed record OperationalIssueView(
    Guid Id,
    Guid? ConnectionId,
    string Kind,
    string? Subject,
    string Code,
    string Summary,
    string Status,
    DateTimeOffset FirstSeenAt,
    DateTimeOffset LastSeenAt,
    int OccurrenceCount,
    DateTimeOffset? ReopenedAt,
    DateTimeOffset? ResolvedAt,
    string? ResolutionKind,
    DateTimeOffset? AcknowledgedAt,
    string? AcknowledgedByName,
    Guid? LastJobId,
    // "Çözüldü İşaretle" is offered: a kind that cannot close by itself, never an invoice (owner, 2 Dec 2026).
    bool CanResolve);

public sealed record OperationalIssuesView(IReadOnlyList<OperationalIssueView> Items, int Page, int PageSize, int TotalCount);

public interface IOperationalIssueService
{
    // A connection's problem records, state "open" (default) or "history", newest first. CONNECTION_NOT_FOUND (404) for
    // another tenant's or a deleted connection.
    Task<ServiceResult<OperationalIssuesView>> ListAsync(Guid tenantId, Guid connectionId, string? state, int page, int pageSize, CancellationToken cancellationToken);
    // "Görüldü" (clear: "Geri Al"). On a job kind it marks (unmarks) the issue's open failed jobs in İşlem Takibi too, so the
    // job and the issue say the same. Never closes or reopens the issue.
    Task<ServiceResult<OperationalIssueView>> AcknowledgeAsync(Guid tenantId, Guid issueId, bool clear, Guid actorUserId, string correlationId, CancellationToken cancellationToken);
    // "Çözüldü İşaretle": only where CanResolve; ISSUE_NOT_RESOLVABLE (409) otherwise. A review job kind marks its jobs seen.
    Task<ServiceResult<OperationalIssueView>> ResolveAsync(Guid tenantId, Guid issueId, Guid actorUserId, string correlationId, CancellationToken cancellationToken);
}
