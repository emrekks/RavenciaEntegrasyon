using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Hepsiburada;
using Microsoft.EntityFrameworkCore;
using static MarketplaceHub.Infrastructure.Persistence.PriceInventoryComposer;

namespace MarketplaceHub.Infrastructure.Persistence;

// The Trendyol, Hepsiburada and Shopify price and stock build (split out of PriceInventoryComposer, TrendyolWriteComposers.cs,
// 19 Dec 2026): the rows read for the scope, each judged by StandardLine in the order read, then the settled marks and the
// request. Statements, clock reads, lines and refusals are those the composer ran (the price/stock goldens pin them); the
// composer builds one per instance (PriceInventoryComposer.Standard) and keeps the state a build hands back (composer.).
internal sealed class StandardPriceInventoryBuild(PriceInventoryComposer composer, AppDbContext db, OfferWriteObservations? observations)
{
    // What a Trendyol, Hepsiburada or Shopify build is asked for.
    internal sealed record StandardScope(string PlatformCode, string ExternalStoreId, Guid TenantId, Guid ConnectionId, Guid? VariantId, Guid[]? ProductScope,
        bool VariantScoped, bool Automatic, List<InvalidPriceInventoryOffer> Invalid, bool HoldPrice, bool HoldStock, Guid[]? Resend);

    // The rows a Trendyol, Hepsiburada or Shopify build judges, and the stock codes of those without a MAIN stock row.
    private sealed record StandardRows(List<GenericPriceInventoryRow> Rows, List<string> MissingInventory);

    // What every row of a Trendyol, Hepsiburada or Shopify build is judged with, and the lines and settled offers it gathers.
    private sealed record StandardRowContext(StandardScope Scope, bool IsHepsiburada, bool IsTrendyol, IReadOnlyDictionary<Guid, CardPanelPrice> Cards,
        Dictionary<Guid, string> RefusedPrices, OfferWriteModelDecider Model, List<PriceInventoryPushLine> Lines, List<SettledOffer> Settled, IReadOnlySet<Guid> UnsendableCodes);

    // Trendyol, Hepsiburada and Shopify: the rows to send (ReadStandardRowsAsync), each judged by StandardLine in the order read,
    // then the settled marks and the request.
    internal async Task<ServiceResult<PriceInventoryDraft>> BuildStandardAsync(StandardScope scope, CancellationToken cancellationToken)
    {
        var (tenantId, connectionId, variantScoped) = (scope.TenantId, scope.ConnectionId, scope.VariantScoped);
        var force = scope.Resend is not null;
        var connection = new { scope.PlatformCode, scope.ExternalStoreId };
        var (isHepsiburada, isTrendyol) = (string.Equals(connection.PlatformCode, PlatformCodes.Hepsiburada, StringComparison.OrdinalIgnoreCase), string.Equals(connection.PlatformCode, PlatformCodes.Trendyol, StringComparison.OrdinalIgnoreCase));
        // Shopify addresses a variant by its own id (the link id an import stored); the barcode is only the fallback
        // for a variant published from the panel and never imported.
        var isShopify = string.Equals(connection.PlatformCode, PlatformCodes.Shopify, StringComparison.OrdinalIgnoreCase);
        var read = await ReadStandardRowsAsync(scope, isHepsiburada, isShopify, cancellationToken);
        if (read.Stops) return read.Answer;
        var (rows, missingInventory) = read.Value;

        var lines = new List<PriceInventoryPushLine>();
        var settled = new List<SettledOffer>();
        var cards = await composer.CardPanelPricesAsync(tenantId, rows.Select(row => row.Variant.ProductId), cancellationToken);
        // Owner decision of 27 Nov 2026 (TrendyolPriceRefusal): a Trendyol row whose price Trendyol refused goes with its
        // stock alone while the price to send is the refused one; a send from the panel for that one variant still tries it.
        var refusedPrices = isTrendyol && !variantScoped ? await TrendyolPriceRefusal.OpenMarksAsync(db, tenantId, connectionId, cancellationToken) : [];
        var model = await OfferWriteModelDecider.ForBuildAsync(db, observations, tenantId, connectionId, connection.PlatformCode, rows.Select(row => (row.Offer, row.Inventory)), OfferWriteModelDecider.MarksCurrent, composer, cancellationToken);
        var unsendableCodes = isHepsiburada ? HepsiburadaUnsendableCodes([.. rows.Select(row => (row.Variant.Id, row.MerchantSku, row.HepsiburadaSku))]) : [];
        var context = new StandardRowContext(scope, isHepsiburada, isTrendyol, cards, refusedPrices, model, lines, settled, unsendableCodes);
        foreach (var row in rows)
        {
            var judged = StandardLine(context, row);
            if (judged.Flow == BuildFlow.Stop) return judged.Result!;
        }
        observations?.Decided(lines, settled.Select(x => x.OfferId));
        if (!force) await composer.SettleAsync(tenantId, settled, cancellationToken);
        if (lines.Count == 0) return NoChanges(missingInventory);
        // Dirty filtering must happen before the provider batch limit. A large
        // catalog with only a few changed offers is a valid request, while a
        // larger dirty set is drained deterministically in follow-up passes.
        lines = lines.Take(isHepsiburada ? HepsiburadaHttpClient.MaxInventoryUploadItems : MaximumBatchSize).ToList();
        var payload = isHepsiburada
            ? HepsiburadaPayload(connection.ExternalStoreId, lines)
            : isShopify
                ? ShopifyPayload(lines)
                : TrendyolPayload(lines);
        return ServiceResult<PriceInventoryDraft>.Ok(new(Hash(payload), payload, lines) { MissingInventorySkus = missingInventory });
    }

