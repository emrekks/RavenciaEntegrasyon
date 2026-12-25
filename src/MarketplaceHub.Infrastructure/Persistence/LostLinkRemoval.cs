using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The one place a broken link is cut (UNLINKED) or given back, for both ways the owner does it: "Bağlantıyı Kopar" / "Eşleştirmeyi Kaldır"
// (PriceStockMonitorService.UnlinkLostLinksAsync) and "Eşleştirmeyi Dene" on a code the marketplace says it does not hold (owner, 25 Dec 2026;
// ListingVerificationService.RunListingLookups). No scan, nightly or hourly run cuts a link. Nothing is sent to the marketplace.
internal static class LostLinkRemoval
{
    // The LISTING_MISSING issue of each named variant on the connection (tracked: the actions write them).
    internal static async Task<Dictionary<Guid, OperationalIssue>> ListingIssuesAsync(AppDbContext db, Guid tenantId, Guid connectionId, Guid[] variantIds, CancellationToken cancellationToken)
    {
        if (variantIds.Length == 0) return [];
        var keys = variantIds.Select(id => OperationalIssueKeys.Listing(connectionId, id)).ToArray();
        var issues = await db.OperationalIssues.Where(x => x.TenantId == tenantId && keys.Contains(x.DedupeKey)).ToListAsync(cancellationToken);
        return issues.Where(x => Guid.TryParse(x.Subject, out _)).GroupBy(x => Guid.Parse(x.Subject!)).ToDictionary(group => group.Key, group => group.First());
    }

    // The open "no panel product for this listing" warnings of the links' own listings (PRODUCT_MAPPING_UNMATCHED, keyed by the marketplace
    // id, or on PttAVM by the variant). They do not close by age, and the daily pass takes a cut link for no link; the marketplace has just
    // answered that it does not hold the listing, so there is nothing left to match.
    private static async Task<List<OperationalIssue>> UnmatchedIssuesAsync(AppDbContext db, Guid tenantId, Guid connectionId, IEnumerable<MarketplaceVariantLink> links, CancellationToken cancellationToken)
    {
        var keys = links.SelectMany(link => new[] { $"{OrphanedOperationalIssues.Unmatched}{connectionId}:{link.ExternalId}", PttAvmProductMapping.UnmatchedKey(connectionId, link.VariantId) }).ToArray();
        return await db.OperationalIssues.Where(x => x.TenantId == tenantId && x.Code == OrphanedOperationalIssues.MappingUnmatchedCode && x.Status != IssueStatus.Resolved && keys.Contains(x.DedupeKey))
            .ToListAsync(cancellationToken);
    }

