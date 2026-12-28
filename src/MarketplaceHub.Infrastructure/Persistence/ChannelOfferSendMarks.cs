using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

// K-3: a channel offer's "sent" marks (LastPriceHash, LastStockProjectionVersion) name the marketplace address the
// values went to. When the variant link of that connection and variant points elsewhere (another marketplace id, a
// changed barcode or stock code, another variant, or no link at all) the marks no longer hold, and the offer is
// unsent again: the next price/stock send (the stock reconcile scan takes stock-lagging offers first) goes to the new
// address. A save that writes the marks itself (a mapping seeding them from what the marketplace shows) keeps its own.
// ARC-002 (big job 7, phase F5a, 19 Dec 2026): the writer that re-addresses a link applies this itself, right before its save
// (SettleAsync); AppDbContext's ReaddressedOfferMarksCheck step only checks that it did (CheckSettledAsync). Until phase F5b a link
// no writer settled is settled by the save as before, with a warning naming the caller, so a writer the move missed keeps today's
// behaviour. ReaddressedOfferMarksWriterArchitectureTests names the writers and the file that settles each.
internal static class ChannelOfferSendMarks
{
    // A placeholder that takes the marketplace's own id for the same listing is not a new address; nor is a code
    // recorded for the first time (null before: the send went by the fallback code of the same listing).
    internal static bool Readdressed(string originalExternalId, string externalId, string? originalBarcode, string? barcode, string? originalSku, string? sku) =>
        !string.Equals(originalExternalId, externalId, StringComparison.Ordinal) && !MarketplaceVariantLinkHealth.IsListingPlaceholder(originalExternalId)
        || originalBarcode is not null && !string.Equals(originalBarcode, barcode, StringComparison.Ordinal)
        || originalSku is not null && !string.Equals(originalSku, sku, StringComparison.Ordinal);

    // The address a link carried when its writer settled it (the entry's state, the variant and the three codes).
    internal sealed record SettledAddress(EntityState State, Guid VariantId, string ExternalId, string? Barcode, string? Sku);

    // A link of the tracker that points elsewhere than its stored row, with the offers (tenant, connection, variant) it unsends.
    internal sealed record ReaddressedLink(MarketplaceVariantLink Link, SettledAddress Address, (Guid TenantId, Guid ConnectionId, Guid VariantId)[] Targets);

    // Deleted: the offer of the variant it linked. Moved to another variant: the offers of both. Modified: the offer of its variant when
    // the rule above says its address changed. An added link unsends nothing (the send went by the fallback code of the same listing).
    internal static List<ReaddressedLink> ReaddressedLinks(ChangeTracker changeTracker)
    {
        var links = new List<ReaddressedLink>();
        foreach (var entry in changeTracker.Entries<MarketplaceVariantLink>())
        {
            var link = entry.Entity;
            var originalVariantId = entry.Property(x => x.VariantId).OriginalValue;
            (Guid TenantId, Guid ConnectionId, Guid VariantId)[] targets;
            if (entry.State == EntityState.Deleted)
                targets = [(link.TenantId, link.ConnectionId, originalVariantId)];
            else if (entry.State != EntityState.Modified)
                continue;
            else if (originalVariantId != link.VariantId)
                targets = [(link.TenantId, link.ConnectionId, originalVariantId), (link.TenantId, link.ConnectionId, link.VariantId)];
            else if (Readdressed(entry.Property(x => x.ExternalId).OriginalValue, link.ExternalId,
                         entry.Property(x => x.ExternalBarcode).OriginalValue, link.ExternalBarcode,
                         entry.Property(x => x.ExternalSku).OriginalValue, link.ExternalSku))
                targets = [(link.TenantId, link.ConnectionId, link.VariantId)];
            else
                continue;
            links.Add(new ReaddressedLink(link, new SettledAddress(entry.State, link.VariantId, link.ExternalId, link.ExternalBarcode, link.ExternalSku), targets));
        }
        return links;
    }

    private static HashSet<(Guid TenantId, Guid ConnectionId, Guid VariantId)> TargetsOf(IEnumerable<ReaddressedLink> links) => links.SelectMany(x => x.Targets).ToHashSet();

    // The writer's call, right before its SaveChanges: the offers of every link its unit of work re-addressed are unsent now (one
    // query), by the rule above on the same tracker the save step read until phase F5a, and each link is noted as settled with the
    // address it carries. Called right before the save it ends exactly as that step did; nothing may change a link or an offer
    // between the call and the save (a link changed again after it is settled by the save, with a warning).
    internal static async Task SettleAsync(AppDbContext db, CancellationToken cancellationToken)
    {
        var links = ReaddressedLinks(db.ChangeTracker);
        if (links.Count == 0) return;
        await ResetAsync(db, TargetsOf(links), cancellationToken);
        foreach (var link in links) db.SettledReaddressedLinks.AddOrUpdate(link.Link, link.Address);
    }

