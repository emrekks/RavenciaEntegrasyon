using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Kuyruk Faz 1B: a brand list read refused for shrinking (REFERENCE_LIST_SHRANK), the owner's one-time approval for the
// next read ("Küçülmeyi Onayla") and its revocation ("Onayı Geri Al", 18 Dec 2026). Moved out of ReferenceDataService,
// which answers these routes through it after checking that the connection is visible.
internal sealed class BrandListShrinkApprovals(AppDbContext db, TimeProvider timeProvider)
{
    private const string Brands = "BRANDS";

    public async Task<ServiceResult<BrandListShrinkView?>> BrandListShrinkAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        var issue = await OpenBrandListShrinkIssueAsync(tenantId, connectionId, tracked: false, cancellationToken);
        return ServiceResult<BrandListShrinkView?>.Ok(issue is null ? null : await ShrinkViewAsync(tenantId, connectionId, issue, cancellationToken));
    }

    public async Task<ServiceResult<BrandListShrinkView>> ApproveBrandListShrinkAsync(Guid tenantId, Guid? actorUserId, Guid connectionId, string correlationId, CancellationToken cancellationToken)
    {
        var issue = await OpenBrandListShrinkIssueAsync(tenantId, connectionId, tracked: true, cancellationToken);
        if (issue is null) return ServiceResult<BrandListShrinkView>.Fail("BRAND_LIST_SHRINK_NOT_FOUND", "Bu mağazanın onay bekleyen bir marka listesi küçülmesi yok.", 404);
        var now = timeProvider.GetUtcNow();
        // The approval is the acknowledged issue; its LastSeenAt is the approval time (ReferenceSyncService.IsLiveShrinkApproval).
        issue.Status = IssueStatus.Acknowledged;
        issue.LastSeenAt = now;
        var reason = $"Marka listesi küçülmesi onaylandı; sonraki okuma bir kez uygular. {issue.Summary}";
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
        return ServiceResult<BrandListShrinkView>.Ok(await ShrinkViewAsync(tenantId, connectionId, issue, cancellationToken));
    }

    // "Onayı Geri Al" (18 Dec 2026): the approval taken back before a read used it. The issue goes back to Open, so
    // ReferenceSyncService.IsLiveShrinkApproval is false and the next short read is refused again. Idempotent: an issue
    // with no approval on it answers its view unchanged and writes no audit; with no shrink issue at all there is nothing
    // to take back or show (404, the approval's own code).
    public async Task<ServiceResult<BrandListShrinkView>> RevokeBrandListShrinkApprovalAsync(Guid tenantId, Guid? actorUserId, Guid connectionId, string correlationId, CancellationToken cancellationToken)
    {
        var issue = await OpenBrandListShrinkIssueAsync(tenantId, connectionId, tracked: true, cancellationToken);
        if (issue is null) return ServiceResult<BrandListShrinkView>.Fail("BRAND_LIST_SHRINK_NOT_FOUND", "Bu mağazanın onay bekleyen bir marka listesi küçülmesi yok.", 404);
        if (issue.Status == IssueStatus.Acknowledged)
        {
            var now = timeProvider.GetUtcNow();
            issue.Status = IssueStatus.Open;
            var reason = $"Marka listesi küçülmesi onayı geri alındı; sonraki kısa okuma yine uygulanmaz. {issue.Summary}";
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
        return ServiceResult<BrandListShrinkView>.Ok(await ShrinkViewAsync(tenantId, connectionId, issue, cancellationToken));
    }

    private Task<OperationalIssue?> OpenBrandListShrinkIssueAsync(Guid tenantId, Guid connectionId, bool tracked, CancellationToken cancellationToken)
    {
        var key = ReferenceSyncService.BrandListShrankIssueKey(connectionId);
        var query = tracked ? db.OperationalIssues : db.OperationalIssues.AsNoTracking();
        return query.Where(x => x.TenantId == tenantId && x.DedupeKey == key && x.Status != IssueStatus.Resolved).OrderByDescending(x => x.LastSeenAt).FirstOrDefaultAsync(cancellationToken);
    }

    private async Task<BrandListShrinkView> ShrinkViewAsync(Guid tenantId, Guid connectionId, OperationalIssue issue, CancellationToken cancellationToken)
    {
        var currentCount = await db.ReferenceSnapshots.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == Brands && x.ScopeExternalId == "" && x.IsCurrent)
            .OrderByDescending(x => x.FetchedAt).Select(x => x.ItemCount).FirstOrDefaultAsync(cancellationToken);
        var approvedAt = issue.Status == IssueStatus.Acknowledged ? issue.LastSeenAt : (DateTimeOffset?)null;
        return new(connectionId, currentCount, issue.LastSeenAt, issue.Summary, approvedAt, approvedAt + ReferenceSyncService.BrandListShrinkApprovalLifetime);
    }
}