    // The caller's own tracked changes are saved in the same transaction when a link changes. byLookup: "Eşleştirmeyi Dene" cuts what the
    // marketplace does not hold; the reason says so, which keeps the link askable and healable (UnlinkedByLookupReasonPrefix).
    internal static async Task<ServiceResult<PriceStockLostLinksUnlinkView>> ChangeAsync(AppDbContext db, Guid tenantId, Guid connectionId, Guid[] ids, bool undo, Guid actorUserId,
        string correlationId, DateTimeOffset now, CancellationToken cancellationToken, bool byLookup = false)
    {
        // The links are locked while they are judged and changed: a scan or lookup healing one meanwhile (an update that
        // does not raise the row version) waits, and a link healed just before is no longer broken and stays.
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, cancellationToken);
        var notFound = MarketplaceVariantLinkHealth.NotFound;
        var rejected = MarketplaceVariantLinkHealth.Rejected;
        var unlinked = MarketplaceVariantLinkHealth.Unlinked;
        var links = undo
            ? await db.MarketplaceVariantLinks.FromSqlInterpolated($"""
                SELECT * FROM catalog.marketplace_variant_links
                WHERE "TenantId" = {tenantId} AND "ConnectionId" = {connectionId} AND "VariantId" = ANY({ids}) AND "HealthStatus" = {unlinked}
                FOR UPDATE
                """).ToListAsync(cancellationToken)
            : await db.MarketplaceVariantLinks.FromSqlInterpolated($"""
                SELECT * FROM catalog.marketplace_variant_links
                WHERE "TenantId" = {tenantId} AND "ConnectionId" = {connectionId} AND "VariantId" = ANY({ids}) AND "HealthStatus" IN ({notFound}, {rejected})
                FOR UPDATE
                """).ToListAsync(cancellationToken);
        if (links.Count == 0) return ServiceResult<PriceStockLostLinksUnlinkView>.Ok(new(0, ids.Length));
        var issues = undo ? [] : await ListingIssuesAsync(db, tenantId, connectionId, links.Select(x => x.VariantId).ToArray(), cancellationToken);
        var closed = new List<Guid>();
        if (byLookup)
            foreach (var unmatched in await UnmatchedIssuesAsync(db, tenantId, connectionId, links, cancellationToken))
            {
                IssueRecorder.Close(unmatched, now, OperationalIssueKinds.ResolvedAuto);
                closed.Add(unmatched.Id);
            }
        foreach (var link in links)
        {
            var before = link.HealthStatus!;
            if (undo)
            {
                var previous = MarketplaceVariantLinkHealth.UnlinkedPrevious(link.HealthReason);
                link.HealthStatus = previous;
                link.HealthReason = previous == rejected ? "Eşleştirme geri alındı; pazaryeri bu kodu daha önce iki kez reddetmişti." : MarketplaceVariantLinkHealth.NotFoundReason;
            }
            else
            {
                link.HealthStatus = unlinked;
                link.HealthReason = (byLookup ? MarketplaceVariantLinkHealth.UnlinkedByLookupReasonPrefix : MarketplaceVariantLinkHealth.UnlinkedReasonPrefix) + before;
                if (issues.TryGetValue(link.VariantId, out var issue) && issue.Status != IssueStatus.Resolved)
                {
                    IssueRecorder.Close(issue, now, OperationalIssueKinds.ResolvedUser);
                    closed.Add(issue.Id);
                }
            }
            link.HealthChangedAt = now;
            link.BumpVersion();
            var codes = $"varyant {link.VariantId:D}, kod {link.ExternalId}" + (link.ExternalBarcode is null ? "" : $", barkod {link.ExternalBarcode}") + (link.ExternalSku is null ? "" : $", stok kodu {link.ExternalSku}");
            db.AuditLogs.Add(new AuditLog
            {
                TenantId = tenantId,
                ActorUserId = actorUserId,
                Action = undo ? PriceStockMonitorService.LostLinkRestoredAction : PriceStockMonitorService.LostLinkRemovedAction,
                TargetType = nameof(MarketplaceVariantLink),
                TargetId = link.Id.ToString("D"),
                Reason = CatalogAttributeService.Short(undo
                    ? $"Kaldırılan eşleştirme geri alındı ({link.HealthStatus}, {codes}); bulunamayan ilan olarak yeniden sayılır, pazaryerine bir şey gönderilmedi."
                    : $"{(byLookup ? "Eşleştirme denemesinde bulunamayan" : "Bulunamayan")} ilanın eşleştirmesi kaldırıldı ({before}, {codes}); bu varyanta otomatik gönderim yapılmaz, pazaryerine bir şey gönderilmedi.", 512),
                CorrelationId = correlationId,
                CreatedAt = now
            });
        }
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            await transaction.RollbackAsync(cancellationToken);
            db.ChangeTracker.Clear(); db.ForgetGivenModelFields();
            return ServiceResult<PriceStockLostLinksUnlinkView>.Fail("LOST_LINKS_CHANGED", "Eşleştirmeler bu sırada başka bir işlemde değişti; pencereyi yenileyip yeniden deneyin.", 409);
        }
        // The closed problems' bell entries are read with them (stage 5).
        await OperationalIssueAlerts.ReadForAsync(db, tenantId, closed, now, cancellationToken);
        return ServiceResult<PriceStockLostLinksUnlinkView>.Ok(new(links.Count, ids.Length - links.Count));
    }
}
