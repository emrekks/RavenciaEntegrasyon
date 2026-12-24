using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Kuyruk Faz 1B: a brand list read refused for shrinking (REFERENCE_LIST_SHRANK), the owner's one-time approval for the
// next read ("Küçülmeyi Onayla") and its revocation ("Onayı Geri Al", 18 Dec 2026). Moved out of ReferenceDataService,
// which answers these routes through it after checking that the connection is visible. The category, field and value lists (28-2,
// 24 Dec 2026) wait for the same approval: a connection may have several, so each is named by its issue.
internal sealed class ReferenceListShrinkApprovals(AppDbContext db, TimeProvider timeProvider)
{
    private const string Brands = ReferenceListShrink.Brands;
    private const int ListLimit = 50;

    public async Task<ServiceResult<BrandListShrinkView?>> BrandListShrinkAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        var issue = await OpenBrandListShrinkIssueAsync(tenantId, connectionId, tracked: false, cancellationToken);
        return ServiceResult<BrandListShrinkView?>.Ok(issue is null ? null : await ShrinkViewAsync(tenantId, connectionId, issue, cancellationToken));
    }

    public async Task<ServiceResult<BrandListShrinkView>> ApproveBrandListShrinkAsync(Guid tenantId, Guid? actorUserId, Guid connectionId, string correlationId, CancellationToken cancellationToken)
    {
        var issue = await OpenBrandListShrinkIssueAsync(tenantId, connectionId, tracked: true, cancellationToken);
        if (issue is null) return ServiceResult<BrandListShrinkView>.Fail("BRAND_LIST_SHRINK_NOT_FOUND", "Bu mağazanın onay bekleyen bir marka listesi küçülmesi yok.", 404);
        await ApproveAsync(tenantId, actorUserId, connectionId, issue, "Marka listesi", correlationId, cancellationToken);
        return ServiceResult<BrandListShrinkView>.Ok(await ShrinkViewAsync(tenantId, connectionId, issue, cancellationToken));
    }

    // The refused shrinks of the connection's other lists, newest first.
    public async Task<ServiceResult<IReadOnlyList<ReferenceListShrinkView>>> ListAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken) =>
        ServiceResult<IReadOnlyList<ReferenceListShrinkView>>.Ok((await OtherLists(tenantId, connectionId, db.OperationalIssues.AsNoTracking())
            .OrderByDescending(x => x.LastSeenAt).ThenBy(x => x.Id).Take(ListLimit).ToListAsync(cancellationToken)).Select(issue => View(connectionId, issue)).ToList());

    public async Task<ServiceResult<ReferenceListShrinkView>> ApproveListAsync(Guid tenantId, Guid? actorUserId, Guid connectionId, Guid issueId, string correlationId, CancellationToken cancellationToken)
    {
        if (await OtherLists(tenantId, connectionId, db.OperationalIssues).SingleOrDefaultAsync(x => x.Id == issueId, cancellationToken) is not { } issue) return ListNotFound;
        await ApproveAsync(tenantId, actorUserId, connectionId, issue, "Pazaryeri listesi", correlationId, cancellationToken);
        return ServiceResult<ReferenceListShrinkView>.Ok(View(connectionId, issue));
    }

    public async Task<ServiceResult<ReferenceListShrinkView>> RevokeListAsync(Guid tenantId, Guid? actorUserId, Guid connectionId, Guid issueId, string correlationId, CancellationToken cancellationToken)
    {
        if (await OtherLists(tenantId, connectionId, db.OperationalIssues).SingleOrDefaultAsync(x => x.Id == issueId, cancellationToken) is not { } issue) return ListNotFound;
        await RevokeAsync(tenantId, actorUserId, connectionId, issue, "Pazaryeri listesi", correlationId, cancellationToken);
        return ServiceResult<ReferenceListShrinkView>.Ok(View(connectionId, issue));
    }

    private static ServiceResult<ReferenceListShrinkView> ListNotFound =>
        ServiceResult<ReferenceListShrinkView>.Fail("REFERENCE_LIST_SHRINK_NOT_FOUND", "Bu mağazanın onay bekleyen böyle bir liste küçülmesi yok.", 404);

    private static IQueryable<OperationalIssue> OtherLists(Guid tenantId, Guid connectionId, IQueryable<OperationalIssue> issues)
    {
        var (prefix, brands) = (ReferenceListShrink.IssuePrefix(connectionId), ReferenceListShrink.IssueKey(connectionId));
        return issues.Where(x => x.TenantId == tenantId && x.DedupeKey.StartsWith(prefix) && x.DedupeKey != brands && x.Status != IssueStatus.Resolved);
    }

    private static ReferenceListShrinkView View(Guid connectionId, OperationalIssue issue)
    {
        var approvedAt = issue.Status == IssueStatus.Acknowledged ? issue.LastSeenAt : (DateTimeOffset?)null;
        return new(issue.Id, issue.DedupeKey[ReferenceListShrink.IssuePrefix(connectionId).Length..].Split(':', 2)[0], issue.LastSeenAt, issue.Summary, approvedAt, approvedAt + ReferenceListShrink.ApprovalLifetime);
    }

    private async Task ApproveAsync(Guid tenantId, Guid? actorUserId, Guid connectionId, OperationalIssue issue, string list, string correlationId, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        // The approval is the acknowledged issue; its LastSeenAt is the approval time (ReferenceListShrink.IsLiveApproval).
        issue.Status = IssueStatus.Acknowledged;
        issue.LastSeenAt = now;
        var reason = $"{list} küçülmesi onaylandı; sonraki okuma bir kez uygular. {issue.Summary}";
        db.AuditLogs.Add(new AuditLog
        {
            TenantId = tenantId,
            ActorUserId = actorUserId,
            Action = "REFERENCE_LIST_SHRINK_APPROVED",
            TargetType = "PlatformConnection",
            TargetId = connectionId.ToString(),
            Reason = reason.Length <= 512 ? reason : reason[..512],
            CorrelationId = correlationId,
            CreatedAt = now
        });
        await db.SaveChangesAsync(cancellationToken);
    }

    // "Onayı Geri Al" (18 Dec 2026): the approval taken back before a read used it. The issue goes back to Open, so
    // ReferenceListShrink.IsLiveApproval is false and the next short read is refused again. Idempotent: an issue
    // with no approval on it answers its view unchanged and writes no audit; with no shrink issue at all there is nothing
    // to take back or show (404, the approval's own code).
    public async Task<ServiceResult<BrandListShrinkView>> RevokeBrandListShrinkApprovalAsync(Guid tenantId, Guid? actorUserId, Guid connectionId, string correlationId, CancellationToken cancellationToken)
    {
        var issue = await OpenBrandListShrinkIssueAsync(tenantId, connectionId, tracked: true, cancellationToken);
        if (issue is null) return ServiceResult<BrandListShrinkView>.Fail("BRAND_LIST_SHRINK_NOT_FOUND", "Bu mağazanın onay bekleyen bir marka listesi küçülmesi yok.", 404);
        await RevokeAsync(tenantId, actorUserId, connectionId, issue, "Marka listesi", correlationId, cancellationToken);
        return ServiceResult<BrandListShrinkView>.Ok(await ShrinkViewAsync(tenantId, connectionId, issue, cancellationToken));
    }

    private async Task RevokeAsync(Guid tenantId, Guid? actorUserId, Guid connectionId, OperationalIssue issue, string list, string correlationId, CancellationToken cancellationToken)
    {
        if (issue.Status == IssueStatus.Acknowledged)
        {
            var now = timeProvider.GetUtcNow();
            issue.Status = IssueStatus.Open;
            var reason = $"{list} küçülmesi onayı geri alındı; sonraki kısa okuma yine uygulanmaz. {issue.Summary}";
            db.AuditLogs.Add(new AuditLog
            {
                TenantId = tenantId,
                ActorUserId = actorUserId,
                Action = "REFERENCE_LIST_SHRINK_APPROVAL_REVOKED",
                TargetType = "PlatformConnection",
                TargetId = connectionId.ToString(),
                Reason = reason.Length <= 512 ? reason : reason[..512],
                CorrelationId = correlationId,
                CreatedAt = now
            });
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    private Task<OperationalIssue?> OpenBrandListShrinkIssueAsync(Guid tenantId, Guid connectionId, bool tracked, CancellationToken cancellationToken)
    {
        var key = ReferenceListShrink.IssueKey(connectionId);
        var query = tracked ? db.OperationalIssues : db.OperationalIssues.AsNoTracking();
        return query.Where(x => x.TenantId == tenantId && x.DedupeKey == key && x.Status != IssueStatus.Resolved).OrderByDescending(x => x.LastSeenAt).FirstOrDefaultAsync(cancellationToken);
    }

    private async Task<BrandListShrinkView> ShrinkViewAsync(Guid tenantId, Guid connectionId, OperationalIssue issue, CancellationToken cancellationToken)
    {
        var currentCount = await db.ReferenceSnapshots.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == Brands && x.ScopeExternalId == "" && x.IsCurrent)
            .OrderByDescending(x => x.FetchedAt).Select(x => x.ItemCount).FirstOrDefaultAsync(cancellationToken);
        var approvedAt = issue.Status == IssueStatus.Acknowledged ? issue.LastSeenAt : (DateTimeOffset?)null;
        return new(connectionId, currentCount, issue.LastSeenAt, issue.Summary, approvedAt, approvedAt + ReferenceListShrink.ApprovalLifetime);
    }
}