    // The rows of a Trendyol, Hepsiburada or Shopify build: the variants published from the panel (LIVE listing rows), then the
    // imported ones without listing rows. Stop: nothing to send (every code skipped by its health, no live offer, no stock row).
    private async Task<StageOutcome<ServiceResult<PriceInventoryDraft>, StandardRows>> ReadStandardRowsAsync(StandardScope scope, bool isHepsiburada, bool isShopify, CancellationToken cancellationToken)
    {
        var (tenantId, connectionId, variantId, productScope, variantScoped, resend) = (scope.TenantId, scope.ConnectionId, scope.VariantId, scope.ProductScope, scope.VariantScoped, scope.Resend);
        var published = await (from offer in db.ChannelOffers.AsNoTracking()
                               join variant in db.ProductVariants.AsNoTracking() on new { offer.TenantId, offer.VariantId } equals new { variant.TenantId, VariantId = variant.Id }
                               join listingState in db.MarketplaceListingStates.AsNoTracking() on new { offer.TenantId, offer.ConnectionId, offer.VariantId } equals new { listingState.TenantId, listingState.ConnectionId, listingState.VariantId }
                               join profile in db.ChannelListingProfiles.AsNoTracking() on new { offer.TenantId, offer.ConnectionId, ProductId = variant.ProductId } equals new { profile.TenantId, profile.ConnectionId, profile.ProductId }
                               join listingVariant in db.ChannelListingVariants.AsNoTracking() on new
                               {
                                   profile.TenantId,
                                   ProfileId = profile.Id,
                                   VariantId = variant.Id
                               } equals new { listingVariant.TenantId, listingVariant.ProfileId, listingVariant.VariantId }
                               join remoteLink in db.MarketplaceVariantLinks.AsNoTracking().Where(link => link.TenantId == tenantId && link.ConnectionId == connectionId)
                                   on new { offer.TenantId, offer.ConnectionId, offer.VariantId } equals new { remoteLink.TenantId, remoteLink.ConnectionId, remoteLink.VariantId } into remoteLinks
                               from remoteLink in remoteLinks.DefaultIfEmpty()
                               join inventory in db.InventoryItems.AsNoTracking().Where(x => x.LocationCode == "MAIN") on new { offer.TenantId, offer.VariantId } equals new { inventory.TenantId, inventory.VariantId } into inventories
                               from inventory in inventories.DefaultIfEmpty()
                               where offer.TenantId == tenantId && offer.ConnectionId == connectionId && offer.Status == "ACTIVE" && listingState.ActualStatus == "LIVE" && listingVariant.ExternalBarcode != null
                                    && (variantId == null || offer.VariantId == variantId)
                                    && (productScope == null || productScope.Contains(variant.ProductId))
                                    && (resend == null || resend.Contains(offer.VariantId))
                               orderby variant.Id
                               select new { Offer = offer, Variant = variant, Inventory = inventory, ListingBarcode = listingVariant.ExternalBarcode!, ListingSku = listingVariant.ExternalSku, Link = remoteLink }).ToListAsync(cancellationToken);
        // A published variant goes by the codes the marketplace holds when its import read them (the seller may have
        // changed them there), else by the codes it was published with. Codes the marketplace confirmed (read back
        // by an import) need not equal the panel's.
        // A link the marketplace refused twice as an unknown code is left out of a bulk or product send: it would only
        // be refused again. A send for that one variant still goes; a code a scan missed is still sent.
        // A code the marketplace no longer knows (NOT_FOUND) gets no send at all, a variant-scoped one included.
        // A Hepsiburada product waiting for its listing ("onay bekliyor") is named, so the send says why it got nothing.
        composer.listingPending.AddRange(published.Where(row => row.Link?.HealthStatus == MarketplaceVariantLinkHealth.ListingPending).Select(row => row.Variant.Sku));
        // Owner, 20 and 21 Dec 2026 (ListingSendHold): a listing the link last read as closed under which the marketplace refuses every
        // write (Trendyol's blacklist) or, on a marketplace that sends only confirmed links (Trendyol), a variant without a confirmed
        // link, one the marketplace no longer knows or one archived there gets no send at all, one for the variant alone included;
        // the build names it with its reason, so a send from the panel says why. Asked before the link health below, so a removed or
        // not-found Trendyol link is named too. A link without a read sale state is unknown and goes as before.
        bool SaleClosed(MarketplaceVariantLink? link, ProductVariant variant)
        {
            if (ListingSendHold.Reason(scope.PlatformCode, link, composer.saleOpening) is not { } reason) return false;
            composer.saleClosed.Add((variant.Id, variant.Sku, reason, link?.LastSeenAt));
            return true;
        }
        var skippedByHealth = published.RemoveAll(row => SaleClosed(row.Link, row.Variant));
        skippedByHealth += published.RemoveAll(row => row.Link is not null && MarketplaceVariantLinkHealth.SkipsPush(row.Link.HealthStatus, variantScoped));
        var rows = published.Select(row => new GenericPriceInventoryRow(row.Offer, row.Variant, row.Inventory,
                isHepsiburada ? row.ListingBarcode : row.Link?.ExternalBarcode ?? row.ListingBarcode,
                row.Link?.ExternalSku ?? row.ListingSku, row.Link?.ExternalId, row.Link?.ExternalSku is not null,
                isShopify ? MarketplaceVariantLinkHealth.RemoteVariantId(row.Link?.ExternalId) : null, row.Link?.FulfilledByMarketplace))
            .ToList();
        // An imported variant has no listing rows: it goes by the marketplace codes its link carries. The listing rows the
        // panel made for a matched product (ImportedListingProfiles) do not change that until a status check reads it live.
        var publishedVariantIds = published.Select(row => row.Variant.Id).ToHashSet();
        var listedVariantIds = await (from profile in db.ChannelListingProfiles.AsNoTracking()
                                      join listingVariant in db.ChannelListingVariants.AsNoTracking() on new { profile.TenantId, ProfileId = profile.Id } equals new { listingVariant.TenantId, listingVariant.ProfileId }
                                      where profile.TenantId == tenantId && profile.ConnectionId == connectionId && (profile.Source == null || profile.Source != ChannelListingProfileSource.MarketplaceImport)
                                      select listingVariant.VariantId).Distinct().ToListAsync(cancellationToken);
        var imported = await (from offer in db.ChannelOffers.AsNoTracking()
                              join variant in db.ProductVariants.AsNoTracking() on new { offer.TenantId, offer.VariantId } equals new { variant.TenantId, VariantId = variant.Id }
                              join link in db.MarketplaceVariantLinks.AsNoTracking() on new { offer.TenantId, offer.ConnectionId, offer.VariantId } equals new { link.TenantId, link.ConnectionId, link.VariantId }
                              join inventory in db.InventoryItems.AsNoTracking().Where(x => x.LocationCode == "MAIN") on new { offer.TenantId, offer.VariantId } equals new { inventory.TenantId, inventory.VariantId } into inventories
                              from inventory in inventories.DefaultIfEmpty()
                              where offer.TenantId == tenantId && offer.ConnectionId == connectionId && offer.Status == "ACTIVE"
                                   && (isHepsiburada ? link.ExternalSku != null : isShopify || link.ExternalBarcode != null)
                                   && (variantId == null || offer.VariantId == variantId)
                                   && (productScope == null || productScope.Contains(variant.ProductId))
                                   && (resend == null || resend.Contains(offer.VariantId))
                              orderby variant.Id
                              select new { Offer = offer, Variant = variant, Inventory = inventory, Link = link }).ToListAsync(cancellationToken);
        foreach (var row in imported.Where(row => !publishedVariantIds.Contains(row.Variant.Id) && !listedVariantIds.Contains(row.Variant.Id)))
        {
            // Hepsiburada needs the hbSku beside the merchant SKU; a link that holds the merchant SKU instead stays out.
            if (isHepsiburada && !HepsiburadaStageCertificationPolicy.LooksLikeHepsiburadaSku(row.Link.ExternalId)) continue;
            if (row.Link.HealthStatus == MarketplaceVariantLinkHealth.ListingPending) composer.listingPending.Add(row.Variant.Sku);
            if (SaleClosed(row.Link, row.Variant) || MarketplaceVariantLinkHealth.SkipsPush(row.Link.HealthStatus, variantScoped)) { skippedByHealth++; continue; }
            rows.Add(new(row.Offer, row.Variant, row.Inventory, row.Link.ExternalBarcode ?? (isShopify ? row.Link.ExternalId : row.Link.ExternalSku!), row.Link.ExternalSku, row.Link.ExternalId, true,
                isShopify ? row.Link.ExternalId : null, row.Link.FulfilledByMarketplace));
        }
        if (rows.Count == 0 && skippedByHealth > 0) return StageOutcome.Stop(NoChanges([]));
        if (rows.Count == 0)
            return StageOutcome.Stop(ServiceResult<PriceInventoryDraft>.Fail("LIVE_OFFER_REQUIRED", "Fiyat-stok gönderimi için LIVE eşleşmiş ya da pazar yerinden çekilmiş varyant ve ACTIVE teklif gerekir.", 422));
        var missingInventory = composer.WithoutStock(rows.Where(row => row.Inventory is null).Select(row => row.Variant.Sku));
        if (missingInventory.Count == rows.Count) return StageOutcome.Stop(MissingInventory(missingInventory));
        return StageOutcome.Continue(new StandardRows(rows, missingInventory));
    }

