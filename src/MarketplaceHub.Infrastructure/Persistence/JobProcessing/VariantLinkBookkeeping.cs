using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// ISLEYICI-9 stage 3d step 1 (16 Nov 2026): the variant link bookkeeping a catalog read does (the links it saw, the ones a
// complete scan missed, the marketplace codes and sale states it read, Hepsiburada's re-keying to the hbSku), moved out of
// the job processor as it was; the import and the listing verification use it alike. The links a scan may judge come from
// the listing verification rules (ListingVerificationRules). Reads only: nothing is sent to a marketplace.
internal sealed class VariantLinkBookkeeping(
    AppDbContext db,
    TimeProvider timeProvider,
    ListingVerificationRules listingRules)
{
    private IQueryable<MarketplaceVariantLink> VerifiableVariantLinks(Guid tenantId, Guid connectionId) => listingRules.VerifiableVariantLinks(tenantId, connectionId);

    private Task RecordIssue(Guid tenantId, string key, string code, string summary, CancellationToken cancellationToken) =>
        new IssueRecorder(db).RecordAsync(tenantId, key, code, summary, timeProvider.GetUtcNow(), cancellationToken);

    private static string Short(string? value, int maximum) => CatalogAttributeService.Short(value, maximum);

    internal async Task<bool> ExternalIdTaken(Guid tenantId, Guid connectionId, string externalId, Guid? exceptLinkId, CancellationToken cancellationToken) =>
        db.MarketplaceVariantLinks.Local.Any(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ExternalId == externalId && x.Id != exceptLinkId)
        || await db.MarketplaceVariantLinks.AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ExternalId == externalId && x.Id != exceptLinkId, cancellationToken);

    // Hepsiburada addresses a variant by its hbSku (HBCV…). Links an earlier import keyed by the merchant SKU (the
    // listing's hepsiburadaSku was not read then) move to the hbSku, with the merchant SKU and barcode kept beside it
    // for order lines. Saved at once: the import then finds each link by its hbSku instead of adding a second one.
    internal async Task RekeyHepsiburadaVariantLinks(Guid tenantId, Guid connectionId, IReadOnlyList<RemoteCatalogProduct> snapshots, CancellationToken cancellationToken)
    {
        var byMerchantSku = new Dictionary<string, RemoteCatalogVariant>(StringComparer.Ordinal);
        foreach (var remote in snapshots.SelectMany(snapshot => snapshot.Variants))
            if (HepsiburadaStageCertificationPolicy.LooksLikeHepsiburadaSku(remote.ExternalVariantId) && remote.Sku?.Trim() is { Length: > 0 } merchantSku
                && !string.Equals(merchantSku, remote.ExternalVariantId.Trim(), StringComparison.OrdinalIgnoreCase))
                byMerchantSku.TryAdd(merchantSku, remote);
        if (byMerchantSku.Count == 0) return;
        var merchantSkus = byMerchantSku.Keys.ToArray();
        var hbSkus = byMerchantSku.Values.Select(remote => Short(remote.ExternalVariantId.Trim(), 256)).ToArray();
        var links = await db.MarketplaceVariantLinks
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && (merchantSkus.Contains(x.ExternalId) || hbSkus.Contains(x.ExternalId)))
            .ToListAsync(cancellationToken);
        var taken = links.Select(link => link.ExternalId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var moved = 0;
        foreach (var link in links)
        {
            if (!byMerchantSku.TryGetValue(link.ExternalId, out var remote)) continue;
            var hbSku = Short(remote.ExternalVariantId.Trim(), 256);
            // An hbSku already linked (to this or another variant) is left as it is.
            if (!taken.Add(hbSku)) continue;
            link.ExternalId = hbSku;
            link.ExternalSku = Short(remote.Sku!.Trim(), 160);
            link.ExternalBarcode = string.IsNullOrWhiteSpace(remote.Barcode) ? null : Short(remote.Barcode.Trim(), 160);
            link.BumpVersion();
            moved++;
        }
        if (moved == 0) return;
        // ARC-002 F5a: a re-keyed link carries a new marketplace id, a new address (K-3); its offers are unsent right before the save.
        await ChannelOfferSendMarks.SettleAsync(db, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
    }

    // The marketplace does not hold the link's own id but lists the seller's stock code under another one (Hepsiburada: a listing opened
    // again): the link moves to it as above, changes only (the caller saves, ChannelOfferSendMarks.SettleAsync right before). False: the
    // read names no single id for the stock code, another link holds it, or the code is another product's (a link matched by hand can carry
    // one: another variant's own stock code, another link's, or a listing of another barcode), so nothing is certain.
    internal async Task<bool> MoveToListedIdAsync(MarketplaceVariantLink link, IReadOnlyList<RemoteCatalogProduct> listed, CancellationToken cancellationToken)
    {
        if (link.ExternalSku?.Trim() is not { Length: > 0 } sku || !OwnCreatedListingLinks.UniqueListings(listed).TryGetValue(sku, out var listedId)) return false;
        var id = Short(listedId, 256);
        if (await ExternalIdTaken(link.TenantId, link.ConnectionId, id, link.Id, cancellationToken)) return false;
        var barcode = listed.SelectMany(product => product.Variants).First(variant => variant.ExternalVariantId?.Trim() == listedId).Barcode?.Trim();
        if (barcode is { Length: > 0 } && link.ExternalBarcode?.Trim() is { Length: > 0 } known && !string.Equals(barcode, known, StringComparison.OrdinalIgnoreCase)) return false;
        var normalized = CatalogText.Normalize(sku);
        if (await db.ProductVariants.AnyAsync(x => x.TenantId == link.TenantId && x.Id != link.VariantId && x.SkuNormalized == normalized, cancellationToken)
            || await db.MarketplaceVariantLinks.AnyAsync(x => x.TenantId == link.TenantId && x.ConnectionId == link.ConnectionId && x.Id != link.Id && x.ExternalSku == sku, cancellationToken)) return false;
        link.ExternalId = id;
        if (barcode is { Length: > 0 }) link.ExternalBarcode = Short(barcode, 160);
        return true;
    }

    // One update per catalog page: a link whose code (its id, or the marketplace stock code or barcode beside it) is on
    // the page was seen now, and a broken one is healthy again. Matching more codes than the link's own only errs
    // towards "seen", never towards a false break.
    // heal: false (an observing verification run) records only when the code was seen and leaves its health alone.
    // fetchedAt: when the page was asked for (the sale state's read time); now when the caller does not say.
    // recordsCreated: this read also records the price of the panel's own creates that have none recorded yet (CreatedOfferPrices). Only
    // the Hepsiburada listing verification asks for it; an import of existing products records no sent price and reads nothing for it.
    internal async Task MarkVariantLinksSeen(Guid tenantId, Guid connectionId, IReadOnlyList<RemoteCatalogProduct> page, CancellationToken cancellationToken, bool heal = true, DateTimeOffset? fetchedAt = null, bool recordsCreated = false)
    {
        if (LinksNamedOn(db, tenantId, connectionId, page) is not { } seen) return;
        var now = timeProvider.GetUtcNow();
        // The sale state is only read, so an observing run records it too.
        await RecordVariantSaleStates(seen, page, fetchedAt ?? now, cancellationToken);
        if (!heal)
        {
            await seen.ExecuteUpdateAsync(setters => setters.SetProperty(x => x.LastSeenAt, now), cancellationToken);
            return;
        }
        // A verification read that shows a Hepsiburada product the panel created shows the price it really has: the price the create carried
        // is recorded as sent with it, or not at all (CreatedOfferPrices). Asked for every linked variant with no price recorded, not only
        // one still waiting for its listing: its trackingId, an import, a single-code lookup or the five-minute pass (ApprovalCheckQueue)
        // may have ended the wait without a price, and a read that showed another price may be followed by one that shows this one.
        var awaited = recordsCreated
            ? await seen.AsNoTracking()
                .Where(x => (x.HealthStatus != MarketplaceVariantLinkHealth.Unlinked || x.HealthReason!.StartsWith(MarketplaceVariantLinkHealth.UnlinkedByLookupReasonPrefix))
                    && db.ChannelOffers.Any(offer => offer.TenantId == tenantId && offer.ConnectionId == connectionId && offer.VariantId == x.VariantId && offer.LastSentSalePrice == null && offer.LastPriceHash == null))
                .Select(x => new { x.VariantId, x.ExternalId }).ToListAsync(cancellationToken)
            : [];
        await using var transaction = awaited.Count > 0 && db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        await seen
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.LastSeenAt, now)
                // A link the owner removed (UNLINKED) stays removed: seeing its code never reopens it. One a lookup cut heals (MarkSeen).
                .SetProperty(x => x.HealthChangedAt, x => x.HealthStatus == null || x.HealthStatus == MarketplaceVariantLinkHealth.Unlinked
                    && !(x.HealthReason != null && x.HealthReason.StartsWith(MarketplaceVariantLinkHealth.UnlinkedByLookupReasonPrefix)) ? x.HealthChangedAt : now)
                .SetProperty(x => x.HealthStatus, x => x.HealthStatus == MarketplaceVariantLinkHealth.Unlinked
                    && !(x.HealthReason != null && x.HealthReason.StartsWith(MarketplaceVariantLinkHealth.UnlinkedByLookupReasonPrefix)) ? MarketplaceVariantLinkHealth.Unlinked : null)
                .SetProperty(x => x.HealthReason, x => x.HealthStatus == null || x.HealthStatus == MarketplaceVariantLinkHealth.Unlinked
                    && !(x.HealthReason != null && x.HealthReason.StartsWith(MarketplaceVariantLinkHealth.UnlinkedByLookupReasonPrefix)) ? x.HealthReason : null), cancellationToken);
        if (awaited.Count > 0)
            await CreatedOfferPrices.RecordSeenAsync(db, tenantId, connectionId, [.. awaited.Select(x => CreatedOfferPrices.Listed(x.VariantId, x.ExternalId, page))], cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
    }

    // The links whose code (their id, or the marketplace stock code or barcode beside it) is on the page; null when the page names none.
    internal static IQueryable<MarketplaceVariantLink>? LinksNamedOn(AppDbContext db, Guid tenantId, Guid connectionId, IReadOnlyList<RemoteCatalogProduct> page)
    {
        var codes = page.SelectMany(product => product.Variants.SelectMany(variant => new[] { variant.ExternalVariantId, variant.Sku, variant.Barcode }))
            .Where(code => !string.IsNullOrWhiteSpace(code))
            .Select(code => Short(code!.Trim(), 256))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (codes.Length == 0) return null;
        return db.MarketplaceVariantLinks
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId
                && (codes.Contains(x.ExternalId) || x.ExternalSku != null && codes.Contains(x.ExternalSku) || x.ExternalBarcode != null && codes.Contains(x.ExternalBarcode)));
    }

    // A read that judges no link (Pazaryeri Karşılaştırması, the hourly and nightly reads of Stok ve Fiyat Kontrolü) records only the
    // sale state its page names, by the same rule as the listing verification: no seen time, no health, nothing else a send checks.
    // Before, a listing published during the day kept an unknown sale state until the next night's verification although the hourly
    // read already listed it (live 18 Dec 2026, MZ048 on Hepsiburada: 24 variants read SAME at 21:50 UTC, none with a sale state).
    // fetchedAt: when the page was asked for.
    internal static async Task RecordSaleStatesOnly(AppDbContext db, Guid tenantId, Guid connectionId, IReadOnlyList<RemoteCatalogProduct> page, DateTimeOffset fetchedAt, CancellationToken cancellationToken)
    {
        if (LinksNamedOn(db, tenantId, connectionId, page) is { } named) await RecordVariantSaleStates(named, page, fetchedAt, cancellationToken);
    }

    // The sale state the page gives each link it names (ListingSaleStateReads), read at fetchedAt (when the page was asked for). One
    // update per distinct state on the page; the publication state and everything price/stock sends check are left alone.
    // The newest read wins (review of 19 Dec 2026, with the hourly reads beside the night's and the sale-status job's): a page asked for
    // before the link's last read, or before the owner's last sale request (PanelSaleRequestedAt), writes nothing on it. An answer that
    // names no state (the page does not say, or its matches disagree) never erases a known one: unknown stays unknown, known stays known.
    // The same rule for a link held in memory (PTT AVM's model read, ListingVerificationService.MarkPttAvmModelLinksSeen): the read
    // is written only when it names something and is not older than the link's last read or the owner's last sale request.
    internal static void ApplySaleStateRead(MarketplaceVariantLink link, string? state, string? reason, DateTimeOffset fetchedAt)
    {
        if (state is null && reason is null) return;
        if (link.SaleStateReadAt > fetchedAt || link.PanelSaleRequestedAt > fetchedAt) return;
        link.SaleState = state;
        link.SaleStateReason = reason;
        link.SaleStateReadAt = state is null ? null : fetchedAt;
    }

    // A Hepsiburada code typed by hand carries the hbSku alone, and a price/stock send needs the seller's stock code beside it: it left such
    // a variant out without a word, although the nightly verification had confirmed the code (live 1 Jan 2027: 454 links of one store). Any
    // read that lists the hbSku fills what the link lacks, the stock code and who keeps the stock, as an import does (RecordVariantLinkCodes).
    // Only an empty field is filled, so no address changes and no offer is unsent; a link the owner removed is not touched. One stock code with
    // a blank in it or carried by two lines makes the whole upload refused (HepsiburadaHttpClient), so such a code is left out, as is one the
    // page or another link gives to a second hbSku, and an hbSku the page names with two stock codes.
    internal static async Task FillTypedLinkCodesAsync(AppDbContext db, Guid tenantId, Guid connectionId, string? platformCode, IReadOnlyList<RemoteCatalogProduct> page, CancellationToken cancellationToken)
    {
        if (!OwnCreatedListingLinks.Supports(platformCode)) return;
        var rows = page.SelectMany(product => product.Variants)
            // An answer without the stock code stands in with the hbSku (HepsiburadaJsonMapper): that is no code to send by.
            .Where(variant => HepsiburadaStageCertificationPolicy.LooksLikeHepsiburadaSku(variant.ExternalVariantId) && variant.Sku?.Trim() is { Length: > 0 and <= 160 } sku
                && !sku.Any(char.IsWhiteSpace) && !string.Equals(sku, variant.ExternalVariantId.Trim(), StringComparison.OrdinalIgnoreCase))
            .Select(variant => (Id: variant.ExternalVariantId.Trim(), Sku: variant.Sku.Trim(), variant.FulfilledByMarketplace)).ToList();
        var listed = rows.GroupBy(row => row.Id, StringComparer.Ordinal)
            .Where(group => group.Select(row => row.Sku).Distinct(StringComparer.Ordinal).Count() == 1
                && !rows.Any(row => row.Id != group.Key && string.Equals(row.Sku, group.First().Sku, StringComparison.OrdinalIgnoreCase)))
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        if (listed.Count == 0) return;
        var ids = listed.Keys.ToArray();
        var links = await db.MarketplaceVariantLinks
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ExternalSku == null && ids.Contains(x.ExternalId) && x.HealthStatus != MarketplaceVariantLinkHealth.Unlinked)
            .ToListAsync(cancellationToken);
        if (links.Count == 0) return;
        var codes = links.Select(link => listed[link.ExternalId].Sku.ToUpperInvariant()).ToArray();
        var held = (await db.MarketplaceVariantLinks.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ExternalSku != null && codes.Contains(x.ExternalSku.Trim().ToUpper()))
            .Select(x => x.ExternalSku!).ToListAsync(cancellationToken)).Select(code => code.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var link in links)
        {
            var variant = listed[link.ExternalId];
            if (held.Contains(variant.Sku)) continue;
            link.ExternalSku = variant.Sku;
            link.FulfilledByMarketplace ??= variant.FulfilledByMarketplace;
            link.BumpVersion();
        }
        await ChannelOfferSendMarks.SettleAsync(db, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
    }

    private static async Task RecordVariantSaleStates(IQueryable<MarketplaceVariantLink> seen, IReadOnlyList<RemoteCatalogProduct> page, DateTimeOffset fetchedAt, CancellationToken cancellationToken)
    {
        // A product on the pending-approval list says nothing about the sale of an approved listing of the same code
        // (Trendyol lists a product under review on both lists).
        var variants = page.Where(product => !product.IsPendingApproval).SelectMany(product => product.Variants).ToList();
        if (variants.Count == 0) return;
        var links = await seen.AsNoTracking()
            .Select(x => new { x.Id, x.ExternalId, x.ExternalBarcode, x.ExternalSku })
            .ToListAsync(cancellationToken);
        var groups = links
            .Select(link => (link.Id, Read: ListingSaleStateReads.For(link.ExternalId, link.ExternalBarcode, link.ExternalSku, variants)))
            .Where(item => item.Read is not null)
            .GroupBy(item => item.Read!, item => item.Id);
        foreach (var group in groups)
        {
            var ids = group.ToArray();
            var (state, reason) = (group.Key.State, group.Key.Reason);
            // (A product listed without a state whose own status names it active, Shopify ACTIVE, is a read: ListedActive.)
            if (state is null && reason is null) continue;
            DateTimeOffset? readAt = state is null ? null : fetchedAt;
            await seen.Where(x => ids.Contains(x.Id) && (x.SaleStateReadAt == null || x.SaleStateReadAt <= fetchedAt)
                    && (x.PanelSaleRequestedAt == null || x.PanelSaleRequestedAt <= fetchedAt))
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.SaleState, state)
                    .SetProperty(x => x.SaleStateReason, reason)
                    .SetProperty(x => x.SaleStateReadAt, readAt), cancellationToken);
        }
    }

    // After a complete catalog scan: a healthy link the scan never saw is gone from the marketplace. A scan that saw
    // too few links is taken for a short listing and marks nothing (MarketplaceVariantLinkHealth.FullScanCanMarkMissing).
    // A code saved by hand after the scan began is left alone until the next scan.
    internal async Task MarkMissingVariantLinks(Guid tenantId, Guid connectionId, string platformCode, DateTimeOffset scanStartedAt, CancellationToken cancellationToken)
    {
        // Archived panel variants and publications still on their way are never judged (VerifiableVariantLinks).
        var links = VerifiableVariantLinks(tenantId, connectionId);
        var healthy = await links.CountAsync(cancellationToken);
        if (healthy == 0) return;
        var seen = await links.CountAsync(x => x.LastSeenAt >= scanStartedAt, cancellationToken);
        var platform = MarketplacePlatformName(platformCode);
        if (!MarketplaceVariantLinkHealth.FullScanCanMarkMissing(seen, healthy))
        {
            await RecordIssue(tenantId, $"variant-link-scan-short:{connectionId}", "VARIANT_LINK_SCAN_SHORT",
                $"{platform} tam ürün taramasında bağlı {TurkishNumber.Count(healthy)} varyant kodunun yalnız {TurkishNumber.Count(seen)} tanesi görüldü; tarama eksik sayıldı, hiçbir kod kopuk işaretlenmedi.", cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            return;
        }
        var now = timeProvider.GetUtcNow();
        // The marks and the notice that tells of them go together: a run that dies between them leaves both to the next one.
        await using var transaction = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        var unseen = links.Where(x => (x.LastSeenAt == null || x.LastSeenAt < scanStartedAt) && (x.HealthChangedAt == null || x.HealthChangedAt < scanStartedAt));
        // A link the previous full scan already missed breaks now; one missed for the first time only becomes
        // suspect and keeps reading as linked. The order matters: a link made suspect here is not broken in the same scan.
        var missing = await unseen.Where(x => x.HealthStatus == MarketplaceVariantLinkHealth.Suspect)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.HealthStatus, MarketplaceVariantLinkHealth.NotFound)
                .SetProperty(x => x.HealthReason, MarketplaceVariantLinkHealth.NotFoundReason)
                .SetProperty(x => x.HealthChangedAt, now), cancellationToken);
        await unseen.Where(x => x.HealthStatus == null || x.HealthStatus == MarketplaceVariantLinkHealth.Unverified)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.HealthStatus, MarketplaceVariantLinkHealth.Suspect)
                .SetProperty(x => x.HealthReason, "Son tam ürün taramasında görülmedi.")
                .SetProperty(x => x.HealthChangedAt, now), cancellationToken);
        if (missing > 0)
            await RecordIssue(tenantId, NotFoundNoticeKey(connectionId), "VARIANT_LINK_NOT_FOUND",
                $"{platform}: {missing.ToString("N0", System.Globalization.CultureInfo.GetCultureInfo("tr-TR"))} varyantın kodu art arda iki tam ürün taramasında pazaryerinde bulunamadı; "
                + "kod pazaryerinde yeniden görülene kadar bu varyantlara fiyat ve stok gönderilmez. Kodu ürünün Varyant Eşleştirme penceresinden kontrol edin.", cancellationToken);
        else await CloseNotFoundNoticeAsync(tenantId, connectionId, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
    }

    // The connection's notice of codes not found closes once no code it could name is broken any more: each was seen again,
    // removed by the owner, or its variant archived. The caller saves.
    internal async Task CloseNotFoundNoticeAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        if (await listingRules.JudgeableVariantLinks(tenantId, connectionId).AnyAsync(x => x.HealthStatus == MarketplaceVariantLinkHealth.NotFound, cancellationToken)) return;
        await new IssueRecorder(db).ResolveAsync(tenantId, NotFoundNoticeKey(connectionId), timeProvider.GetUtcNow(), cancellationToken);
    }

    private static string NotFoundNoticeKey(Guid connectionId) => $"variant-link-not-found:{connectionId}";

    internal static string MarketplacePlatformName(string? platformCode) => MarketplaceDisplayNames.Of(platformCode) ?? platformCode ?? "Pazaryeri";

    // Every link the import read keeps the marketplace's own barcode and stock code, whichever code paired it with
    // the panel variant: price, stock and order reads address the marketplace by them, not by the panel's codes.
    // onlyAdded: only the links this batch made (a new-only or focused price/stock run leaves the panel's links as they were).
    internal async Task RecordVariantLinkCodes(Guid tenantId, Guid connectionId, IReadOnlyList<RemoteCatalogProduct> snapshots, CancellationToken cancellationToken, bool onlyAdded = false)
    {
        var remotes = new Dictionary<string, RemoteCatalogVariant>(StringComparer.Ordinal);
        foreach (var remote in snapshots.SelectMany(snapshot => snapshot.Variants))
            if (Short(remote.ExternalVariantId, 256) is { Length: > 0 } externalId) remotes.TryAdd(externalId, remote);
        if (remotes.Count == 0) return;
        var externalIds = remotes.Keys.ToArray();
        var links = onlyAdded
            ? []
            : await db.MarketplaceVariantLinks.Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && externalIds.Contains(x.ExternalId)).ToListAsync(cancellationToken);
        links.AddRange(db.MarketplaceVariantLinks.Local.Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && remotes.ContainsKey(x.ExternalId) && !links.Contains(x)
            && (!onlyAdded || db.Entry(x).State == EntityState.Added)));
        var handedBack = new HashSet<Guid>();
        foreach (var link in links)
        {
            // A link the mapping of this batch re-keyed in memory (an old id replaced by the variant's code) is loaded
            // by its stored id but carries the new one; it is not a remote read here.
            if (!remotes.TryGetValue(link.ExternalId, out var remote)) continue;
            // The import read this code from the marketplace, so it holds there: a link made in this batch starts seen.
            var wasBroken = link.HealthStatus is not null;
            MarketplaceVariantLinkHealth.MarkSeen(link, timeProvider.GetUtcNow());
            var barcode = string.IsNullOrWhiteSpace(remote.Barcode) ? null : Short(remote.Barcode.Trim(), 160);
            var sku = string.IsNullOrWhiteSpace(remote.Sku) ? null : Short(remote.Sku.Trim(), 160);
            // Who keeps the stock (n11depom, Hepsiburada fulfilment) is taken only from an answer that says it.
            var fulfilled = remote.FulfilledByMarketplace ?? link.FulfilledByMarketplace;
            if (link.ExternalBarcode == barcode && link.ExternalSku == sku && link.FulfilledByMarketplace == fulfilled && !wasBroken) continue;
            // A variant the marketplace stops keeping stock for goes back to the seller's stock: the stock is sent again,
            // since the composer moved its mark on without sending while the marketplace kept it.
            if (link.FulfilledByMarketplace == true && fulfilled == false) handedBack.Add(link.VariantId);
            link.ExternalBarcode = barcode;
            link.ExternalSku = sku;
            link.FulfilledByMarketplace = fulfilled;
            if (db.Entry(link).State != EntityState.Added) link.BumpVersion();
        }
        if (handedBack.Count == 0) return;
        var offers = db.ChannelOffers.Local.Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && handedBack.Contains(x.VariantId)).ToList();
        var loaded = offers.Select(x => x.VariantId).ToHashSet();
        var missing = handedBack.Where(variantId => !loaded.Contains(variantId)).ToArray();
        if (missing.Length > 0)
            offers.AddRange(await db.ChannelOffers.Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && missing.Contains(x.VariantId)).ToListAsync(cancellationToken));
        foreach (var offer in offers.Where(x => x.LastStockProjectionVersion is not null))
        {
            offer.LastStockProjectionVersion = null;
            if (db.Entry(offer).State != EntityState.Added) offer.BumpVersion();
        }
    }

}
