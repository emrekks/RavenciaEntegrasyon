using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// An operational issue that has not been seen for a month no longer describes the live system (the
// product mapping it named was fixed, the order it named was delivered), yet it stayed open and buried
// the live ones. Such issues are resolved; the next occurrence reopens the same record.
// A resolved issue is deleted once it was resolved, and last seen, longer ago than the retention: many
// issue keys carry an event id or a timestamp, so they would otherwise pile up forever. An issue the stale
// pass resolves today is therefore kept for the retention period instead of being deleted in the same pass.
public sealed class OperationalIssueRetentionService(AppDbContext db, TimeProvider timeProvider)
{
    // An order the import refused stays on screen until it is imported (owner, 14 Nov 2026): its notice is not stale
    // however long it waits; the import resolves it.
    public const string OrderNotImportedCode = "ORDER_NOT_IMPORTED";

    // A refused Trendyol price (TrendyolPriceRefusal) is state, not a sighting: it is seen only when Trendyol refuses, and
    // while it is open the row goes stock-only. Closed as stale, the refused price would go again with the stock and the
    // stock would be refused with it; it closes when Trendyol takes a price or its subject is gone. Only resolved issues
    // are ever deleted (DeleteResolvedAsync), so an open mark is never removed.
    // The provider's own-id warning (InvoiceProviderIdentityPolicy.UuidMismatchIssueCode) is what the panel knows of the connection, not a
    // sighting: without the row "not found" would count as proof again and a second invoice could be issued. It is neither closed nor deleted.
    // "Fatura Düzeltme Gerekli" and "İade Belgesi Gerekli" are work that waits for the owner (24 Dec 2026): the invoice scan writes them
    // once and does not see them again, so their age says nothing. They close when the work is done or no longer needed
    // (InvoiceAdjustmentTracking) or when the owner marks them handled.
    // The same goes for a marketplace listing without its panel product, a variant whose Web Color stayed empty and an order the panel
    // could not take from the stock (owner, 25 Dec 2026: "open until it is put right"): they close when the match, the colour or the
    // count is made or the listing is gone (OrphanedOperationalIssues, UnmatchedListingIssues, WebColorIssues, StockShortfallNotices).
    // The nightly check's open differences close with a read that finds them gone (FullStockReconcileIssues), however long none is made.
    // A line Hepsiburada listed and the panel's order lacks stays open until the panel has it (HepsiburadaStatuslessOrders.CloseArrivedAsync).
    private static readonly string[] OwnerWorkCodes =
    [
        InvoiceAdjustmentTracking.AdjustmentRequiredCode, InvoiceReturnAdjustmentPolicy.ReturnDocumentRequiredCode,
        OrphanedOperationalIssues.MappingUnmatchedCode, WebColorIssues.MappingRequiredCode, WebColorIssues.ValueUnmappedCode, StockShortfallNotices.IssueCode,
        HepsiburadaStatuslessOrders.MissingLineCode, FullStockReconcileIssues.Code
    ];