    // Hepsiburada's upload takes codes without a space, each once (HepsiburadaHttpClient.ValidPriceInventoryPayload), and is refused whole for
    // one that breaks it: 499 sound listings stopped with it (scan 1 Jan 2027). Both of two listings with one code stay out: which one the
    // upload would write is not known.
    internal static HashSet<Guid> HepsiburadaUnsendableCodes(IReadOnlyCollection<(Guid VariantId, string? MerchantSku, string? HepsiburadaSku)> rows)
    {
        static IEnumerable<Guid> Repeated(IEnumerable<(Guid VariantId, string? Code)> codes) => codes.Where(row => !string.IsNullOrWhiteSpace(row.Code))
            .GroupBy(row => row.Code!.Trim(), StringComparer.OrdinalIgnoreCase).Where(group => group.Key.Any(char.IsWhiteSpace) || group.Count() > 1).SelectMany(group => group.Select(row => row.VariantId));
        return [.. Repeated(rows.Select(row => (row.VariantId, row.MerchantSku))), .. Repeated(rows.Select(row => (row.VariantId, row.HepsiburadaSku)))];
    }

    // One row of a Trendyol, Hepsiburada or Shopify build: a line added, the row settled or left out (Skip), or the build refused
    // (Stop, a send from the panel only).
    private BuildStep StandardLine(StandardRowContext context, GenericPriceInventoryRow row)
    {
        var (scope, isHepsiburada, isTrendyol, cards, refusedPrices, model, lines, settled) = (context.Scope, context.IsHepsiburada, context.IsTrendyol, context.Cards, context.RefusedPrices, context.Model, context.Lines, context.Settled);
        var (automatic, invalid, holdPrice, holdStock) = (scope.Automatic, scope.Invalid, scope.HoldPrice, scope.HoldStock);
        var force = scope.Resend is not null;
        var connection = new { scope.PlatformCode };
        if (row.Inventory is not { } inventory) return BuildStep.Skip;
        var salePrice = OutboundSalePrice(row.Offer);
        var listPrice = OutboundListPrice(row.Offer);
        // Trendyol's 0 TL rule (owner, 18 Nov 2026: "0 TL'liler fiyatsız kalsın") is judged on the price in force: an offer
        // stored at 0 with a saved panel price goes at the panel price; without a price in force it stays out as before.
        // Hepsiburada and Shopify take the stock alone (below). The values come from the one source (OfferDesiredValues).
        var desired = OfferDesiredValues.Standard(connection.PlatformCode, row.Offer, row.Variant, cards, inventory, row.FulfilledByMarketplace);
        var (sendList, sendSale, priceKnown) = (desired.ListPrice, desired.SalePrice, desired.PriceKnown);
        if (StandardOfferRefused(connection.PlatformCode, row.Offer, row.Variant, cards))
        {
            if (Refuse(automatic, invalid, row.Variant.Id, row.Variant.Sku, "CHANNEL_OFFER_INVALID", $"'{row.Variant.Sku}' için TRY ve listPrice >= salePrice > 0 kuralı gerekir.") is { } refused) return BuildStep.Stop(refused);
            return BuildStep.Skip;
        }
        // The merchant SKU is the panel SKU unless Hepsiburada itself reported it (an import read it back).
        if (isHepsiburada && (string.IsNullOrWhiteSpace(row.MerchantSku) || !row.MarketplaceCodes && !string.Equals(row.MerchantSku, row.Variant.Sku, StringComparison.Ordinal) || string.IsNullOrWhiteSpace(row.HepsiburadaSku)))
        {
            if (Refuse(automatic, invalid, row.Variant.Id, row.Variant.Sku, "HEPSIBURADA_LISTING_LINK_REQUIRED", $"'{row.Variant.Sku}' için doğrulanmış Hepsiburada SKU ve satıcı stok kodu eşleştirmesi gerekir.", 409) is { } refused)
                return BuildStep.Stop(refused);
            return BuildStep.Skip;
        }
        if (context.UnsendableCodes.Contains(row.Variant.Id))
        {
            if (Refuse(automatic, invalid, row.Variant.Id, row.Variant.Sku, "HEPSIBURADA_LISTING_CODE_INVALID",
                $"'{row.Variant.Sku}' varyantının Hepsiburada'daki satıcı stok kodunda boşluk var ya da aynı kod başka bir ilanda da kullanılıyor; fiyatı ve stoğu gönderilmedi. Kodu Hepsiburada'da düzeltin.", 409) is { } refused)
                return BuildStep.Stop(refused);
            return BuildStep.Skip;
        }
        var quantity = desired.Quantity;
        // The marks stay the stored offer's (decision B, the baseline, the reconcile scan): a panel price change alone
        // queues nothing; it goes with the variant's next stock or price send.
        var priceHash = StandardPriceHash(listPrice, salePrice, row.Offer.PriceVersion);
        observations?.Desired(row.Offer, row.Barcode.Trim(), desired, inventory.ProjectionVersion, priceHash);
        if (!force && !model.LineDue(row.Offer, row.Barcode.Trim(), desired, !(row.Offer.LastPriceHash == priceHash && row.Offer.LastStockProjectionVersion == inventory.ProjectionVersion), isTrendyol)) return BuildStep.Skip;
        var barcode = row.Barcode.Trim();
        var quantityOmitted = false;
        var priceOmitted = false;
        var priceRefused = false;
        if (isTrendyol)
        {
            // Owner rule of 18 Nov 2026: the price in force goes with every stock line, even when it equals the value
            // Trendyol last confirmed: the marketplace's value may have been changed outside the panel (a campaign set
            // by hand), and the panel is the source. Only the stock keeps the "what differs from the confirmed value"
            // rule; a price change without a stock change still goes only when it differs.
            // A resend carries the stock (with HoldStock, "Fiyat": the price) whatever the marks and the last confirmed value say.
            var fields = force ? new PriceInventorySendPolicy.SentFields(true, holdStock) : model.TrendyolFields(row.Offer, barcode, desired, priceHash, inventory.ProjectionVersion);
            // A stock held back ("Platformlarda Güncelle" with the price only) carries no price along with it.
            var price = priceKnown && (fields.Price || fields.Quantity && !holdStock);
            // The one exception (27 Nov 2026): the price Trendyol refused stays out while it is still the price to send;
            // it is held, not settled, so its mark keeps saying the price was not taken.
            priceRefused = price && refusedPrices.TryGetValue(row.Variant.Id, out var refused)
                && refused == TrendyolPriceRefusal.Fingerprint(barcode, priceHash, sendSale, sendList);
            if (priceRefused) price = false;
            if (!fields.Quantity && !price)
            {
                // A refused price with no stock change has nothing to send; nothing is settled.
                if (!priceRefused && !model.HoldsBack(row.Offer.Id)) settled.Add(new(row.Offer.Id, row.Offer.Version, priceHash, inventory.ProjectionVersion));
                return BuildStep.Skip;
            }
            quantityOmitted = !fields.Quantity;
            priceOmitted = !price;
        }
        else if (isHepsiburada && row.FulfilledByMarketplace == true)
        {
            // A resend of the stock has nothing to send for a listing whose stock Hepsiburada keeps. A nightly DIFF run's
            // batch (K-1, composer.resendFulfilledPrice) sends its price alone, whatever the price mark says (the read found it
            // different); without a price in force there is nothing to send.
            if (force)
            {
                if (!composer.resendFulfilledPrice || !priceKnown) return BuildStep.Skip;
            }
            // A listing Hepsiburada fulfils (isFulfilledByHB) keeps its stock at Hepsiburada: only the price goes, and a
            // stock change alone has nothing to send.
            else if (row.Offer.LastPriceHash == priceHash || !priceKnown) { settled.Add(new(row.Offer.Id, row.Offer.Version, priceHash, inventory.ProjectionVersion)); return BuildStep.Skip; }
            quantityOmitted = true;
        }
        // Hepsiburada and Shopify (owner rule of 18 Nov 2026): the stock goes with the price in force, one request
        // (Hepsiburada's listing upload takes both; Shopify writes the price then the stock in the same job, a cut
        // after the price leaving the line PRICE_ONLY_APPLIED to be sent again). No price in force: the stock alone.
        else priceOmitted = !priceKnown;
        // A part the user did not pick is held: left out of the request and not settled, so it still goes later.
        // A refused price is held the same way: not recorded as sent when the stock-only line is accepted.
        var priceHeld = (holdPrice || composer.heldPrices.Contains(row.Variant.Id)) && !priceOmitted || priceRefused;
        var stockHeld = holdStock && !quantityOmitted;
        if (priceHeld) priceOmitted = true;
        if (stockHeld) quantityOmitted = true;
        if (priceOmitted && quantityOmitted) return BuildStep.Skip;
        lines.Add(new(row.Variant.Id, row.Offer.Id, barcode, quantity, sendList, sendSale, "TRY", inventory.ProjectionVersion,
            row.Offer.PriceVersion, priceHash, row.MerchantSku?.Trim(), row.HepsiburadaSku?.Trim(), row.ExternalVariantId?.Trim(),
            quantityOmitted, priceOmitted, row.Offer.SafetyStock, priceHeld, stockHeld,
            quantityOmitted ? null : priceRefused ? TrendyolPriceRefusal.StockOnlyNote : !priceKnown ? PriceNotSentNote(row.Offer, row.Variant, cards) : null));
        return BuildStep.Continue;
    }

    private sealed record GenericPriceInventoryRow(ChannelOffer Offer, ProductVariant Variant, InventoryItem? Inventory, string Barcode,
        string? MerchantSku, string? HepsiburadaSku, bool MarketplaceCodes, string? ExternalVariantId = null, bool? FulfilledByMarketplace = null);
}