    // The save step (SaveHooks.ReaddressedOfferMarksCheck): every re-addressed link of the tracker carries the address its writer
    // settled it with, and nothing is done. Phase F5a: a link that does not (its writer did not call SettleAsync, or changed it again
    // after) is not refused yet: the save settles every re-addressed link as the old step did (the same rule, query and result),
    // counts it (ReaddressedOfferMarksFallbacks) and logs a warning naming the caller. Phase F5b refuses instead.
    internal static async Task CheckSettledAsync(AppDbContext db, CancellationToken cancellationToken)
    {
        var links = ReaddressedLinks(db.ChangeTracker);
        if (links.Count == 0) return;
        var unsettled = links.Count(x => !db.SettledReaddressedLinks.TryGetValue(x.Link, out var settled) || settled != x.Address);
        if (unsettled == 0) return;
        db.ReaddressedOfferMarksFallbacks++;
        LogFallback(db, unsettled);
        await ResetAsync(db, TargetsOf(links), cancellationToken);
    }

    // What the save step did until phase F5a, unchanged: the offers of the targets, loaded in one query, are unsent unless the same
    // unit of work wrote their marks itself.
    // A save outside every scope may hold links of several tenants: each tenant's offers are read in its own part.
    private static async Task ResetAsync(AppDbContext db, HashSet<(Guid TenantId, Guid ConnectionId, Guid VariantId)> targets, CancellationToken cancellationToken)
    {
        foreach (var own in targets.GroupBy(target => target.TenantId))
        {
            using var part = db.ServeTenantIfNone(own.Key);
            ResetLoaded(db, await Candidates(db, [.. own]).ToListAsync(cancellationToken), targets);
        }
    }

    internal static IQueryable<ChannelOffer> Candidates(AppDbContext db, IReadOnlyCollection<(Guid TenantId, Guid ConnectionId, Guid VariantId)> targets)
    {
        var tenantIds = targets.Select(x => x.TenantId).Distinct().ToArray();
        var connectionIds = targets.Select(x => x.ConnectionId).Distinct().ToArray();
        var variantIds = targets.Select(x => x.VariantId).Distinct().ToArray();
        return db.ChannelOffers.Where(x => tenantIds.Contains(x.TenantId) && connectionIds.Contains(x.ConnectionId) && variantIds.Contains(x.VariantId));
    }

    internal static void ResetLoaded(AppDbContext db, IEnumerable<ChannelOffer> offers, IReadOnlySet<(Guid TenantId, Guid ConnectionId, Guid VariantId)> targets)
    {
        foreach (var offer in offers)
        {
            if (!targets.Contains((offer.TenantId, offer.ConnectionId, offer.VariantId))) continue;
            var entry = db.Entry(offer);
            if (entry.State is not (EntityState.Unchanged or EntityState.Modified)) continue;
            if (entry.Property(x => x.LastPriceHash).IsModified || entry.Property(x => x.LastStockProjectionVersion).IsModified) continue;
            Reset(offer);
        }
    }

    internal static bool Reset(ChannelOffer offer)
    {
        if (offer.LastPriceHash is null && offer.LastStockProjectionVersion is null && offer.LastSentCode is null) return false;
        offer.LastPriceHash = null;
        offer.LastStockProjectionVersion = null;
        // The values confirmed at the old address say nothing of the new one.
        PriceInventorySendPolicy.ClearSent(offer);
        offer.BumpVersion();
        return true;
    }

    // One warning a minute (the rest counted into the next): the step, how many links, and the call stack that reached the save, so the
    // writer the move missed can be found in the live log (/prod-logs grep ReaddressedOfferMarksCheck). No tenant, id or code.
    private static readonly RateLimitedLog FallbackLog = new(TimeSpan.FromMinutes(1));

    private static void LogFallback(AppDbContext db, int links)
    {
        try
        {
            if (!FallbackLog.TryEnter(Environment.TickCount64, out var unlogged)) return;
            db.GetService<ILoggerFactory>().CreateLogger(typeof(ChannelOfferSendMarks)).LogWarning(
                "SaveChanges step {Step} settled {Links} re-addressed variant links whose writer did not call ChannelOfferSendMarks.SettleAsync right before the save; "
                + "their offers were unsent as before ({Unlogged} more saves like it since the last warning). Caller: {Caller}",
                SaveHooks.ReaddressedOfferMarksCheck, links, unlogged, new System.Diagnostics.StackTrace(2, false).ToString());
        }
        catch (Exception)
        {
            // Logging never fails the save it reports on.
        }
    }
}
