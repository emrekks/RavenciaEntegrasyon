using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

internal static class CancelledReturnClaimCleanup
{
    public const string RetainedIssueCode = "RETURN_CLAIM_CANCELLED_WITH_HISTORY";

    // A claim the marketplace cancelled is dropped only while nothing was done
    // with it. Once it has a decision, evidence or a stock disposition, that
    // history (and the idempotency keys it holds) must survive: the claim is
    // kept as Cancelled and an operational issue asks for the stock to be
    // checked. Returns true when the claim was kept.
    public static async Task<bool> RemoveOrRetainAsync(AppDbContext db, Guid tenantId, Guid claimId, string remoteRawStatus, DateTimeOffset? remoteModifiedAt, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (!await HasHistoryAsync(db, tenantId, claimId, cancellationToken))
        {
            if (await RemoveAsync(db, tenantId, claimId, cancellationToken)) return false;
            // The history was written after the check above and moved the claim on: the copy read before it is stale.
            if (db.ReturnClaims.Local.FirstOrDefault(x => x.TenantId == tenantId && x.Id == claimId) is { } stale) await db.Entry(stale).ReloadAsync(cancellationToken);
        }

        var claim = db.ReturnClaims.Local.FirstOrDefault(x => x.TenantId == tenantId && x.Id == claimId)
            ?? await db.ReturnClaims.SingleAsync(x => x.TenantId == tenantId && x.Id == claimId, cancellationToken);
        // A claim already kept as cancelled is read again on every return sync: the issue is raised
        // when the claim becomes cancelled, not reopened after the operator closed it (audit 2026-10-20 G33).
        if (claim.Status == ReturnClaimStatus.Cancelled) return true;
        claim.Status = ReturnClaimStatus.Cancelled;
        claim.RawStatus = remoteRawStatus;
        if (remoteModifiedAt is { } modifiedAt && (claim.LastRemoteModifiedAt is null || modifiedAt > claim.LastRemoteModifiedAt)) claim.LastRemoteModifiedAt = modifiedAt;
        claim.UpdatedAt = now;
        claim.BumpVersion();

        var key = $"return-cancelled-with-history:{claimId:N}";
        var summary = $"{claim.ExternalClaimId} numaralı iade pazaryerinde iptal edildi; verilen karar, kanıt ve stok hareketleri korunarak iade iptal olarak saklandı. Stoğa eklenen adetleri kontrol edin.";
        var issue = db.OperationalIssues.Local.FirstOrDefault(x => x.TenantId == tenantId && x.DedupeKey == key)
            ?? await db.OperationalIssues.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.DedupeKey == key, cancellationToken);
        if (issue is null)
            db.OperationalIssues.Add(new OperationalIssue
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                DedupeKey = key,
                Code = RetainedIssueCode,
                Summary = summary,
                Status = IssueStatus.Open,
                FirstSeenAt = now,
                LastSeenAt = now,
                OccurrenceCount = 1
            });
        else if (issue.Status != IssueStatus.Open)
        {
            issue.Status = IssueStatus.Open;
            issue.LastSeenAt = now;
            issue.OccurrenceCount++;
        }
        return true;
    }

    public static async Task<bool> HasHistoryAsync(AppDbContext db, Guid tenantId, Guid claimId, CancellationToken cancellationToken) =>
        await db.ReturnDecisions.AnyAsync(x => x.TenantId == tenantId && x.ClaimId == claimId, cancellationToken)
        || await db.ReturnEvidence.AnyAsync(x => x.TenantId == tenantId && x.ClaimId == claimId, cancellationToken)
        || await db.ReturnStockDispositions.AnyAsync(x => x.TenantId == tenantId && x.ClaimId == claimId, cancellationToken);

    // L12-N: the history is looked at once more under the claim's lock. A decision, evidence or stock disposition saved between the
    // caller's check and the delete would otherwise be deleted with the claim; one still being saved holds the claim (its foreign key)
    // and is waited for, and one that comes later finds no claim and is refused. The lines are locked before the claim, in the order a
    // stock disposition takes them (ReturnPendingStock.LockLinesAsync). False: the claim has history now and nothing was deleted.
    private static async Task<bool> RemoveAsync(AppDbContext db, Guid tenantId, Guid claimId, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.Database.ExecuteSqlAsync($"""SELECT 1 FROM sales.return_lines WHERE "TenantId" = {tenantId} AND "ClaimId" = {claimId} ORDER BY "Id" FOR UPDATE""", cancellationToken);
        await db.Database.ExecuteSqlAsync($"""SELECT 1 FROM sales.return_claims WHERE "TenantId" = {tenantId} AND "Id" = {claimId} FOR UPDATE""", cancellationToken);
        if (await HasHistoryAsync(db, tenantId, claimId, cancellationToken))
        {
            await transaction.RollbackAsync(cancellationToken);
            return false;
        }
        // The deletes below bypass the change tracker, so no change event would tell a cached report (ReportCache) or an
        // open screen that the order's return is gone: one is written here, as a change of the claim's order.
        var eventId = Guid.CreateVersion7();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO integration.outbox_events ("Id", "TenantId", "ResourceType", "OperationType", "AggregateType", "AggregateId", "PayloadJson", "CreatedAt", "NextAttemptAt", "DispatchAttempts")
            SELECT {eventId}, claim."TenantId", 'returns', 'deleted', 'Order', claim."OrderId",
                   jsonb_build_object('aggregateType', 'Order', 'aggregateId', claim."OrderId", 'returnClaimId', claim."Id"), clock_timestamp(), clock_timestamp(), 0
            FROM sales.return_claims claim WHERE claim."TenantId" = {tenantId} AND claim."Id" = {claimId}
            """, cancellationToken);
        await db.ReturnStockDispositions.Where(x => x.TenantId == tenantId && x.ClaimId == claimId).ExecuteDeleteAsync(cancellationToken);
        await db.ReturnEvidence.Where(x => x.TenantId == tenantId && x.ClaimId == claimId).ExecuteDeleteAsync(cancellationToken);
        await db.ReturnDecisions.Where(x => x.TenantId == tenantId && x.ClaimId == claimId).ExecuteDeleteAsync(cancellationToken);
        await db.ReturnLines.Where(x => x.TenantId == tenantId && x.ClaimId == claimId).ExecuteDeleteAsync(cancellationToken);
        await db.ReturnClaims.Where(x => x.TenantId == tenantId && x.Id == claimId).ExecuteDeleteAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }
}
