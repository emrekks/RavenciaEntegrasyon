using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// A listing the panel sends no stock to (no offer because the panel holds no price for it, or a paused offer) that the
// marketplace sells with more units than the panel holds: the surplus can be sold and not shipped, and no send corrects it.
// A whole-catalog comparison read opens one "Gönderilemeyen Teklif" record per listing (MARKETPLACE_STOCK_UNSENT) and closes
// it once the listing is carried, closed for sale, gone from the marketplace, or shows no more than the panel holds. Nothing is sent, opened or resumed.
internal static class UnsentOversellNotices
{
    private static readonly TimeSpan SeenAgainAfter = TimeSpan.FromDays(1);

    public static async Task ApplyAsync(AppDbContext db, PlatformConnection connection, MarketplaceComparisonRun run, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var (runId, startedAt) = (run.Id, (run.StartedAt ?? run.CreatedAt).ToUniversalTime());
        var (tenantId, connectionId) = (connection.TenantId, connection.Id);
        now = now.ToUniversalTime();
        var rows = (await db.MarketplaceComparisonRows.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.RunId == runId && x.Outcome == MarketplaceComparisonOutcomes.PassiveOffer && x.VariantId != null && x.Difference != null)
                .Select(x => new { VariantId = x.VariantId!.Value, x.Sku, x.PanelValue, x.MarketplaceValue, Difference = x.Difference!.Value })
                .ToListAsync(cancellationToken))
            .GroupBy(x => x.VariantId).ToDictionary(group => group.Key, group => group.First());
        var prefix = PriceInventoryOfferIssues.ConnectionPrefix(connectionId);
        // Every open offer record of the connection: one variant holds one, and another reason's is never written over.
        var open = (await db.OperationalIssues.Where(x => x.TenantId == tenantId && x.Status != IssueStatus.Resolved && x.DedupeKey.StartsWith(prefix)).ToListAsync(cancellationToken))
            .Where(x => PriceInventoryOfferIssues.VariantOf(x.DedupeKey) is not null).ToDictionary(x => PriceInventoryOfferIssues.VariantOf(x.DedupeKey)!.Value);
        var own = open.Where(x => x.Value.Code == PriceStockOfferIssueCodes.MarketplaceStockUnsent).Select(x => x.Key).ToList();
        var surplus = rows.Values.Where(x => x.Difference > 0).Select(x => x.VariantId).ToList();
        if (surplus.Count == 0 && own.Count == 0) return;