    public async Task<int> ResolveStaleAsync(TimeSpan staleAfter, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var cutoff = now - staleAfter;
        // An issue whose state the issue sync derives (OperationalIssueKinds.StateDerived: a failed job still open, a
        // missing listing, a failing sync) closes when its condition clears, however long that takes. An exchange's invoice that could
        // not be sent again waits for the owner the same way (25 Dec 2026); its uncounted notes (no kind) keep the age rule. So does a
        // sale whose code the panel does not have (UnmatchedOrderLineNotices): a paused store's reads do not see it again.
        string[] derived = [.. OperationalIssueKinds.StateDerived, OperationalIssueKinds.InvoiceResendFailed, OperationalIssueKinds.OrderLineUnmatched];
        // L18-2 (26 Dec 2026): a product the import could not store and a listing whose codes clash wait too: the next import that stores
        // the product, or finds its codes on one panel product, closes them, and so does a whole catalog read without the listing
        // (UnmatchedListingIssues). One that names no listing has none of these ways and keeps the age rule.
        var noIdSubject = $":{UnmatchedListingIssues.NoIdSubject}";
        return await db.OperationalIssues.AcrossTenants("OperationalIssue@OperationalIssueRetentionService.ResolveStaleAsync")
            .Where(issue => issue.Status == IssueStatus.Open && issue.LastSeenAt < cutoff && issue.Code != OrderNotImportedCode && issue.Code != TrendyolPriceRefusal.Code
                && issue.Code != InvoiceProviderIdentityPolicy.UuidMismatchIssueCode && !OwnerWorkCodes.Contains(issue.Code)
                && !(issue.Code == OrphanedOperationalIssues.ImportFailedCode && !issue.DedupeKey.Contains(noIdSubject))
                && !(issue.Code == OrphanedOperationalIssues.BarcodeConflictCode && issue.Summary.Contains(UnmatchedListingIssues.ConflictListingStart))
                && (issue.Kind == null || !derived.Contains(issue.Kind)))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(issue => issue.Status, IssueStatus.Resolved)
                .SetProperty(issue => issue.ResolutionKind, OperationalIssueKinds.ResolvedStale)
                .SetProperty(issue => issue.ResolvedAt, now), cancellationToken);
    }

    // The open "Gece Kontrolünde Kapanmayan Fark" records of every tenant say whether a control still reads them (FullStockReconcileIssues).
    public async Task RefreshOpenDifferencesAsync(bool globalWrites, CancellationToken cancellationToken)
    {
        var open = await db.OperationalIssues.AcrossTenants("OperationalIssue@OperationalIssueRetentionService.RefreshOpenDifferencesAsync").AsNoTracking()
            .Where(issue => issue.Status != IssueStatus.Resolved && issue.Code == FullStockReconcileIssues.Code && issue.TenantId != null && issue.ConnectionId != null)
            .Select(issue => new { TenantId = issue.TenantId!.Value, ConnectionId = issue.ConnectionId!.Value }).ToListAsync(cancellationToken);
        foreach (var issue in open) await FullStockReconcileIssues.RefreshScheduleAsync(db, issue.TenantId, issue.ConnectionId, globalWrites, cancellationToken);
    }

    public const string PackageQuantityRejectedCode = "PACKAGE_QUANTITY_INVARIANT_REJECTED";

    // The key MarketplaceJobProcessor gives a package's quantity refusal: package-quantity:{connection}:{package}:{event ms}.
    public static string PackageQuantityIssuePrefix(Guid connectionId, string externalPackageId) => $"package-quantity:{connectionId}:{externalPackageId}:";

    // The connection and package a quantity refusal names; null for another key shape (an order-level key).
    public static (Guid ConnectionId, string ExternalPackageId)? ParsePackageQuantityIssueKey(string dedupeKey)
    {
        var parts = dedupeKey.Split(':');
        return parts.Length == 4 && parts[0] == "package-quantity" && Guid.TryParse(parts[1], out var connectionId)
            && parts[2].Length > 0 && long.TryParse(parts[3], out _)
            ? (connectionId, parts[2])
            : null;
    }

    // A Trendyol quantity refusal of a package that no longer needs one: the package is superseded (a stored package
    // names it as its origin: a split parent whose children were read), or Trendyol no longer lists it (it was not
    // reported again for absentAfter and the panel never stored it; live 2 Nov 2026: 4040000001, a removed split
    // parent, is not in the Trendyol panel).
    public async Task<int> ResolveSupersededPackageQuantityIssuesAsync(TimeSpan absentAfter, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var open = await db.OperationalIssues.AcrossTenants("OperationalIssue@OperationalIssueRetentionService.ResolveSupersededPackageQuantityIssuesAsync")
            .Where(issue => issue.Status != IssueStatus.Resolved && issue.Code == PackageQuantityRejectedCode && issue.TenantId != null)
            .ToListAsync(cancellationToken);
        var resolved = 0;
        foreach (var issue in open)
        {
            if (ParsePackageQuantityIssueKey(issue.DedupeKey) is not { } key) continue;
            var tenantId = issue.TenantId!.Value;
            using var part = db.ServeTenant(tenantId);
            var isTrendyol = await db.PlatformConnections.AnyAsync(connection => connection.TenantId == tenantId && connection.Id == key.ConnectionId && connection.PlatformCode == PlatformCodes.Trendyol, cancellationToken);
            if (!isTrendyol) continue;
            var superseded = await db.ShipmentPackages.AnyAsync(package => package.TenantId == tenantId && package.ConnectionId == key.ConnectionId
                && package.OriginExternalPackageId == key.ExternalPackageId && package.ExternalPackageId != key.ExternalPackageId, cancellationToken);
            var absent = !superseded && issue.LastSeenAt < now - absentAfter
                && !await db.ShipmentPackages.AnyAsync(package => package.TenantId == tenantId && package.ConnectionId == key.ConnectionId && package.ExternalPackageId == key.ExternalPackageId, cancellationToken);
            if (!superseded && !absent) continue;
            issue.Status = IssueStatus.Resolved;
            issue.ResolvedAt = now;
            resolved++;
        }
        if (resolved > 0) await db.SaveChangesAsync(cancellationToken);
        return resolved;
    }

    // A return line reported as not matching any order line (return-line-unlinked:{connection}:{claim}:{line}) whose
    // line the importer has linked since (the order was read after the claim). A claim that is not read again would keep
    // the notice open for ever (audit 14 Nov 2026: five such notices, every line linked).
    public async Task<int> ResolveLinkedReturnLineIssuesAsync(CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        return await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE ops.operational_issues issue SET "Status" = {IssueStatus.Resolved.ToString()}, "ResolvedAt" = {now}
            WHERE issue."Code" = 'RETURN_LINE_ORDER_LINE_NOT_FOUND' AND issue."Status" <> {IssueStatus.Resolved.ToString()} AND issue."TenantId" IS NOT NULL
              AND EXISTS (
                SELECT 1 FROM sales.return_claims claim
                JOIN sales.return_lines line ON line."TenantId" = claim."TenantId" AND line."ClaimId" = claim."Id"
                WHERE claim."TenantId" = issue."TenantId"
                  AND issue."DedupeKey" = 'return-line-unlinked:' || claim."ConnectionId"::text || ':' || claim."ExternalClaimId" || ':' || line."ExternalLineId")
            """, cancellationToken);
    }

    // Y5 (scan 23 Nov 2026): the open issues whose subject is gone or whose writer's own guard no longer holds
    // (OrphanedOperationalIssues), every tenant, in bounded batches; how many per issue code and reason.
    public Task<IReadOnlyDictionary<(string Code, string Reason), int>> ResolveOrphanedAsync(int batchSize, int maxBatches, CancellationToken cancellationToken) =>
        OrphanedOperationalIssues.ResolveAsync(db, null, timeProvider.GetUtcNow(), batchSize, maxBatches, OrphanedOperationalIssues.MaintenanceActor, cancellationToken);

    public async Task<int> DeleteResolvedAsync(TimeSpan retention, CancellationToken cancellationToken)
    {
        var cutoff = timeProvider.GetUtcNow() - retention;
        // Issues resolved before ResolvedAt existed (or by a path that does not set it) fall back to LastSeenAt.
        // An offer issue the owner marked "Sorun Yok" is kept while its offer exists: the mark is what keeps the automatic
        // send from opening it again on the same values (OfferIssueNoProblem), also after a month with the writes off.
        // The key is parsed here into its connection and variant, and the offers are looked up by those columns (their unique
        // index); a key that does not parse keeps nothing, as before. A surplus the panel sends no stock to (MARKETPLACE_STOCK_UNSENT) has
        // no offer by nature: its mark is kept while the variant is linked there.
        var expired = db.OperationalIssues.AcrossTenants("OperationalIssue@OperationalIssueRetentionService.DeleteResolvedAsync")
            .Where(issue => issue.Status == IssueStatus.Resolved && issue.LastSeenAt < cutoff && issue.Code != InvoiceProviderIdentityPolicy.UuidMismatchIssueCode
                && (issue.ResolvedAt ?? issue.LastSeenAt) < cutoff
                // Closed for its age, a return line the panel could not read is still unread: the invoice check goes by this row (InvoiceSaleMeasure).
                && !(issue.ResolutionKind == OperationalIssueKinds.ResolvedStale && ReturnIngestionService.UnreadReturnLineCodes.Contains(issue.Code)));
        var marked = (await expired
                .Where(issue => issue.TenantId != null && issue.DedupeKey.StartsWith(PriceInventoryOfferIssues.KeyPrefix) && issue.Summary.Contains(OfferIssueNoProblem.MarkStart))
                .Select(issue => new { issue.Id, TenantId = issue.TenantId!.Value, issue.DedupeKey, issue.Code })
                .ToListAsync(cancellationToken))
            .Select(issue => (issue.Id, issue.TenantId, Key: PriceInventoryOfferIssues.Parse(issue.DedupeKey), Unsent: issue.Code == PriceStockOfferIssueCodes.MarketplaceStockUnsent))
            .Where(issue => issue.Key is not null)
            .ToList();
        var keep = new List<Guid>();
        foreach (var tenant in marked.GroupBy(issue => issue.TenantId))
        {
            using var part = db.ServeTenant(tenant.Key);
            var connectionIds = tenant.Select(issue => issue.Key!.Value.ConnectionId).Distinct().ToArray();
            var variantIds = tenant.Select(issue => issue.Key!.Value.VariantId).Distinct().ToArray();
            var held = (await db.ChannelOffers.AsNoTracking()
                    .Where(offer => offer.TenantId == tenant.Key && connectionIds.Contains(offer.ConnectionId) && variantIds.Contains(offer.VariantId))
                    .Select(offer => new { offer.ConnectionId, offer.VariantId })
                    .ToListAsync(cancellationToken))
                .Select(offer => (offer.ConnectionId, offer.VariantId))
                .ToHashSet();
            var unsent = tenant.Where(issue => issue.Unsent).Select(issue => issue.Key!.Value.VariantId).Distinct().ToArray();
            var linked = unsent.Length == 0 ? [] : (await db.MarketplaceVariantLinks.AsNoTracking()
                    .Where(link => link.TenantId == tenant.Key && connectionIds.Contains(link.ConnectionId) && unsent.Contains(link.VariantId))
                    .Select(link => new { link.ConnectionId, link.VariantId })
                    .ToListAsync(cancellationToken))
                .Select(link => (link.ConnectionId, link.VariantId))
                .ToHashSet();
            keep.AddRange(tenant.Where(issue => (issue.Unsent ? linked : held).Contains(issue.Key!.Value)).Select(issue => issue.Id));
        }
        return await expired.Where(issue => !keep.Contains(issue.Id)).ExecuteDeleteAsync(cancellationToken);
    }
}
