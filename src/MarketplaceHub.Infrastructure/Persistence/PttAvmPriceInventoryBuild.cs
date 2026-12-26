using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.PttAvm;
using Microsoft.EntityFrameworkCore;
using static MarketplaceHub.Infrastructure.Persistence.PriceInventoryComposer;

namespace MarketplaceHub.Infrastructure.Persistence;

// The PTT AVM price and stock build (split out of PriceInventoryComposer, TrendyolWriteComposers.cs, 19 Dec 2026): the partial
// send state, the scope, the rows and product codes, and each product priced and judged into the request. Statements, clock
// reads, lines and refusals are those the composer ran (PriceInventoryComposerBuildGoldenPostgreSqlTests pins them); the
// composer builds one per instance (PriceInventoryComposer.PttAvm) and keeps the state a build hands back (composer.).
internal sealed class PttAvmPriceInventoryBuild(PriceInventoryComposer composer, AppDbContext db, OfferWriteObservations? observations, TimeProvider? timeProvider)
{
    // PTT AVM has no listing profile in the panel either: an offer is sent when its variant is linked to PTT AVM.
    // Price (VAT inclusive, with the model's VAT rate when PTT AVM accepts it) and stock go in one request; PTT AVM
    // has no separate list price. A product without variants goes by its own code with its stock. A product with
    // variants goes by its PTT AVM barcode (the model code the mapping keeps on the product link) with the variants
    // that changed, each named by its colour and size: the product price is the lowest variant price and each variant
    // carries its difference, so a send carrying prices carries every variant (a variant left out could be repriced).
    // Owner, 2 Dec 2026: an automatic stock send (an order, a stock edit) of a product whose every variant PTT AVM last
    // confirmed at the price in force under the same code carries only the variants whose stock changed, without any price
    // (PttAvmPartialVariantPolicy), as many products per request as the policy allows; a send from the panel, the catch-up
    // scan (partialOnly empty), a resend, a full reconciliation and any price change go whole, as does every send of a
    // connection whose partial sends were found unsafe.
    internal async Task<ServiceResult<PriceInventoryDraft>> BuildPttAvmAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken,
        Guid? variantId, Guid? productId, bool variantScoped, bool automatic, List<InvalidPriceInventoryOffer> invalid, Guid[]? resend,
        bool resendRideAlong, IReadOnlyCollection<string>? partialOnly)
    {
        var partial = await PttAvmPartialSendAsync(tenantId, connectionId, automatic, resend, partialOnly, cancellationToken);
        var scoped = await PttAvmScopeAsync(tenantId, variantId, productId, resend, cancellationToken);
        if (scoped.Stops) return scoped.Answer;
        var read = await ReadPttAvmRowsAsync(tenantId, connectionId, scoped.Value.ProductIds, variantScoped, cancellationToken);
        if (read.Stops) return read.Answer;
        var (rows, missingInventory) = (read.Value.Rows, read.Value.MissingInventory);
        var productIds = rows.Select(row => row.Variant.ProductId).Distinct().ToArray();
        var codes = await PttAvmProductCodesAsync(tenantId, connectionId, rows, productIds, cancellationToken);
        var items = new List<PttAvmPriceInventoryRules.Item>();
        var lines = new List<PriceInventoryPushLine>();
        var sentBarcodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cards = await composer.CardPanelPricesAsync(tenantId, rows.Select(row => row.Variant.ProductId), cancellationToken);
        var resendDrafts = resend is null ? [] : (await db.Products.AsNoTracking()
                .Where(x => x.TenantId == tenantId && productIds.Contains(x.Id) && x.Status == ProductStatus.Draft)
                .Select(x => x.Id).ToListAsync(cancellationToken))
            .ToHashSet();
        var model = await OfferWriteModelDecider.ForBuildAsync(db, observations, tenantId, connectionId, PlatformCodes.PttAvm, rows.Select(row => (row.Offer, row.Inventory)),
            (offer, inventory) => offer.LastPriceHash == PttAvmPriceHash(offer) && offer.LastStockProjectionVersion == inventory.ProjectionVersion, composer, cancellationToken);
        var context = new PttAvmContext(automatic, invalid, resend, resendRideAlong, partialOnly, partial, cards, resendDrafts, model, items, lines, sentBarcodes);
        foreach (var group in rows.Where(row => row.Inventory is not null).GroupBy(row => codes.Of(row.Variant.ProductId, row.Variant.ModelCode) ?? $"panel:{row.Variant.ProductId:N}"))
        {
            var product = PttAvmProduct(context, group);
            if (product.Flow == BuildFlow.Stop) return product.Result!;
            if (product.Flow == BuildFlow.Skip) continue;
            if (items.Count >= PttAvmPriceInventoryRules.MaxItemsPerRequest) break;
        }
        observations?.Decided(lines, [], composer.firstPricesHeld);
        if (items.Count == 0) return NoChanges(missingInventory);
        var payload = PttAvmPriceInventoryRules.Payload(items);
        return ServiceResult<PriceInventoryDraft>
            .Ok(new(Hash(payload), payload, lines)
            {
                MissingInventorySkus = missingInventory,
                PttAvmPartial = partial.Products.Count > 0
                ? partial.Products : null,
                PttAvmMixedPrices = partial.MixedPrices.Count > 0 ? partial.MixedPrices : null
            });
    }

    // The connection's partial-send state for one PTT AVM build (PttAvmPartialVariantPolicy), with the products the build sends
    // partially and those it sent whole because their variants are priced apart.
    private sealed record PttAvmPartialSend(PttAvmPartialVariantState Counters, bool Allowed, int Limit)
    {
        public List<PttAvmPartialProduct> Products { get; } = [];
        public List<string> MixedPrices { get; } = [];
    }

    // One PTT AVM row: the offer, its variant and MAIN stock row (if any), and its link's code and health.
    private sealed record PttAvmRow(ChannelOffer Offer, ProductVariant Variant, InventoryItem? Inventory, string Code, string? Health, string? OwnOptions);

    private sealed record PttAvmRows(List<PttAvmRow> Rows, List<string> MissingInventory);

    // One variant of a PTT AVM product, priced: its line, VAT rate, whether its price or anything is due, its colour and size, and
    // whether PTT AVM last confirmed its price in force under the same code (with the quantity it confirmed then).
    private readonly record struct PttAvmPricedVariant(PriceInventoryPushLine Line, decimal? VatRate, bool PriceChanged, bool Changed, string? OptionSignature,
        bool PriceConfirmed, decimal? LastSentQuantity);

    private sealed record PttAvmPricedProduct(List<PttAvmPricedVariant> Priced, bool ProductRefused, List<string> RefusedSkus);

    // What every product of a PTT AVM build is judged with, and the items, lines and codes it gathers.
    private sealed record PttAvmContext(bool Automatic, List<InvalidPriceInventoryOffer> Invalid, Guid[]? Resend, bool ResendRideAlong,
        IReadOnlyCollection<string>? PartialOnly, PttAvmPartialSend Partial, IReadOnlyDictionary<Guid, CardPanelPrice> Cards, HashSet<Guid> ResendDrafts,
        OfferWriteModelDecider Model, List<PttAvmPriceInventoryRules.Item> Items, List<PriceInventoryPushLine> Lines, HashSet<string> SentBarcodes);

    // The PTT AVM product code each panel product goes by: its own product link, else its model's link (Model Kaydı Faz 2),
    // else the model code of a linked product.
    private sealed record PttAvmProductCodes(Dictionary<Guid, string> ProductCodes, Dictionary<Guid, Guid> FamilyOf, Dictionary<Guid, string> CodeByFamily,
        HashSet<string> CodesByModel)
    {
        public string? Of(Guid productId, string? modelCode) =>
            ProductCodes.TryGetValue(productId, out var code) ? code
            : FamilyOf.TryGetValue(productId, out var family) && CodeByFamily.TryGetValue(family, out var modelLinkCode) ? modelLinkCode
            : modelCode is not null && CodesByModel.Contains(modelCode) ? modelCode.Trim() : null;
    }

    private async Task<PttAvmPartialSend> PttAvmPartialSendAsync(Guid tenantId, Guid connectionId, bool automatic, Guid[]? resend, IReadOnlyCollection<string>? partialOnly,
        CancellationToken cancellationToken)
    {
        // The connection's partial-send state: found unsafe (for good), paused after unproven checks, products sent whole.
        var partialState = await db.SyncCursors.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == PttAvmPartialVariantPolicy.StateResource)
            .Select(x => new { x.OpaqueCursor, x.LastErrorAt })
            .SingleOrDefaultAsync(cancellationToken);
        var partialCounters = PttAvmPartialVariantState.Parse(partialState?.OpaqueCursor);
        var partialAllowed = automatic && resend is null && partialState?.LastErrorAt is null && PttAvmPartialVariantPolicy.PartialAllowed(partialCounters, (timeProvider ?? TimeProvider.System).GetUtcNow());
        // Review of 2 Dec 2026: one product per request during the trial, then a few, each checked (PttAvmPartialVariantPolicy);
        // a job names the only products it may still carry partially (none: the catch-up scan, a request that fell back).
        var partialLimit = partialOnly is null ? PttAvmPartialVariantPolicy.PartialLimit(partialCounters) : partialOnly.Count;
        return new(partialCounters, partialAllowed, partialLimit);
    }

    // The products a PTT AVM build reads, held in a struct so a null ProductIds (the whole connection) is a value the stage goes on with.
    private readonly record struct PttAvmScope(Guid[]? ProductIds);

    // The panel products a PTT AVM build reads (null: the whole connection). Stop: the variant to send is not known.
    private async Task<StageOutcome<ServiceResult<PriceInventoryDraft>, PttAvmScope>> PttAvmScopeAsync(Guid tenantId, Guid? variantId, Guid? productId, Guid[]? resend, CancellationToken cancellationToken)
    {
        // One variant is priced against its whole product, so a single-variant send reads the product's offers.
        if (variantId is { } onlyVariant)
        {
            productId = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == onlyVariant).Select(x => (Guid?)x.ProductId).SingleOrDefaultAsync(cancellationToken);
            if (productId is null)
                return StageOutcome.Stop(ServiceResult<PriceInventoryDraft>.Fail("LIVE_OFFER_REQUIRED", "PttAVM fiyat-stok gönderimi için PttAVM'ye bağlı varyant ve ACTIVE PttAVM teklifi gerekir.", 422));
        }
        // A product send covers its model's other panel products (one per colour) too: they are one PTT AVM product.
        Guid[]? scope = null;
        // A resend reads the products of its variants with the same widening: a PTT AVM product goes with all its variants.
        if (resend is not null)
        {
            var resendProducts = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId && resend.Contains(x.Id)).Select(x => x.ProductId).Distinct().ToArrayAsync(cancellationToken);
            var resendModels = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId && resendProducts.Contains(x.ProductId) && x.ModelCode != null).Select(x => x.ModelCode!).Distinct().ToListAsync(cancellationToken);
            scope = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId && x.ModelCode != null && resendModels.Contains(x.ModelCode)).Select(x => x.ProductId).Distinct().ToArrayAsync(cancellationToken);
            scope = scope.Concat(resendProducts).Distinct().ToArray();
        }
        else if (productId is { } onlyProduct)
        {
            var models = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId && x.ProductId == onlyProduct && x.ModelCode != null).Select(x => x.ModelCode!).Distinct().ToListAsync(cancellationToken);
            scope = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId && x.ModelCode != null && models.Contains(x.ModelCode)).Select(x => x.ProductId).Distinct().ToArrayAsync(cancellationToken);
            scope = scope.Append(onlyProduct).Distinct().ToArray();
        }
        return StageOutcome.Continue(new PttAvmScope(scope));
    }

    // The PTT AVM rows of the scope, by product. Stop: nothing to send (every code skipped by its health, no live offer, no stock row).
    private async Task<StageOutcome<ServiceResult<PriceInventoryDraft>, PttAvmRows>> ReadPttAvmRowsAsync(Guid tenantId, Guid connectionId, Guid[]? scope, bool variantScoped, CancellationToken cancellationToken)
    {
        var rows = await (from offer in db.ChannelOffers.AsNoTracking()
                          join variant in db.ProductVariants.AsNoTracking() on new { offer.TenantId, offer.VariantId } equals new { variant.TenantId, VariantId = variant.Id }
                          join remoteLink in db.MarketplaceVariantLinks.AsNoTracking() on new { offer.TenantId, offer.ConnectionId, offer.VariantId } equals new { remoteLink.TenantId, remoteLink.ConnectionId, remoteLink.VariantId }
                          join inventory in db.InventoryItems.AsNoTracking().Where(x => x.LocationCode == "MAIN") on new { offer.TenantId, offer.VariantId } equals new { inventory.TenantId, inventory.VariantId } into inventories
                          from inventory in inventories.DefaultIfEmpty()
                          where offer.TenantId == tenantId && offer.ConnectionId == connectionId && offer.Status == "ACTIVE"
                               && (scope == null || scope.Contains(variant.ProductId))
                          orderby variant.ProductId, variant.SortOrder, variant.Id
                          select new PttAvmRow(offer, variant, inventory, remoteLink.ExternalId, remoteLink.HealthStatus, remoteLink.ExternalOptionSignature))
            .ToListAsync(cancellationToken);
        // A code PTT AVM no longer knows is left out; one twice refused stays out of product and bulk sends.
        if (rows.RemoveAll(row => MarketplaceVariantLinkHealth.SkipsPush(row.Health, variantScoped)) > 0 && rows.Count == 0) return StageOutcome.Stop(NoChanges([]));
        if (rows.Count == 0)
            return StageOutcome.Stop(ServiceResult<PriceInventoryDraft>.Fail("LIVE_OFFER_REQUIRED", "PttAVM fiyat-stok gönderimi için PttAVM'ye bağlı varyant ve ACTIVE PttAVM teklifi gerekir.", 422));
        var missingInventory = composer.WithoutStock(rows.Where(row => row.Inventory is null).Select(row => row.Variant.Sku));
        if (missingInventory.Count == rows.Count) return StageOutcome.Stop(MissingInventory(missingInventory));
        return StageOutcome.Continue(new PttAvmRows(rows, missingInventory));
    }

    private async Task<PttAvmProductCodes> PttAvmProductCodesAsync(Guid tenantId, Guid connectionId, List<PttAvmRow> rows, Guid[] productIds, CancellationToken cancellationToken)
    {
        var productCodes = (await db.MarketplaceProductLinks.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && productIds.Contains(x.ProductId) && x.ExternalCode != null)
                .Select(x => new { x.ProductId, x.ExternalCode }).ToListAsync(cancellationToken))
            // An empty code names no product, like none at all (PttAvmCreatedProductCodes): taken as a code it put every such product
            // into one request line without a barcode.
            .Where(x => !string.IsNullOrWhiteSpace(x.ExternalCode))
            .GroupBy(x => x.ProductId)
            .ToDictionary(group => group.Key, group => group.First().ExternalCode!.Trim());
        // A model the panel keeps as several products (one per colour) is one PTT AVM product, linked to one of them;
        // the other products reach its barcode through their model code (a product with variants is kept by it).
        var modelCodes = rows.Select(row => row.Variant.ModelCode).Where(code => !string.IsNullOrWhiteSpace(code)).Select(code => code!).Distinct().ToArray();
        var codesByModel = (await (from productLink in db.MarketplaceProductLinks.AsNoTracking()
                                   join variant in db.ProductVariants.AsNoTracking() on new { productLink.TenantId, productLink.ProductId } equals new { variant.TenantId, variant.ProductId }
                                   where productLink.TenantId == tenantId && productLink.ConnectionId == connectionId && productLink.ExternalCode != null
                                       && variant.ModelCode != null && modelCodes.Contains(variant.ModelCode) && variant.ModelCode == productLink.ExternalCode
                                   select variant.ModelCode)
                .Distinct()
                .ToListAsync(cancellationToken))
            .ToHashSet(StringComparer.Ordinal);
        // Model Kaydı Faz 2: a product without a link of its own reaches its model's PTT AVM product through the model link
        // an import recorded from that product's own variants (MarketplaceModelLinks.ForCardAsync), before the model-code rule.
        var familyOf = (await EffectiveCatalog.Products(db)
                .Where(x => x.TenantId == tenantId && productIds.Contains(x.Id) && x.FamilyId != null)
                .Select(x => new { x.Id, x.FamilyId }).ToListAsync(cancellationToken))
            .Where(x => !productCodes.ContainsKey(x.Id))
            .ToDictionary(x => x.Id, x => x.FamilyId!.Value);
        var codeByFamily = new Dictionary<Guid, string>();
        foreach (var familyId in familyOf.Values.Distinct())
            if (await MarketplaceModelLinks.ForCardAsync(db, tenantId, connectionId, familyId, cancellationToken) is { ExternalCode: { } familyCode } && !string.IsNullOrWhiteSpace(familyCode))
                codeByFamily[familyId] = familyCode.Trim();
        return new(productCodes, familyOf, codeByFamily, codesByModel);
    }

    // One PTT AVM product (the rows of one product code): left out (Skip: not the resend's, a sibling it may not carry, a
    // refusal, nothing due, no code), its item added (Continue), or the build refused (Stop, a send from the panel only).
    private BuildStep PttAvmProduct(PttAvmContext context, IGrouping<string, PttAvmRow> group)
    {
        var (invalid, resend, items, lines, sentBarcodes) = (context.Invalid, context.Resend, context.Items, context.Lines, context.SentBarcodes);
        if (PttAvmResendGate(context, group).Flow == BuildFlow.Skip) return BuildStep.Skip;
        var pricedProduct = PricePttAvmProduct(context, group);
        if (pricedProduct.Stops) return BuildStep.Stop(pricedProduct.Answer);
        var (priced, productRefused, refusedSkus) = (pricedProduct.Value.Priced, pricedProduct.Value.ProductRefused, pricedProduct.Value.RefusedSkus);
        // A resend names why a variant it selected did not go: a sibling of the same PTT AVM product could not be sent.
        // The refused variant's own entry holds the issue; the siblings point at it.
        if (productRefused && resend is not null)
        {
            var refusedVariant = group.First(row => row.Variant.Sku == refusedSkus[0]).Variant.Id;
            foreach (var entry in priced)
                invalid.Add(new(entry.Line.VariantId, group.First(row => row.Offer.Id == entry.Line.OfferId).Variant.Sku, "CHANNEL_OFFER_INVALID", StockResendPolicy.PttAvmSiblingRefusedMessage(refusedSkus), refusedVariant));
        }
        if (productRefused || !priced.Any(x => x.Changed)) return BuildStep.Skip;
        // The retry pass holds no PTT AVM price (owner, 3 Dec 2026): PTT AVM takes no stock without its price and leaving
        // a product out would leave its stock unsent too (oversell risk), so its products go whole with their price.
        var productCode = group.Key.StartsWith("panel:", StringComparison.Ordinal) ? null : group.Key;
        var only = priced.Count == 1 ? priced[0] : default;
        // A product without variants: PTT AVM keeps it by the variant's own code. An old option-id link
        // ("FK4530/7101") names no product; it waits for the next product mapping.
        if (priced.Count == 1 && (productCode is null ? !PttAvmVariantMapper.IsModelVariantId(only.Line.Barcode) : CatalogKeyNormalizer.SameKey(productCode, only.Line.Barcode)))
        {
            var barcode = productCode ?? only.Line.Barcode;
            if (!sentBarcodes.Add(barcode)) return BuildStep.Skip;
            items.Add(new(barcode, only.Line.SalePrice, only.VatRate, (int)only.Line.Quantity));
            lines.Add(only.Line with { ExternalVariantId = barcode });
            return BuildStep.Continue;
        }
        // A product with variants is sent by its PTT AVM barcode only; without one its change waits (nothing is settled) and is
        // never a silent success: one issue per product, on its first variant, closed by the send that carries it. A resend
        // answers every variant it selected.
        if (productCode is null)
        {
            var holder = priced[0].Line.VariantId;
            foreach (var entry in resend is null ? priced.Take(1) : priced)
                invalid.Add(new(entry.Line.VariantId, group.First(row => row.Offer.Id == entry.Line.OfferId).Variant.Sku, PriceStockOfferIssueCodes.PttAvmProductCodeMissing, StockResendPolicy.PttAvmProductCodeMissingMessage, holder));
            return BuildStep.Skip;
        }
        if (!sentBarcodes.Add(productCode)) return BuildStep.Skip;
        return PttAvmFamilyItem(context, group, priced, productCode);
    }

    // A resend sends only the PTT AVM products that hold one of its variants, each whole (with its price in force: PTT AVM takes
    // no stock without a price), whatever the marks say. Skip: a product the resend does not send.
    private static BuildStep PttAvmResendGate(PttAvmContext context, IGrouping<string, PttAvmRow> group)
    {
        var (invalid, resend, resendRideAlong, resendDrafts) = (context.Invalid, context.Resend, context.ResendRideAlong, context.ResendDrafts);
        if (resend is not null && !group.Any(row => resend.Contains(row.Variant.Id))) return BuildStep.Skip;
        // Review of 30 Nov 2026: the PTT AVM product can hold cards the owner did not select (another brand's card of the
        // same model code, a draft). A draft's variants are never sent by a resend, so such a product stays out; other
        // cards ride along only when the owner confirmed them in the window.
        if (resend is not null)
        {
            var outside = group.Where(row => !resend.Contains(row.Variant.Id)).ToList();
            var reason = outside.Any(row => resendDrafts.Contains(row.Variant.ProductId)) ? (Code: StockResendPolicy.PttAvmDraftSiblingCode, Message: StockResendPolicy.PttAvmDraftSiblingMessage)
                : outside.Count > 0 && !resendRideAlong ? (Code: StockResendPolicy.PttAvmRideAlongCode, Message: StockResendPolicy.PttAvmRideAlongMessage)
                : default;
            if (reason.Code is not null)
            {
                foreach (var row in group.Where(row => resend.Contains(row.Variant.Id))) invalid.Add(new(row.Variant.Id, row.Variant.Sku, reason.Code, reason.Message));
                return BuildStep.Skip;
            }
        }
        return BuildStep.Continue;
    }

    // Each variant of a PTT AVM product priced, in the order read; a variant refused (price or code) refuses the product, and
    // stops the build when the send is from the panel.
    private StageOutcome<ServiceResult<PriceInventoryDraft>, PttAvmPricedProduct> PricePttAvmProduct(PttAvmContext context, IGrouping<string, PttAvmRow> group)
    {
        var (automatic, invalid, resend, cards, model) = (context.Automatic, context.Invalid, context.Resend, context.Cards, context.Model);
        var priced = new List<PttAvmPricedVariant>();
        // An automatic send leaves a product with an offer it cannot send out whole: its variants are priced
        // against each other, so a product sent without one of them would carry wrong differences.
        var productRefused = false;
        var refusedSkus = new List<string>();
        foreach (var row in group)
        {
            // Owner rule of 18 Nov 2026: the price in force (Özel Fiyat: the offer's; else the saved panel price; else
            // the offer's stored price). PTT AVM takes no stock without a price, so a line without one is refused.
            var desired = OfferDesiredValues.PttAvm(row.Offer, row.Variant, cards, row.Inventory!);
            var salePrice = desired.SalePrice;
            // PTT AVM refuses a price of 1 or less.
            if (PttAvmPriceRefused(row.Offer, salePrice))
            {
                if (Refuse(automatic, invalid, row.Variant.Id, row.Variant.Sku, "CHANNEL_OFFER_INVALID",
                        OfferModelVat.PriceUnknown(row.Offer, cards.GetValueOrDefault(row.Variant.ProductId).VatRate)
                            ? OfferModelVat.PttAvmHeldMessage(row.Variant.Sku, group.Count() > 1)
                            : PttAvmPriceRefusal(row.Variant.Sku)) is { } refused) return StageOutcome.Stop(refused);
                productRefused = true;
                refusedSkus.Add(row.Variant.Sku);
                continue;
            }
            var code = row.Code.Trim();
            if (PttAvmCodeRefused(code))
            {
                if (Refuse(automatic, invalid, row.Variant.Id, row.Variant.Sku, "CHANNEL_OFFER_INVALID", PttAvmCodeRefusal(row.Variant.Sku)) is { } refused) return StageOutcome.Stop(refused);
                productRefused = true;
                refusedSkus.Add(row.Variant.Sku);
                continue;
            }
            var vatRate = desired.VatRate;
            var quantity = desired.Quantity;
            var priceHash = PttAvmPriceHash(row.Offer);
            observations?.Desired(row.Offer, code, desired, row.Inventory!.ProjectionVersion, priceHash);
            var priceChanged = row.Offer.LastPriceHash != priceHash;
            var changed = model.LineDue(row.Offer, code, desired, resend is not null || priceChanged || row.Offer.LastStockProjectionVersion != row.Inventory!.ProjectionVersion, forced: resend is not null);
            // UpdateProductsStockPrice takes no stock without a price (PriceWithVAT is required). Owner rule of 18 Nov
            // 2026: the price in force goes with every stock change, not the price PTT AVM last confirmed (which may have
            // been changed by hand there); the panel is the source.
            // PTT AVM last confirmed this code at the price in force: a stock-only send leaves that price as it is.
            // F4: confirmed by both records (the model row and LastSent*, which decision B's baseline clears), so a price only one of
            // them knows is never taken as confirmed; the last confirmed quantity is the model row's (LastSent* without one).
            var confirmed = model.Confirmed(row.Offer);
            var sameCode = string.Equals(row.Offer.LastSentCode, code, StringComparison.Ordinal);
            var priceConfirmed = sameCode && row.Offer.LastSentSalePrice == salePrice && confirmed.SaleAt(code) == salePrice;
            priced.Add(new(new(row.Variant.Id, row.Offer.Id, code, quantity, salePrice, salePrice, "TRY", row.Inventory!.ProjectionVersion,
                row.Offer.PriceVersion, priceHash, SafetyStock: row.Offer.SafetyStock),
                vatRate, priceChanged, changed, row.OwnOptions ?? row.Variant.OptionSignature, priceConfirmed, sameCode ? confirmed.QuantityAt(code) : null));
        }
        return StageOutcome.Continue(new PttAvmPricedProduct(priced, productRefused, refusedSkus));
    }

    // Two variants that would go under one colour and size: PTT AVM's request rules refuse the whole request for it, so only this
    // product stays out, whole (never without one of the two: PTT AVM takes a product as a whole), and says which two. A resend
    // answers every variant it selected. Null: every variant has a name of its own.
    private static BuildStep? RepeatedVariantName(PttAvmContext context, IGrouping<string, PttAvmRow> group, IEnumerable<PttAvmPricedVariant> sent, List<PttAvmPricedVariant> priced, string productCode)
    {
        var named = sent.Select(x => (x.Line, Attributes: PttAvmVariantAttributes(x.OptionSignature))).Where(x => x.Attributes.Count > 0);
        if (named.GroupBy(x => PttAvmPriceInventoryRules.NameKey(x.Attributes), StringComparer.Ordinal).FirstOrDefault(same => same.Count() > 1) is not { } twice) return null;
        string Sku(PriceInventoryPushLine line) => group.First(row => row.Offer.Id == line.OfferId).Variant.Sku;
        var holder = twice.First().Line;
        var message = PttAvmRepeatedNameRefusal(productCode, [.. twice.Select(x => (Sku(x.Line), group.First(row => row.Offer.Id == x.Line.OfferId).OwnOptions is not null))], twice.First().Attributes);
        if (!context.Automatic) return BuildStep.Stop(ServiceResult<PriceInventoryDraft>.Fail(PriceStockOfferIssueCodes.PttAvmVariantNameRepeated, message, 422));
        foreach (var line in context.Resend is null ? [holder] : priced.Select(x => x.Line))
            context.Invalid.Add(new(line.VariantId, Sku(line), PriceStockOfferIssueCodes.PttAvmVariantNameRepeated, message, holder.VariantId));
        return BuildStep.Skip;
    }

    // A PTT AVM product with variants, by its PTT AVM barcode: partially (only its changed variants, without prices) when the
    // partial policy allows it, else whole. Skip: nothing of it can go (no variant with a colour or size, over PTT AVM's limits).
    private BuildStep PttAvmFamilyItem(PttAvmContext context, IGrouping<string, PttAvmRow> group, List<PttAvmPricedVariant> priced, string productCode)
    {
        var (automatic, invalid, partialOnly, items, lines) = (context.Automatic, context.Invalid, context.PartialOnly, context.Items, context.Lines);
        var (partialCounters, partialAllowed, partialLimit) = (context.Partial.Counters, context.Partial.Allowed, context.Partial.Limit);
        var (partialProducts, mixedPrices) = (context.Partial.Products, context.Partial.MixedPrices);
        var basePrice = priced.Min(x => x.Line.SalePrice);
        var variants = new List<PttAvmPriceInventoryRules.VariantItem>();
        string Sku(PriceInventoryPushLine line) => group.First(row => row.Offer.Id == line.OfferId).Variant.Sku;
        // Owner, 2 Dec 2026: a stock-only change of a product whose every price PTT AVM already holds carries the changed
        // variants alone, without prices (PttAvmPartialVariantPolicy).
        var partial = partialAllowed && partialProducts.Count < partialLimit && PttAvmPartialVariantPolicy.ProductAllowed(partialCounters, productCode)
            && (partialOnly is null || partialOnly.Contains(productCode, StringComparer.OrdinalIgnoreCase))
            && priced.Any(x => !x.Changed) && priced.All(x => !x.PriceChanged && x.PriceConfirmed);
        // Review of 3 Dec 2026: only a family whose every variant has one price goes partially. PTT AVM's records are
        // colour and size values, so a priceless request that reset a combination's price difference could not be
        // seen; a family priced apart always goes whole with its prices.
        if (partial && priced.Select(x => (x.Line.SalePrice, x.Line.ListPrice)).Distinct().Count() > 1)
        {
            partial = false;
            mixedPrices.Add(productCode);
        }
        if (RepeatedVariantName(context, group, partial ? priced.Where(x => x.Changed) : priced, priced, productCode) is { } repeated) return repeated;
        var familyCount = 0; var familyQuantity = 0; var sentQuantity = 0; int? previousFamilyQuantity = 0; int? sentPreviousQuantity = 0;
        var sentVariantIds = new List<Guid>();
        var sentCodes = new List<string>();
        // A send carrying prices carries every variant with its price in force: PTT AVM keeps a variant's price as a
        // difference to the product price, and the product price is the lowest price sent, so a variant left out could
        // be repriced.
        foreach (var entry in priced)
        {
            // Every variant of the family the panel knows counts in the total PTT AVM should hold after the send.
            familyQuantity += (int)entry.Line.Quantity;
            previousFamilyQuantity = entry.LastSentQuantity is { } last && previousFamilyQuantity is { } sum ? sum + (int)last : null;
            var attributes = PttAvmVariantAttributes(entry.OptionSignature);
            // PTT AVM names a variant only by its colour and size: one without either cannot go, and says so
            // instead of staying unsent without a word on every dispatch.
            if (attributes.Count == 0)
            {
                if (Refuse(automatic, invalid, entry.Line.VariantId, Sku(entry.Line), "CHANNEL_OFFER_INVALID", PttAvmAttributesRefusal(Sku(entry.Line), productCode)) is { } refused) return BuildStep.Stop(refused);
                continue;
            }
            familyCount++;
            if (partial && !entry.Changed) continue;
            variants.Add(new(attributes, (int)entry.Line.Quantity, partial ? null : entry.Line.SalePrice - basePrice));
            // A stock-only line: PTT AVM keeps the price it confirmed, so the line records no price.
            lines.Add(entry.Line with { ExternalVariantId = productCode, PriceOmitted = partial });
            sentVariantIds.Add(entry.Line.VariantId);
            sentCodes.Add(entry.Line.Barcode);
            sentQuantity += (int)entry.Line.Quantity;
            sentPreviousQuantity = entry.LastSentQuantity is { } confirmed && sentPreviousQuantity is { } sentSum ? sentSum + (int)confirmed : null;
        }
        if (variants.Count == 0) return BuildStep.Skip;
        // PTT AVM holds every variant of the product, so the limits count the whole family, sent or not.
        var familyStock = priced.Where(x => PttAvmVariantAttributes(x.OptionSignature).Count > 0).Sum(x => (int)x.Line.Quantity);
        if (familyCount > PttAvmPriceInventoryRules.MaxVariantsPerProduct || familyStock > PttAvmPriceInventoryRules.MaxQuantity)
        {
            var reason = familyCount > PttAvmPriceInventoryRules.MaxVariantsPerProduct
                ? $"PttAVM bir üründe en fazla {PttAvmPriceInventoryRules.MaxVariantsPerProduct} varyant tutar; {productCode} ürününde {familyCount} varyant gönderilecekti."
                : $"PttAVM bir ürünün stoğunu varyantlarının toplamı olarak tutar ve en fazla {PttAvmPriceInventoryRules.MaxQuantity} kabul eder; {productCode} ürününün varyant stokları toplamı {familyStock}.";
            foreach (var line in lines.Where(line => line.ExternalVariantId == productCode).ToList())
                if (Refuse(automatic, invalid, line.VariantId, Sku(line), "CHANNEL_OFFER_INVALID", $"'{Sku(line)}': {reason} Fiyat ve stok gönderilmedi.") is { } refused) return BuildStep.Stop(refused);
            lines.RemoveAll(line => line.ExternalVariantId == productCode);
            return BuildStep.Skip;
        }
        if (partial)
        {
            items.Add(new(productCode, null, null, null, variants));
            partialProducts.Add(new(productCode, sentVariantIds, sentQuantity, familyQuantity, previousFamilyQuantity, sentPreviousQuantity, sentCodes, priced.Select(x => x.Line.VariantId).ToList()));
        }
        else items.Add(new(productCode, basePrice, priced[0].VatRate, null, variants));
        return BuildStep.Continue;
    }
}