        var unsent = await UnsentReasonsAsync(db, connection, [.. surplus.Union(own)], cancellationToken);
        var gone = own.Count == 0 ? [] : await db.MarketplaceComparisonRows.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.RunId == runId && x.Outcome == MarketplaceComparisonOutcomes.Missing && x.VariantId != null && own.Contains(x.VariantId.Value))
            .Select(x => x.VariantId!.Value).ToListAsync(cancellationToken);
        // A listing the read could not tell about (unreadable, no stock in the answer) keeps its record while it is still left out.
        foreach (var variantId in own.Where(id => !unsent.ContainsKey(id) || gone.Contains(id) || rows.TryGetValue(id, out var row) && row.Difference <= 0))
            IssueRecorder.Close(open[variantId], now);

        var recorder = new IssueRecorder(db);
        foreach (var row in surplus.Where(unsent.ContainsKey).Select(id => rows[id]))
        {
            var (reason, paused, saleStateReadAt) = unsent[row.VariantId];
            // Opened only on a sale state this very read named (or a newer one); an older one may be over by now.
            if (saleStateReadAt is null || saleStateReadAt < startedAt) continue;
            var store = MarketplaceDisplayNames.Of(connection.PlatformCode, connection.DisplayName);
            var summary = $"'{row.Sku}': {store} ilanı satışta ve stoğu {row.MarketplaceValue}, paneldeki stok {row.PanelValue ?? "0"}. Panel bu ilana stok göndermiyor ({reason}), fazla satış olabilir. "
                + (paused ? "Pazaryerinde Satışa Aç ile gönderimi başlatın ya da ilanı pazaryerinde kapatın." : "Panelde bu eksiği tamamlayın ya da ilanı pazaryerinde kapatın.");
            // The hourly read repeats it: written again only when it says something new, and once a day as still seen.
            if (open.TryGetValue(row.VariantId, out var issue)
                && (issue.Code != PriceStockOfferIssueCodes.MarketplaceStockUnsent || issue.Summary == summary && now - issue.LastSeenAt < SeenAgainAfter)) continue;
            await PriceInventoryOfferIssues.RecordAsync(db, recorder, tenantId, connectionId, row.VariantId, PriceStockOfferIssueCodes.MarketplaceStockUnsent, summary, now, cancellationToken);
        }
        await db.SaveChangesAsync(cancellationToken);
    }

    // The variants whose listing was last read on sale and whose stock the panel sends nowhere, with the reason; an archived one is
    // put away on purpose. None while the connection's automatic writes are off (then nothing of the store is sent).
    private static async Task<Dictionary<Guid, (string Reason, bool Paused, DateTimeOffset? SaleStateReadAt)>> UnsentReasonsAsync(AppDbContext db, PlatformConnection connection, Guid[] variantIds, CancellationToken cancellationToken)
    {
        var (tenantId, connectionId, result) = (connection.TenantId, connection.Id, new Dictionary<Guid, (string Reason, bool Paused, DateTimeOffset? SaleStateReadAt)>());
        if (!await AutomaticPriceStockWrites.IsOpenAsync(db, tenantId, connectionId, cancellationToken)) return result;
        var links = await (from link in db.MarketplaceVariantLinks.AsNoTracking()
                           join variant in db.ProductVariants.AsNoTracking() on new { link.TenantId, Id = link.VariantId } equals new { variant.TenantId, variant.Id }
                           join card in db.Products.AsNoTracking() on new { variant.TenantId, Id = variant.ProductId } equals new { card.TenantId, card.Id }
                           where link.TenantId == tenantId && link.ConnectionId == connectionId && variantIds.Contains(link.VariantId) && link.SaleState == ListingSaleState.OnSale
                               && (link.HealthStatus == null || link.HealthStatus != MarketplaceVariantLinkHealth.Unlinked
                                   && link.HealthStatus != MarketplaceVariantLinkHealth.NotFound && link.HealthStatus != MarketplaceVariantLinkHealth.Rejected)
                               && link.FulfilledByMarketplace != true
                               && variant.Status != ProductStatus.Archived && card.Status != ProductStatus.Archived && card.ArchivedAt == null
                           select new { link.VariantId, link.SaleStateReadAt }).ToDictionaryAsync(x => x.VariantId, x => x.SaleStateReadAt, cancellationToken);
        var onSale = links.Keys.ToArray();
        var offers = await db.ChannelOffers.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && onSale.Contains(x.VariantId))
            .Select(x => new { x.VariantId, x.Status }).ToDictionaryAsync(x => x.VariantId, x => x.Status, cancellationToken);
        var candidates = (await PanelPriceOffers.CandidatesAsync(db, tenantId, connectionId, cancellationToken, onSale)).ToDictionary(x => x.VariantId);
        foreach (var variantId in onSale)
        {
            if (offers.TryGetValue(variantId, out var status))
            {
                // Closed from the panel by the owner: paused on purpose.
                if (status != "ACTIVE" && !await SaleStatusScope.PausedByPanelAsync(db, tenantId, connectionId, variantId, cancellationToken))
                    result[variantId] = ("teklif panelde duraklatılmış", true, links[variantId]);
                continue;
            }
            var candidate = candidates.GetValueOrDefault(variantId);
            // An offer the panel can open is opened by its own pass and carried from then on.
            if (candidate is not null && PanelPriceOffers.Count(connection.PlatformCode, [candidate]).Openable > 0) continue;
            result[variantId] = (PanelPriceOffers.WhyNotOpened(connection.PlatformCode, candidate, linkedElsewhere: false), false, links[variantId]);
        }
        return result;
    }
}
