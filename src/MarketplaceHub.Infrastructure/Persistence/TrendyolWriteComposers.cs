using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Hepsiburada;
using MarketplaceHub.Infrastructure.Adapters.Pazarama;
using MarketplaceHub.Infrastructure.Adapters.PttAvm;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

internal sealed record PriceInventoryDraft(string PayloadHash, string PayloadJson, IReadOnlyList<PriceInventoryPushLine> Lines)
{
    // Active offers left out because their variant has no MAIN stock row.
    public IReadOnlyList<string> MissingInventorySkus { get; init; } = [];
    // Automatic sends only: offers left out because their values cannot be sent (price 0, another currency, a code the
    // marketplace cannot take). Each is reported as an issue instead of holding back every other offer of the batch.
    public IReadOnlyList<InvalidPriceInventoryOffer> InvalidOffers { get; init; } = [];
    // PTT AVM: the products carried with only their changed variants (PttAvmPartialVariantPolicy); null when none.
    public IReadOnlyList<PttAvmPartialProduct>? PttAvmPartial { get; init; }
    // PTT AVM: the products that could have gone partially but went whole because their variants are priced apart; null when none.
    public IReadOnlyList<string>? PttAvmMixedPrices { get; init; }
    // Offer write model F4: the offers whose send the model decided otherwise than legacy (PriceInventoryJobPayload.ModelChoices); null when none.
    public IReadOnlyList<OfferModelChoice>? ModelChoices { get; init; }
    // F4b: the offers whose first price was held by the model row alone (PriceInventoryJobPayload.ModelFirstPriceHolds); null when none.
    public IReadOnlyList<Guid>? ModelFirstPriceHolds { get; init; }
}

// IssueVariantId: several offers left out for one shared reason keep one issue, on this variant (null: the offer's own).
internal sealed record InvalidPriceInventoryOffer(Guid VariantId, string Sku, string Code, string Message,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] Guid? IssueVariantId = null)
{
    internal bool HoldsIssue => IssueVariantId is null || IssueVariantId == VariantId;
}

// What a price and stock build is for (PriceInventoryComposer.BuildAsync; P7 of the 9 Dec 2026 review gathered its fifteen
// parameters here). Every option defaults to what the parameter it replaced defaulted to (null or false), so a call that
// leaves one out means what it meant before. VariantId/ProductId: the send's scope (null: the whole connection).
// Automatic: a send the system starts on its own (a stock or price change, the reconcile scan). It leaves out a code
// the marketplace refused twice (REJECTED) even for one variant, as a bulk send does (only a send started from the
// panel tries such a code again), and it reports an offer it cannot send instead of failing the whole batch.
// HoldPrice/HoldStock: "Platformlarda Güncelle" sent only the stock or only the price (Trendyol, Hepsiburada and
// Shopify lines can leave either out); the part left out is held, not recorded as sent.
// ResendVariantIds: "Stok ve Fiyatı Yeniden Gönder" (owner, 30 Nov 2026) for these variants only. The build is
// limited to them and their stock goes whatever the offer's stock mark says (the baseline marked every offer as sent
// without sending it); everything else is built as for a send that is due. The price goes only where the marketplace
// takes no stock without it (PTT AVM); on n11 and Pazarama it is held like a part the user did not pick, Trendyol,
// Hepsiburada and Shopify are built with HoldPrice by the caller, and HoldStock ("Fiyat", 18 Dec 2026) sends the price alone.
// ResendRideAlong: the owner confirmed that a PTT AVM product may carry cards outside the selection (never a draft).
// ResendPrice: "Stok ve Fiyat Kontrolü" (owner, 2 Dec 2026: "Stok fiyat bir olsun"): the resent stock carries the
// price exactly as a due stock send of the same offer would (owner rule of 18 Nov 2026), on n11 and Pazarama too, where
// a plain resend holds it. Trendyol, Hepsiburada and Shopify already do so when the caller does not hold the price.
// PriceHeldVariantIds: of a full reconciliation with the price, the variants whose price is held (their stock-only line).
// HoldFirstPrices: "Bekleyen Stok ve Fiyat Gönderimi" (plan of 2 Dec 2026, §9.4) never sends a first-ever price by itself: an
// offer whose price the marketplace never confirmed for its code (FullStockReconcileRuns.FirstEverPrice) goes stock only.
// PTT AVM is the exception (owner, 3 Dec 2026): it takes no stock without its price and stock safety comes first, so its
// products go whole with their price as before. Such a held line whose stock mark is current has nothing to send: it is
// skipped and not settled, so it is not sent again every pass (the loop shield).
// PttAvmPartialAllowed: handed on to the PTT AVM build's partial-variant send (BuildPttAvmAsync, PttAvmPartialVariantPolicy).
// ResendFulfilledPrice: a nightly DIFF run's batch (K-1) sends the price alone of a listing Hepsiburada fulfils; it counts
// only for a resend (ResendVariantIds) with ResendPrice.
internal sealed record PriceInventoryBuildOptions
{
    public Guid? VariantId { get; init; }
    // Only these variants (a gathered send, PriceSendGathering); the Pazarama build alone reads it.
    public IReadOnlyCollection<Guid>? VariantIds { get; init; }
    public Guid? ProductId { get; init; }
    public bool Automatic { get; init; }
    public bool HoldPrice { get; init; }
    public bool HoldStock { get; init; }
    public IReadOnlyCollection<Guid>? ResendVariantIds { get; init; }
    public bool ResendRideAlong { get; init; }
    public bool ResendPrice { get; init; }
    public IReadOnlyCollection<Guid>? PriceHeldVariantIds { get; init; }
    public IReadOnlyCollection<string>? PttAvmPartialAllowed { get; init; }
    public bool HoldFirstPrices { get; init; }
    public bool ResendFulfilledPrice { get; init; }
    // Offer write model F4: the SUBMIT rebuild of an automatic job replays the model's choices the job was queued with
    // (OfferWriteModelDecider.Replay); every other offer is built as legacy builds it.
    public IReadOnlyList<OfferModelChoice>? ReplayModelChoices { get; init; }
    // F4b: with ReplayModelChoices, the first prices the job held by the model row alone.
    public IReadOnlyList<Guid>? ReplayModelFirstPriceHolds { get; init; }
    // A "Satışa Aç" opening's own send (PriceInventoryJobPayload.SaleOpening): an archived listing is not held (ListingSendHold).
    public bool SaleOpening { get; init; }
}

// observations: the offer write model's shadow (phase F0) is handed what each build computed and decided; it writes nothing
// here, queries nothing and changes no line (null: not observed).
internal sealed partial class PriceInventoryComposer(AppDbContext db, OfferWriteObservations? observations = null, TimeProvider? timeProvider = null)
{
    internal const int MaximumBatchSize = 1000;

    // The PTT AVM build (PttAvmPriceInventoryBuild), made once per composer over its context, observations and clock.
    private PttAvmPriceInventoryBuild? pttAvm;
    private PttAvmPriceInventoryBuild PttAvm => pttAvm ??= new(this, db, observations, timeProvider);

    // The Trendyol, Hepsiburada and Shopify build (StandardPriceInventoryBuild), made once per composer over its context and observations.
    private StandardPriceInventoryBuild? standard;
    private StandardPriceInventoryBuild Standard => standard ??= new(this, db, observations);

    // The options are PriceInventoryBuildOptions; each one left out keeps the meaning it had as a parameter left out.
    public async Task<ServiceResult<PriceInventoryDraft>> BuildAsync(Guid tenantId, Guid connectionId, PriceInventoryBuildOptions options, CancellationToken cancellationToken)
    {
        var (automatic, holdPrice, holdStock) = (options.Automatic, options.HoldPrice, options.HoldStock);
        holdFirstPrices = options.HoldFirstPrices && automatic && options.ResendVariantIds is null;
        resendFulfilledPrice = options.ResendFulfilledPrice && options.ResendVariantIds is not null && options.ResendPrice;
        firstPricesHeld.Clear();
        modelChoices.Clear();
        modelFirstPriceHolds.Clear();
        // A replay (an automatic job's SUBMIT rebuild, even with no recorded choice: every offer is then legacy's, as it was decided).
        ReplayChoices = options.ReplayModelChoices is { } replay ? replay.GroupBy(x => x.OfferId).ToDictionary(group => group.Key, group => group.Last()) : null;
        ReplayFirstPriceHolds = ReplayChoices is null ? null : (options.ReplayModelFirstPriceHolds ?? []).ToHashSet();
        if (holdPrice && holdStock) return ServiceResult<PriceInventoryDraft>.Fail("PRICE_INVENTORY_FIELDS_REQUIRED", "Fiyat veya stoktan en az biri seçilmelidir.", 422);
        var connection = await db.PlatformConnections.AsNoTracking()
            .Where(item => item.TenantId == tenantId && item.Id == connectionId)
            .Select(item => new { item.PlatformCode, item.ExternalStoreId })
            .SingleOrDefaultAsync(cancellationToken);
        if (connection is null) return ServiceResult<PriceInventoryDraft>.Fail("CONNECTION_NOT_FOUND", "Pazaryeri bağlantısı bulunamadı.", 404);
        var invalid = new List<InvalidPriceInventoryOffer>();
        listingPending.Clear();
        MissingInventorySkus = null;
        saleClosed.Clear();
        saleOpening = options.SaleOpening;
        onlyVariants = options.VariantIds?.ToArray();
        var resend = options.ResendVariantIds?.Distinct().ToArray();
        heldPrices = options.PriceHeldVariantIds is { Count: > 0 } held ? held.ToHashSet() : [];
        observations?.Begin(tenantId, connectionId, connection.PlatformCode, decision: automatic && resend is null && !holdPrice && !holdStock);
        var result = await BuildForPlatformAsync(connection.PlatformCode, connection.ExternalStoreId, tenantId, connectionId, cancellationToken,
            options.VariantId, options.ProductId, automatic, invalid, holdPrice, holdStock, resend, options.ResendRideAlong, options.ResendPrice,
            options.PttAvmPartialAllowed);
        InvalidOffers = invalid;
        var built = WithInvalidOffers(result, invalid);
        if (!built.Succeeded || modelChoices.Count == 0 && modelFirstPriceHolds.Count == 0) return built;
        return ServiceResult<PriceInventoryDraft>.Ok(built.Value! with { ModelChoices = modelChoices.Count > 0 ? [.. modelChoices.Values] : null, ModelFirstPriceHolds = modelFirstPriceHolds.Count > 0 ? [.. modelFirstPriceHolds] : null });
    }

    internal HashSet<Guid> heldPrices = [];
    // Offer write model F4: the model's choices (and first price holds) of this build that differ from legacy, and those a SUBMIT rebuild replays.
    internal readonly Dictionary<Guid, OfferModelChoice> modelChoices = [];
    internal IReadOnlyDictionary<Guid, OfferModelChoice>? ReplayChoices { get; private set; }
    internal readonly HashSet<Guid> modelFirstPriceHolds = [];
    internal IReadOnlySet<Guid>? ReplayFirstPriceHolds { get; private set; }
    internal TimeProvider Clock => timeProvider ?? TimeProvider.System;
    internal bool PriceHeldFor(Guid variantId) => heldPrices.Contains(variantId);
    private bool holdFirstPrices;
    internal bool resendFulfilledPrice;
    internal readonly HashSet<Guid> firstPricesHeld = [];

    // Whether the retry pass holds this offer's price: the nightly run's own first-ever rule (FullStockReconcileRuns.
    // FirstEverPrice), applied only where the line would carry a price, as the nightly plan does.
    // F4: a first price by either record (the model row's confirmed price, or LastSent*, which decision B's baseline clears).
    // F4b: a price held by the model row alone is recorded (modelFirstPriceHolds) and travels with the job; a SUBMIT rebuild, which reads
    // no model row, holds exactly those (ReplayFirstPriceHolds), so the decision and the rebuild hold the same prices.
    internal bool FirstPriceHeld(ChannelOffer offer, string code, OfferWriteModelDecider? model = null)
    {
        if (!holdFirstPrices) return false;
        if (FullStockReconcileRuns.FirstEverPrice(offer.LastSentCode, offer.LastSentSalePrice, code)) return true;
        if (ReplayFirstPriceHolds is { } replayed) return replayed.Contains(offer.Id);
        if (model is null || model.ConfirmedSaleAt(offer, code) is not null) return false;
        modelFirstPriceHolds.Add(offer.Id);
        return true;
    }

    // The variants whose first-ever price the last retry build held, the lines it skipped by the loop shield too (one
    // notice per unchanged set, PriceStockService.ReconcileStock).
    public IReadOnlyCollection<Guid> FirstPricesHeld => firstPricesHeld;

    // The offers the last automatic build left out, also when it had nothing else to send.
    public IReadOnlyList<InvalidPriceInventoryOffer> InvalidOffers { get; private set; } = [];

    // The stock codes the last build left out because Hepsiburada has not shown their listing yet (LISTING_PENDING).
    public IReadOnlyList<string> ListingPendingSkus => listingPending;
    internal readonly List<string> listingPending = [];

    // The offers without a MAIN stock row among those the last build read, also when it had nothing to send; null when it read none.
    public IReadOnlyList<string>? MissingInventorySkus { get; private set; }

    internal List<string> WithoutStock(IEnumerable<string> skus)
    {
        List<string> missing = [.. skus];
        MissingInventorySkus = missing;
        return missing;
    }

    // The variants the last build left out by what their link last read (ListingSendHold: Trendyol's blacklist, and on Trendyol a
    // variant without a confirmed link, one Trendyol no longer knows or one archived there), with the reason and when it was last seen.
    public IReadOnlyList<(Guid VariantId, string Sku, string Reason, DateTimeOffset? LastSeenAt)> SaleClosed => saleClosed;
    internal readonly List<(Guid VariantId, string Sku, string Reason, DateTimeOffset? LastSeenAt)> saleClosed = [];
    // The build under way is a "Satışa Aç" opening's own send (PriceInventoryBuildOptions.SaleOpening).
    internal bool saleOpening;
    private Guid[]? onlyVariants;

    // The offers the last build left out, each with why: the invalid ones and those closed for good ("Stok ve Fiyatı Gönder" shows it per row).
    internal IReadOnlyList<InvalidPriceInventoryOffer> InvalidOrSaleClosed(string platformCode) =>
        [.. InvalidOffers, .. saleClosed.Select(x => new InvalidPriceInventoryOffer(x.VariantId, x.Sku, ListingSendHold.RowCode(platformCode, x.Reason), ListingSendHold.Note(platformCode, x.Reason, x.LastSeenAt)))];

    // What a send whose build had nothing to send says: everything left out waits for its Hepsiburada listing, or is closed for good
    // on the marketplace or held by its link (ListingSendHold); else a plain success.
    internal JobExecutionResult NothingBuiltResult(string? platformCode) =>
        listingPending.Count > 0 ? JobExecutionResult.SuccessWithNote(VariantIssueText.ListingPendingCode, PriceStockService.ListingPendingNote(listingPending))
        : saleClosed.Count > 0 ? JobExecutionResult.SuccessWithNote(saleClosed.All(x => ListingSendHold.IsRefusal(platformCode, x.Reason)) ? SaleClosedPriceStock.Code : ListingSendHold.Code,
            ListingSendHold.SkippedNote(platformCode, [.. saleClosed.Select(x => (x.Sku, x.Reason, x.LastSeenAt))]))
        : JobExecutionResult.Success();

    // An automatic build that left offers out: with other lines to send they ride along on the draft; with none, the
    // first one is the build's outcome (the dispatch reports it as an issue, as before).
    private static ServiceResult<PriceInventoryDraft> WithInvalidOffers(ServiceResult<PriceInventoryDraft> result, List<InvalidPriceInventoryOffer> invalid)
    {
        if (invalid.Count == 0) return result;
        if (result.Succeeded) return ServiceResult<PriceInventoryDraft>.Ok(result.Value! with { InvalidOffers = invalid });
        if (result.Error!.Code is "NO_EXTERNAL_CHANGES" or "LIVE_OFFER_REQUIRED")
            return ServiceResult<PriceInventoryDraft>.Fail(invalid[0].Code, invalid[0].Message, 422);
        return result;
    }

    // A row the marketplace cannot take: a send from the panel fails as before, an automatic one leaves it out.
    internal static ServiceResult<PriceInventoryDraft>? Refuse(bool automatic, List<InvalidPriceInventoryOffer> invalid, Guid variantId, string sku, string code, string message, int status = 422)
    {
        if (!automatic) return ServiceResult<PriceInventoryDraft>.Fail(code, message, status);
        invalid.Add(new(variantId, sku, code, message));
        return null;
    }

    // A send for a product covers its model family: the editor shows the colour cards of one model code (same brand) as
    // one product and Kaydet writes the prices of every card, so "Platformlarda Güncelle" sends them all. Live 10 Nov
    // 2026 (RYP003T, 7 colour cards): the send went for the opened card only, 3 of 21 variants. A draft card of the
    // family is never sent (ProductDraftPolicy); the opened card was checked by the caller. Null: no product scope.
    internal async Task<Guid[]?> ProductFamilyScopeAsync(Guid tenantId, Guid? productId, CancellationToken cancellationToken)
    {
        if (productId is not { } opened) return null;
        var card = await EffectiveCatalog.Products(db).Where(x => x.TenantId == tenantId && x.Id == opened).Select(x => new { x.BrandId, x.FamilyId }).SingleOrDefaultAsync(cancellationToken);
        var brandId = card?.BrandId;
        var modelCode = await db.ProductVariants.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ProductId == opened && x.ModelCode != null && x.ModelCode.Trim() != "")
            .OrderBy(x => x.SortOrder).ThenBy(x => x.Id)
            .Select(x => x.ModelCode)
            .FirstOrDefaultAsync(cancellationToken);
        var family = await ProductFamilyScope.ProductIdsAsync(db, tenantId, brandId, modelCode, db.ProductVariants.AsNoTracking(), cancellationToken, card?.FamilyId);
        var siblings = family.Where(id => id != opened).ToList();
        List<Guid> drafts = siblings.Count == 0 ? [] : await EffectiveCatalog.Products(db)
            .Where(x => x.TenantId == tenantId && siblings.Contains(x.Id) && x.Status == ProductStatus.Draft)
            .Select(x => x.Id)
            .ToListAsync(cancellationToken);
        return [opened, .. siblings.Where(id => !drafts.Contains(id))];
    }

    private async Task<ServiceResult<PriceInventoryDraft>> BuildForPlatformAsync(string platformCode, string externalStoreId, Guid tenantId,
        Guid connectionId, CancellationToken cancellationToken, Guid? variantId, Guid? productId, bool automatic,
        List<InvalidPriceInventoryOffer> invalid, bool holdPrice, bool holdStock, Guid[]? resend, bool resendRideAlong, bool resendPrice = false,
        IReadOnlyCollection<string>? pttAvmPartialAllowed = null)
    {
        var connection = new { PlatformCode = platformCode, ExternalStoreId = externalStoreId };
        // Only a send from the panel for one variant tries a twice-refused code again.
        var variantScoped = variantId is not null && !automatic;
        // n11, Pazarama and PTT AVM are not offered a partial send (their requests are built whole); a Shopify line always sets
        // the stock, and a Hepsiburada inventory-uploads line needs it beside the price (PriceStockParts).
        var code = platformCode.ToUpperInvariant();
        if ((holdPrice || holdStock) && code is PlatformCodes.N11 or PlatformCodes.Pazarama or PlatformCodes.PttAvm || holdStock && code is PlatformCodes.Shopify or PlatformCodes.Hepsiburada)
            return ServiceResult<PriceInventoryDraft>.Fail("PRICE_INVENTORY_FIELDS_UNSUPPORTED", "Bu pazaryeri fiyatı ve stoğu ayrı ayrı göndermeyi desteklemiyor.", 422);
        // PTT AVM widens a product to its model family itself (its request is built per PTT AVM product).
        if (string.Equals(connection.PlatformCode, PlatformCodes.PttAvm, StringComparison.OrdinalIgnoreCase))
            return await PttAvm.BuildPttAvmAsync(tenantId, connectionId, cancellationToken, variantId, productId, variantScoped, automatic, invalid, resend, resendRideAlong, pttAvmPartialAllowed);
        var productScope = await ProductFamilyScopeAsync(tenantId, productId, cancellationToken);
        if (string.Equals(connection.PlatformCode, PlatformCodes.N11, StringComparison.OrdinalIgnoreCase))
            return await BuildN11Async(tenantId, connectionId, cancellationToken, variantId, productScope, variantScoped, automatic, invalid, resend, resendPrice);
        if (string.Equals(connection.PlatformCode, PlatformCodes.Pazarama, StringComparison.OrdinalIgnoreCase))
            return await BuildPazaramaAsync(tenantId, connectionId, cancellationToken, variantId, productScope, variantScoped, automatic, invalid, resend, resendPrice);
        return await Standard.BuildStandardAsync(new(platformCode, externalStoreId, tenantId, connectionId, variantId, productScope, variantScoped, automatic, invalid, holdPrice, holdStock, resend), cancellationToken);
    }

    // Where a stage of a price/stock build leaves it. A stage with a value of its own returns StageOutcome<ServiceResult<PriceInventoryDraft>, T>:
    // StageOutcome.Stop(result) ends the build with that result (a refusal, or the build's own early answer), StageOutcome.Continue(value)
    // goes on with it. A per-row or per-product step returns BuildStep, which can also Skip: leave out the row or product it was given
    // and go on with the next (a loop's `continue`). All are named, so a stage never stops or goes on by a null or by an implicit
    // conversion.
    internal enum BuildFlow { Continue, Skip, Stop }

    internal readonly struct BuildStep
    {
        private BuildStep(BuildFlow flow, ServiceResult<PriceInventoryDraft>? result) => (Flow, Result) = (flow, result);
        public BuildFlow Flow { get; }
        public ServiceResult<PriceInventoryDraft>? Result { get; }
        public static BuildStep Stop(ServiceResult<PriceInventoryDraft> result) => new(BuildFlow.Stop, result ?? throw new ArgumentNullException(nameof(result)));
        public static BuildStep Continue => new(BuildFlow.Continue, null);
        public static BuildStep Skip => new(BuildFlow.Skip, null);
    }

    // An offer whose new version carries the values the marketplace already holds: its marks move on without a request.
    // Only the row as it was read is moved (its concurrency version); a row changed meanwhile is judged again next time.
    internal sealed record SettledOffer(Guid OfferId, long Version, string PriceHash, long ProjectionVersion);

    internal async Task SettleAsync(Guid tenantId, IReadOnlyList<SettledOffer> settled, CancellationToken cancellationToken)
    {
        foreach (var offer in settled.Take(MaximumBatchSize))
            await db.ChannelOffers
                .Where(x => x.TenantId == tenantId && x.Id == offer.OfferId && x.Version == offer.Version)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.LastPriceHash, offer.PriceHash)
                    .SetProperty(x => x.LastStockProjectionVersion, offer.ProjectionVersion)
                    .SetProperty(x => x.Version, x => x.Version + 1), cancellationToken);
    }

    // Hepsiburada SIT certification (STAGE connection, manual send from the panel only). The inventory
    // products Hepsiburada loads into the SIT account reach the panel through the product import (a
    // variant link and an ACTIVE offer) and have no listing profile or LIVE state, so the Hepsiburada
    // branch above finds nothing. This batch is built from the imported links instead, with the same
    // payload shape and line record, so the POLL phase reconciles it the same way. Every ACTIVE offer is
    // sent, not only changed ones, since the point is a fresh inventoryUploadId; links that carry the
    // merchant SKU instead of an hbSku are left out because the upload needs both SKUs.
    public async Task<ServiceResult<PriceInventoryDraft>> BuildHepsiburadaStageAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken, Guid? variantId = null)
    {
        var connection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(item => item.TenantId == tenantId && item.Id == connectionId, cancellationToken);
        if (connection is null) return ServiceResult<PriceInventoryDraft>.Fail("CONNECTION_NOT_FOUND", "Pazaryeri bağlantısı bulunamadı.", 404);
        if (!HepsiburadaStageCertificationPolicy.IsStageHepsiburada(connection))
            return ServiceResult<PriceInventoryDraft>.Fail("HEPSIBURADA_STAGE_CONNECTION_REQUIRED", "Bu fiyat-stok yüklemesi yalnız Hepsiburada test mağazası bağlantısında kullanılabilir.", 422);
        var rows = await (from offer in db.ChannelOffers.AsNoTracking()
                          join variant in db.ProductVariants.AsNoTracking() on new { offer.TenantId, offer.VariantId } equals new { variant.TenantId, VariantId = variant.Id }
                          join remoteLink in db.MarketplaceVariantLinks.AsNoTracking() on new { offer.TenantId, offer.ConnectionId, offer.VariantId } equals new { remoteLink.TenantId, remoteLink.ConnectionId, remoteLink.VariantId }
                          join inventory in db.InventoryItems.AsNoTracking().Where(x => x.LocationCode == "MAIN") on new { offer.TenantId, offer.VariantId } equals new { inventory.TenantId, inventory.VariantId } into inventories
                          from inventory in inventories.DefaultIfEmpty()
                          where offer.TenantId == tenantId && offer.ConnectionId == connectionId && offer.Status == "ACTIVE"
                               && (variantId == null || offer.VariantId == variantId)
                          orderby variant.Id
                          select new { Offer = offer, Variant = variant, Inventory = inventory, ExternalId = remoteLink.ExternalId })
            .ToListAsync(cancellationToken);
        var candidates = rows.Where(row => HepsiburadaStageCertificationPolicy.LooksLikeHepsiburadaSku(row.ExternalId)).ToList();
        if (candidates.Count == 0) return ServiceResult<PriceInventoryDraft>.Fail("HEPSIBURADA_SKU_LINK_REQUIRED", "Test fiyat-stok yüklemesi için Hepsiburada'dan çekilmiş, satışta olan bir teklif (HB kodu) gerekir.", 422);
        var missingInventory = candidates.Where(row => row.Inventory is null).Select(row => row.Variant.Sku).ToList();
        if (missingInventory.Count == candidates.Count) return MissingInventory(missingInventory);

        var lines = new List<PriceInventoryPushLine>();
        var merchantSkus = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hepsiburadaSkus = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cards = await CardPanelPricesAsync(tenantId, candidates.Select(row => row.Variant.ProductId), cancellationToken);
        foreach (var row in candidates.Where(row => row.Inventory is not null))
        {
            var merchantSku = row.Variant.Sku.Trim();
            var hepsiburadaSku = row.ExternalId.Trim();
            var priced = OfferModelVat.Of(row.Offer, cards.GetValueOrDefault(row.Variant.ProductId).VatRate);
            var salePrice = OutboundSalePrice(priced);
            var listPrice = OutboundListPrice(priced);
            // The upload takes one line per merchantSku and hbSku, a positive TRY price and SKUs without
            // spaces (HepsiburadaHttpClient.ValidPriceInventoryPayload); other offers stay out of the batch.
            if (!string.Equals(row.Offer.Currency, "TRY", StringComparison.OrdinalIgnoreCase) || salePrice <= 0
                || merchantSku.Length == 0 || merchantSku.Any(char.IsWhiteSpace)
                || !merchantSkus.Add(merchantSku) || !hepsiburadaSkus.Add(hepsiburadaSku)) continue;
            var quantity = decimal.Floor(Math.Max(0, row.Inventory!.Available - row.Offer.SafetyStock));
            var priceHash = StandardPriceHash(row.Offer);
            var barcode = string.IsNullOrWhiteSpace(row.Variant.Barcode) ? merchantSku : row.Variant.Barcode.Trim();
            lines.Add(new(row.Variant.Id, row.Offer.Id, barcode, quantity, listPrice, salePrice, "TRY", row.Inventory.ProjectionVersion, row.Offer.PriceVersion, priceHash, merchantSku, hepsiburadaSku, SafetyStock: row.Offer.SafetyStock));
        }
        if (lines.Count == 0) return ServiceResult<PriceInventoryDraft>.Fail("CHANNEL_OFFER_INVALID", "Test fiyat-stok yüklemesine uygun teklif yok: TL para birimi, sıfırdan büyük fiyat ve tekrar etmeyen stok kodu gerekir.", 422);
        lines = lines.Take(HepsiburadaHttpClient.MaxInventoryUploadItems).ToList();
        var payload = JsonSerializer.Serialize(new
        {
            merchantId = connection.ExternalStoreId,
            items = lines.Select(x => new { hepsiburadaSku = x.HepsiburadaSku, merchantSku = x.MerchantSku, price = x.SalePrice, availableStock = checked((int)Math.Min((decimal)int.MaxValue, x.Quantity)) }).ToArray()
        });
        return ServiceResult<PriceInventoryDraft>.Ok(new(Hash(payload), payload, lines) { MissingInventorySkus = missingInventory });
    }

    // n11 has no listing profile in the panel: an n11 offer is sent when its
    // variant is linked to an n11 stock code. Prices go with two decimals and
    // listPrice >= salePrice, stock is capped at n11's 999,999.
    private async Task<ServiceResult<PriceInventoryDraft>> BuildN11Async(Guid tenantId, Guid connectionId, CancellationToken cancellationToken,
        Guid? variantId, Guid[]? productScope, bool variantScoped, bool automatic, List<InvalidPriceInventoryOffer> invalid, Guid[]? resend,
        bool resendPrice = false)
    {
        var force = resend is not null;
        var rows = await (from offer in db.ChannelOffers.AsNoTracking()
                          join variant in db.ProductVariants.AsNoTracking() on new { offer.TenantId, offer.VariantId } equals new { variant.TenantId, VariantId = variant.Id }
                          join remoteLink in db.MarketplaceVariantLinks.AsNoTracking() on new { offer.TenantId, offer.ConnectionId, offer.VariantId } equals new { remoteLink.TenantId, remoteLink.ConnectionId, remoteLink.VariantId }
                          join inventory in db.InventoryItems.AsNoTracking().Where(x => x.LocationCode == "MAIN") on new { offer.TenantId, offer.VariantId } equals new { inventory.TenantId, inventory.VariantId } into inventories
                          from inventory in inventories.DefaultIfEmpty()
                          where offer.TenantId == tenantId && offer.ConnectionId == connectionId && offer.Status == "ACTIVE"
                               && (variantId == null || offer.VariantId == variantId)
                               && (productScope == null || productScope.Contains(variant.ProductId))
                               && (resend == null || resend.Contains(offer.VariantId))
                          orderby variant.Id
                          select new { Offer = offer, Variant = variant, Inventory = inventory, StockCode = remoteLink.ExternalId, Health = remoteLink.HealthStatus, Depot = remoteLink.FulfilledByMarketplace })
            .ToListAsync(cancellationToken);
        if (rows.RemoveAll(row => MarketplaceVariantLinkHealth.SkipsPush(row.Health, variantScoped)) > 0 && rows.Count == 0) return NoChanges([]);
        if (rows.Count == 0) return ServiceResult<PriceInventoryDraft>.Fail("LIVE_OFFER_REQUIRED", "N11 fiyat-stok gönderimi için N11 stok koduna bağlı varyant ve ACTIVE N11 teklifi gerekir.", 422);
        var missingInventory = WithoutStock(rows.Where(row => row.Inventory is null).Select(row => row.Variant.Sku));
        if (missingInventory.Count == rows.Count) return MissingInventory(missingInventory);

        var lines = new List<PriceInventoryPushLine>();
        var settled = new List<SettledOffer>();
        var cards = await CardPanelPricesAsync(tenantId, rows.Select(row => row.Variant.ProductId), cancellationToken);
        var model = await OfferWriteModelDecider.ForBuildAsync(db, observations, tenantId, connectionId, PlatformCodes.N11, rows.Select(row => (row.Offer, row.Inventory)),
            (offer, inventory) => offer.LastPriceHash == N11PriceHash(offer) && offer.LastStockProjectionVersion == inventory.ProjectionVersion, this, cancellationToken);
        foreach (var row in rows.Where(row => row.Inventory is not null))
        {
            if (N11OfferRefused(row.Offer))
            {
                if (Refuse(automatic, invalid, row.Variant.Id, row.Variant.Sku, "CHANNEL_OFFER_INVALID", N11OfferRefusal(row.Variant.Sku)) is { } refused) return refused;
                continue;
            }
            // Owner rule of 18 Nov 2026: the price in force goes with every stock line; n11 takes a SKU with its quantity
            // alone, so without a price in force the stock goes alone and the line says why.
            var desired = OfferDesiredValues.N11(row.Offer, row.Variant, cards, row.Inventory!, row.Depot == true);
            var (listPrice, salePrice) = (desired.ListPrice, desired.SalePrice);
            var priceKnown = desired.PriceKnown;
            // An n11 product read without a stock code is linked as "n11:{productId}"; n11 takes price and stock by
            // stock code only, so it cannot be addressed and stays out.
            if (row.StockCode.StartsWith("n11:", StringComparison.Ordinal)) continue;
            var quantity = desired.Quantity;
            var priceHash = N11PriceHash(row.Offer);
            observations?.Desired(row.Offer, row.StockCode.Trim(), desired, row.Inventory!.ProjectionVersion, priceHash);
            if (!force && !model.LineDue(row.Offer, row.StockCode.Trim(), desired, !(row.Offer.LastPriceHash == priceHash && row.Offer.LastStockProjectionVersion == row.Inventory.ProjectionVersion))) continue;
            // n11depom keeps and ships the stock of a SKU it stores: n11 takes the price only, so a stock change alone has
            // nothing to send.
            var depot = row.Depot == true;
            // A resend sends the stock alone (n11 takes a SKU with its quantity only); the price is held, its mark stays.
            // A full reconciliation (resendPrice) builds the line a due stock send builds: the price in force with the stock.
            if (force && resendPrice && !heldPrices.Contains(row.Variant.Id))
            {
                if (depot && (row.Offer.LastPriceHash == priceHash || !priceKnown)) continue;
                lines.Add(new(row.Variant.Id, row.Offer.Id, row.StockCode.Trim(), quantity, listPrice, salePrice, "TRY",
                    row.Inventory.ProjectionVersion, row.Offer.PriceVersion, priceHash, QuantityOmitted: depot, PriceOmitted: !priceKnown,
                    SafetyStock: row.Offer.SafetyStock,
                    PriceNote: !priceKnown ? PriceNotSentNote(row.Offer, row.Variant, cards) : null));
                continue;
            }
            if (force)
            {
                if (depot) continue;
                lines.Add(new(row.Variant.Id, row.Offer.Id, row.StockCode.Trim(), quantity, listPrice, salePrice, "TRY",
                    row.Inventory.ProjectionVersion, row.Offer.PriceVersion, priceHash, PriceOmitted: true, SafetyStock: row.Offer.SafetyStock,
                    PriceHeld: true));
                continue;
            }
            if (depot && (row.Offer.LastPriceHash == priceHash || !priceKnown)) { settled.Add(new(row.Offer.Id, row.Offer.Version, priceHash, row.Inventory.ProjectionVersion)); continue; }
            // The retry pass holds a first-ever price (n11 takes the stock alone); with the stock already sent, or a depot SKU
            // whose stock n11 keeps, nothing goes and nothing is settled (the loop shield).
            if (priceKnown && FirstPriceHeld(row.Offer, row.StockCode.Trim(), model))
            {
                firstPricesHeld.Add(row.Variant.Id);
                if (depot || row.Offer.LastStockProjectionVersion == row.Inventory.ProjectionVersion) continue;
                lines.Add(new(row.Variant.Id, row.Offer.Id, row.StockCode.Trim(), quantity, listPrice, salePrice, "TRY",
                    row.Inventory.ProjectionVersion, row.Offer.PriceVersion, priceHash, PriceOmitted: true, SafetyStock: row.Offer.SafetyStock,
                    PriceHeld: true));
                continue;
            }
            lines.Add(new(row.Variant.Id, row.Offer.Id, row.StockCode.Trim(), quantity, listPrice, salePrice, "TRY", row.Inventory.ProjectionVersion,
                row.Offer.PriceVersion, priceHash, QuantityOmitted: depot, PriceOmitted: !priceKnown, SafetyStock: row.Offer.SafetyStock,
                PriceNote: !priceKnown ? PriceNotSentNote(row.Offer, row.Variant, cards) : null));
        }
        observations?.Decided(lines, settled.Select(x => x.OfferId), firstPricesHeld);
        if (!force) await SettleAsync(tenantId, settled, cancellationToken);
        if (lines.Count == 0) return NoChanges(missingInventory);
        lines = lines.Take(N11PriceInventoryRules.MaxSkusPerRequest).ToList();
        var payload = N11PriceInventoryRules.Payload(lines);
        return ServiceResult<PriceInventoryDraft>.Ok(new(Hash(payload), payload, lines) { MissingInventorySkus = missingInventory });
    }

    // Pazarama has no listing profile in the panel either: an offer is sent when its variant is linked
    // to a Pazarama barcode (the variant link carries it). Price and stock go as two requests built
    // from the same lines; prices keep two decimals with listPrice >= salePrice.
    private async Task<ServiceResult<PriceInventoryDraft>> BuildPazaramaAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken,
        Guid? variantId, Guid[]? productScope, bool variantScoped, bool automatic, List<InvalidPriceInventoryOffer> invalid, Guid[]? resend,
        bool resendPrice = false)
    {
        var force = resend is not null;
        var only = resend ?? onlyVariants;
        var rows = await (from offer in db.ChannelOffers.AsNoTracking()
                          join variant in db.ProductVariants.AsNoTracking() on new { offer.TenantId, offer.VariantId } equals new { variant.TenantId, VariantId = variant.Id }
                          join remoteLink in db.MarketplaceVariantLinks.AsNoTracking() on new { offer.TenantId, offer.ConnectionId, offer.VariantId } equals new { remoteLink.TenantId, remoteLink.ConnectionId, remoteLink.VariantId }
                          join inventory in db.InventoryItems.AsNoTracking().Where(x => x.LocationCode == "MAIN") on new { offer.TenantId, offer.VariantId } equals new { inventory.TenantId, inventory.VariantId } into inventories
                          from inventory in inventories.DefaultIfEmpty()
                          where offer.TenantId == tenantId && offer.ConnectionId == connectionId && offer.Status == "ACTIVE"
                               && (variantId == null || offer.VariantId == variantId)
                               && (productScope == null || productScope.Contains(variant.ProductId))
                               && (only == null || only.Contains(offer.VariantId))
                          orderby variant.Id
                          select new { Offer = offer, Variant = variant, Inventory = inventory, Barcode = remoteLink.ExternalId, Health = remoteLink.HealthStatus })
            .ToListAsync(cancellationToken);
        if (rows.RemoveAll(row => MarketplaceVariantLinkHealth.SkipsPush(row.Health, variantScoped)) > 0 && rows.Count == 0) return NoChanges([]);
        if (rows.Count == 0) return ServiceResult<PriceInventoryDraft>.Fail("LIVE_OFFER_REQUIRED", "Pazarama fiyat-stok gönderimi için Pazarama barkoduna bağlı varyant ve ACTIVE Pazarama teklifi gerekir.", 422);
        var missingInventory = WithoutStock(rows.Where(row => row.Inventory is null).Select(row => row.Variant.Sku));
        if (missingInventory.Count == rows.Count) return MissingInventory(missingInventory);

        var lines = new List<(PriceInventoryPushLine Line, bool Price, bool Stock)>();
        var settled = new List<SettledOffer>();
        var cards = await CardPanelPricesAsync(tenantId, rows.Select(row => row.Variant.ProductId), cancellationToken);
        // The price history of the offers with something to send, for what Pazarama holds (PazaramaHeldPrice).
        var histories = await PazaramaPriceHistoryAsync(tenantId, rows
            .Where(row => row.Inventory is not null && (force && resendPrice || row.Offer.LastStockProjectionVersion != row.Inventory.ProjectionVersion
                || row.Offer.LastPriceHash != PazaramaPriceInventoryRules.PriceHash(PazaramaPrices(row.Offer).ListPrice, PazaramaPrices(row.Offer).SalePrice, row.Offer.PriceVersion)))
            .Select(row => row.Offer.Id).Distinct().ToArray(), cancellationToken);
        var model = await OfferWriteModelDecider.ForBuildAsync(db, observations, tenantId, connectionId, PlatformCodes.Pazarama, rows.Select(row => (row.Offer, row.Inventory)), null, this, cancellationToken);
        foreach (var row in rows.Where(row => row.Inventory is not null))
        {
            var (storedList, storedSale) = PazaramaPrices(row.Offer);
            var desired = OfferDesiredValues.Pazarama(row.Offer, row.Variant, cards, row.Inventory!);
            var (listPrice, salePrice, priceKnown) = (desired.ListPrice, desired.SalePrice, desired.PriceKnown);
            if (!IsTry(row.Offer))
            {
                if (Refuse(automatic, invalid, row.Variant.Id, row.Variant.Sku, "CHANNEL_OFFER_INVALID", PazaramaOfferRefusal(row.Variant.Sku)) is { } refused) return refused;
                continue;
            }
            var barcode = row.Barcode.Trim();
            if (PazaramaBarcodeRefused(barcode))
            {
                if (Refuse(automatic, invalid, row.Variant.Id, row.Variant.Sku, "PAZARAMA_BARCODE_INVALID", PazaramaBarcodeRefusal(row.Variant.Sku)) is { } refused) return refused;
                continue;
            }
            var quantity = desired.Quantity;
            var priceHash = PazaramaPriceInventoryRules.PriceHash(storedList, storedSale, row.Offer.PriceVersion);
            observations?.Desired(row.Offer, barcode, desired, row.Inventory!.ProjectionVersion, priceHash);
            var priceChanged = row.Offer.LastPriceHash != priceHash;
            // A full reconciliation (resendPrice) sends the stock whatever its mark says and the price by the rule below.
            var stockChanged = force || row.Offer.LastStockProjectionVersion != row.Inventory.ProjectionVersion;
            // A resend sends the stock request alone (Pazarama takes price and stock in separate requests); the price is held.
            // A stock Pazarama already holds is refused as held and counts as sent (PazaramaBatchMapper.AlreadyHeldMarker).
            if (force && (!resendPrice || heldPrices.Contains(row.Variant.Id)))
            {
                lines.Add((new(row.Variant.Id, row.Offer.Id, barcode, quantity, listPrice, salePrice, "TRY", row.Inventory.ProjectionVersion,
                    row.Offer.PriceVersion, priceHash, PriceOmitted: true, SafetyStock: row.Offer.SafetyStock, PriceHeld: true),
                    false, true));
                continue;
            }
            if (!model.LineDue(row.Offer, barcode, desired, priceChanged || stockChanged, forced: force)) continue;
            // Owner rule of 18 Nov 2026: the price in force goes with every stock change (Pazarama's price request beside
            // its stock request, from the same line), with one documented exception: Pazarama refuses a price equal to the
            // value it holds ("A price or stock equal to the current value is refused", marketplace-docs/pazarama.md), and one
            // such line sends a whole batch to manual review. So the price goes only when it differs from the value Pazarama
            // holds, as far as the panel knows it (O2, scan of 23 Nov 2026: a new price version alone, such as a VAT rate
            // saved on a VAT-inclusive offer, sent the same price again). Known only while the stored price stayed the same
            // since the mark: a different price in between may have reached Pazarama by a send whose result is still out.
            var held = PazaramaHeldPrice(row.Offer, barcode, storedList, storedSale, histories.GetValueOrDefault(row.Offer.Id) ?? []);
            var differs = held is not { } value || salePrice != value.Sale || listPrice != value.List;
            // The retry pass holds a first-ever price: the stock request goes alone; with the stock already sent nothing goes
            // and nothing is settled (the loop shield).
            var firstPriceHeld = priceKnown && differs && FirstPriceHeld(row.Offer, barcode, model);
            if (firstPriceHeld) firstPricesHeld.Add(row.Variant.Id);
            if (firstPriceHeld && !stockChanged) continue;
            var sendsPrice = priceKnown && differs && !firstPriceHeld;
            if (!sendsPrice && !stockChanged)
            {
                // A new price version whose price Pazarama already holds: its mark moves on without a request, so it is not
                // judged again every round; a price that differs later still goes.
                if (priceKnown) { settled.Add(new(row.Offer.Id, row.Offer.Version, priceHash, row.Inventory.ProjectionVersion)); continue; }
                if (Refuse(automatic, invalid, row.Variant.Id, row.Variant.Sku, "CHANNEL_OFFER_INVALID", PazaramaOfferRefusal(row.Variant.Sku)) is { } refused) return refused;
                continue;
            }
            lines.Add((new(row.Variant.Id, row.Offer.Id, barcode, quantity, listPrice, salePrice, "TRY", row.Inventory.ProjectionVersion,
                row.Offer.PriceVersion, priceHash, QuantityOmitted: !stockChanged, PriceOmitted: !sendsPrice, SafetyStock: row.Offer.SafetyStock,
                PriceHeld: firstPriceHeld,
                PriceNote: !priceKnown ? PriceNotSentNote(row.Offer, row.Variant, cards) : null), sendsPrice, stockChanged));
        }
        observations?.Decided(lines.Select(x => x.Line), settled.Select(x => x.OfferId), firstPricesHeld);
        if (!force) await SettleAsync(tenantId, settled, cancellationToken);
        if (lines.Count == 0) return NoChanges(missingInventory);
        // A barcode may be linked to two variants only by mistake; one request must not carry it twice.
        lines = lines.GroupBy(x => x.Line.Barcode, StringComparer.OrdinalIgnoreCase).Select(group => group.First()).Take(PazaramaPriceInventoryRules.MaxItemsPerRequest).ToList();
        var payload = PazaramaPriceInventoryRules.Payload(lines);
        return ServiceResult<PriceInventoryDraft>.Ok(new(Hash(payload), payload, lines.Select(x => x.Line).ToList()) { MissingInventorySkus = missingInventory });
    }

    // A panel variant's colour and size as PTT AVM names its variant attributes ("Renk", "Beden").
    internal static IReadOnlyList<PttAvmPriceInventoryRules.VariantAttribute> PttAvmVariantAttributes(string? optionSignature)
    {
        var options = VariantOptionSignature.Parse(optionSignature);
        var color = options.FirstOrDefault(option => VariantOptionSignature.IsColorName(option.Key) && !VariantOptionSignature.IsWebColorName(option.Key)).Value;
        var size = options.FirstOrDefault(option => VariantOptionSignature.IsSizeName(option.Key)).Value;
        var attributes = new List<PttAvmPriceInventoryRules.VariantAttribute>();
        if (!string.IsNullOrWhiteSpace(color)) attributes.Add(new("Renk", color.Trim()));
        if (!string.IsNullOrWhiteSpace(size)) attributes.Add(new("Beden", size.Trim()));
        return attributes;
    }

    // The saved panel prices of the cards the given variants belong to (the variant's own are on the variant row), with
    // the VAT rate of each card's model, the one every send carries (OfferModelVat).
    internal Task<Dictionary<Guid, CardPanelPrice>> CardPanelPricesAsync(Guid tenantId, IEnumerable<Guid> productIds, CancellationToken cancellationToken) =>
        CardPanelPricesAsync(db, tenantId, productIds, cancellationToken);

    internal static async Task<Dictionary<Guid, CardPanelPrice>> CardPanelPricesAsync(AppDbContext db, Guid tenantId, IEnumerable<Guid> productIds, CancellationToken cancellationToken)
    {
        var ids = productIds.Distinct().ToArray();
        if (ids.Length == 0) return [];
        return (await EffectiveCatalog.Products(db).Where(x => x.TenantId == tenantId && ids.Contains(x.Id)).Select(x => new { x.Id, x.DefaultSalePrice, x.DefaultListPrice, x.VatRate }).ToListAsync(cancellationToken))
            .ToDictionary(x => x.Id, x => new CardPanelPrice(x.DefaultSalePrice, x.DefaultListPrice, x.VatRate));
    }

    // Owner rule of 18 Nov 2026: the offer as a send prices it (PanelPriceOfferPolicy.InForce), a detached copy carrying the
    // price in force, the model's VAT rate and the offer's rounding; null when no price can be sent. The copy's marks are the
    // offer's: the send marks stay those of the stored price.
    internal static ChannelOffer? PricedInForce(string platformCode, ChannelOffer offer, ProductVariant variant, IReadOnlyDictionary<Guid, CardPanelPrice> cards) =>
        PricedInForce(platformCode, offer, variant.ProductId, variant.DefaultSalePrice, variant.DefaultListPrice, cards);

    internal static ChannelOffer? PricedInForce(string platformCode, ChannelOffer offer, CatalogVariant variant, IReadOnlyDictionary<Guid, CardPanelPrice> cards) =>
        PricedInForce(platformCode, offer, variant.ProductId, variant.DefaultSalePrice, variant.DefaultListPrice, cards);

    private static ChannelOffer? PricedInForce(string platformCode, ChannelOffer offer, Guid productId, decimal? variantSale, decimal? variantList, IReadOnlyDictionary<Guid, CardPanelPrice> cards)
    {
        var card = cards.GetValueOrDefault(productId);
        if (PanelPriceOfferPolicy.InForce(platformCode, offer.FollowsPanelPrice, offer.ListPrice, offer.SalePrice, variantSale, card.Sale, variantList, card.List) is not { } inForce) return null;
        return OfferModelVat.Copy(offer, inForce.ListPrice, inForce.SalePrice, card.VatRate);
    }

    // The PTT AVM price of an offer (VAT inclusive, two decimals) as both the price-stock send and the product publication
    // price it, so the product price and each variant's difference come from one function (review of 18 Nov 2026). 0: none.
    internal static decimal PttAvmPriceInForce(ChannelOffer offer, CatalogVariant variant, IReadOnlyDictionary<Guid, CardPanelPrice> cards) =>
        PricedInForce(PlatformCodes.PttAvm, offer, variant, cards) is { } inForce ? PttAvmPriceInventoryRules.Price(OutboundSalePrice(inForce)) : 0m;

    internal static decimal PttAvmPriceInForce(ChannelOffer offer, ProductVariant variant, IReadOnlyDictionary<Guid, CardPanelPrice> cards) =>
        PricedInForce(PlatformCodes.PttAvm, offer, variant, cards) is { } inForce ? PttAvmPriceInventoryRules.Price(OutboundSalePrice(inForce)) : 0m;

    // The outbound prices in force of a Trendyol, Hepsiburada or Shopify line, with whether they can be sent; without a
    // price in force, the stored outbound prices (left out of the request).
    internal static (decimal ListPrice, decimal SalePrice, bool Known) OutboundInForce(string platformCode, ChannelOffer offer,
        ProductVariant variant, IReadOnlyDictionary<Guid, CardPanelPrice> cards, decimal storedList, decimal storedSale)
    {
        if (PricedInForce(platformCode, offer, variant, cards) is not { } inForce) return (storedList, storedSale, false);
        var sale = OutboundSalePrice(inForce);
        var list = OutboundListPrice(inForce);
        return sale > 0 && list >= sale ? (list, sale, true) : (storedList, storedSale, false);
    }

    // The checks of the N11, Pazarama and PttAVM builds that leave an offer out (24 Nov 2026): the send and the orphaned-issue
    // pass (OrphanedOperationalIssues.ResolveClearedOffersAsync) call these same functions, and the summary the send writes
    // comes from the message functions below, so the pass can tell which check wrote an issue by its fixed text.
    internal static bool IsTry(ChannelOffer offer) => string.Equals(offer.Currency, "TRY", StringComparison.OrdinalIgnoreCase);

    // N11: another currency than TRY (a missing price sends the stock alone, never a refusal).
    internal static bool N11OfferRefused(ChannelOffer offer) => !IsTry(offer);
    internal static string N11OfferRefusal(string sku) => $"'{sku}' için N11 teklifinde TRY para birimi ve sıfırdan büyük satış fiyatı gerekir.";

    // Pazarama: another currency than TRY; a barcode empty or too long (PAZARAMA_BARCODE_INVALID); a price change with no
    // price in force and no stock change (the same refusal text). An offer in TRY with a price in force can meet neither
    // price refusal, whatever its stock does.
    internal static (decimal ListPrice, decimal SalePrice, bool Known) PazaramaInForce(ChannelOffer offer, ProductVariant variant, IReadOnlyDictionary<Guid, CardPanelPrice> cards)
    {
        var inForce = PricedInForce(PlatformCodes.Pazarama, offer, variant, cards);
        var (listPrice, salePrice) = inForce is null ? PazaramaPrices(offer) : PazaramaPrices(inForce);
        return (listPrice, salePrice, inForce is not null && salePrice > 0);
    }

    // Pazaryeri Karşılaştırması: the list and sale price the price-stock send would carry for this offer on this marketplace
    // (the price in force: Özel Fiyat or the panel price, each platform's outbound VAT and rounding); null where the send
    // would carry none (no price in force; PTT AVM holds one price, no list price).
    internal static (decimal? ListPrice, decimal? SalePrice) ComparisonPrices(string platformCode, ChannelOffer offer, ProductVariant variant, IReadOnlyDictionary<Guid, CardPanelPrice> cards)
    {
        switch (platformCode.ToUpperInvariant())
        {
            case PlatformCodes.N11:
                return PricedInForce(PlatformCodes.N11, offer, variant, cards) is { } n11 && N11Prices(n11) is var (n11List, n11Sale) && n11Sale > 0 ? (n11List, n11Sale) : (null, null);
            case PlatformCodes.Pazarama:
                var (pazaramaList, pazaramaSale, pazaramaKnown) = PazaramaInForce(offer, variant, cards);
                return pazaramaKnown ? (pazaramaList, pazaramaSale) : (null, null);
            case PlatformCodes.PttAvm:
                var ptt = PttAvmPriceInForce(offer, variant, cards);
                return ptt > 0 ? (null, ptt) : (null, null);
            default:
                var (list, sale, known) = OutboundInForce(platformCode, offer, variant, cards, 0m, 0m);
                return known ? (list, sale) : (null, null);
        }
    }

    internal static string PazaramaOfferRefusal(string sku) => $"'{sku}' için Pazarama teklifinde TRY para birimi ve sıfırdan büyük satış fiyatı gerekir.";
    internal static bool PazaramaBarcodeRefused(string trimmedBarcode) => trimmedBarcode.Length == 0 || trimmedBarcode.Length > PazaramaPriceInventoryRules.MaxCodeLength;
    internal static string PazaramaBarcodeRefusal(string sku) => $"'{sku}' için Pazarama barkodu boş veya {PazaramaPriceInventoryRules.MaxCodeLength} karakterden uzun.";

    // PttAVM, in the send's order: another currency or a price in force of 1 or less; a code empty or too long; a variant of
    // a product with variants that has no colour or size. A product over PttAVM's variant or stock limits is judged over the
    // whole product and its stock, which the orphaned-issue pass does not judge.
    internal static bool PttAvmPriceRefused(ChannelOffer offer, decimal priceInForce) => !IsTry(offer) || priceInForce <= 1;
    internal const string PttAvmPriceRefusalText = "için PttAVM teklifinde TRY para birimi ve 1'den büyük satış fiyatı gerekir.";
    internal static string PttAvmPriceRefusal(string sku) => $"'{sku}' {PttAvmPriceRefusalText}";
    internal static bool PttAvmCodeRefused(string trimmedCode) => trimmedCode.Length == 0 || trimmedCode.Length > PttAvmPriceInventoryRules.MaxBarcodeLength;
    internal const string PttAvmCodeRefusalText = "için PttAVM kodu boş veya ";
    internal static string PttAvmCodeRefusal(string sku) => $"'{sku}' {PttAvmCodeRefusalText}{PttAvmPriceInventoryRules.MaxBarcodeLength} karakterden uzun.";
    internal const string PttAvmAttributesRefusalText = "PttAVM varyantı renk ve beden değeriyle tanır, bu varyantta renk veya beden seçeneği yok.";
    internal static string PttAvmAttributesRefusal(string sku, string? productCode) => $"'{sku}' PttAVM'de {productCode} ürününün varyantı; {PttAvmAttributesRefusalText} Fiyat ve stok gönderilmedi.";

    // OwnName: the variant goes under PTT AVM's own name (MarketplaceVariantLink.ExternalOptionSignature), which only the mapping
    // renews from PTT AVM's list; the others go under the panel's colour and size.
    internal static string PttAvmRepeatedNameRefusal(string productCode, IReadOnlyList<(string Sku, bool OwnName)> variants, IReadOnlyList<PttAvmPriceInventoryRules.VariantAttribute> name)
    {
        string Skus(bool ownName) => string.Join(" ve ", variants.Where(x => x.OwnName == ownName).Select(x => x.Sku));
        var fixes = new List<string>();
        if (Skus(false) is { Length: > 0 } panel) fixes.Add($"{panel} için paneldeki rengini ya da bedenini düzelt");
        if (Skus(true) is { Length: > 0 } own) fixes.Add($"{own} için PttAVM'deki adı düzeltip Ürün Eşleme'yi yeniden çalıştır");
        return $"PttAVM'de renk ve beden adı aynı: {productCode} modelinde {string.Join(" ve ", variants.Select(x => x.Sku))} seçenekleri {string.Join(", ", name.Select(x => $"{x.Definition}: {x.Value}"))} adıyla gidecekti. "
            + $"PttAVM bunları ayıramadığı için bu modelin fiyatı ve stoğu gönderilmedi. Her seçeneğin adı farklı olmalı: {string.Join("; ", fixes)}.";
    }

    // Whether a Trendyol, Hepsiburada or Shopify line is left out as CHANNEL_OFFER_INVALID: another currency than TRY, or on
    // Trendyol no price in force (owner, 18 Nov 2026: "0 TL'liler fiyatsız kalsın"; a price without VAT whose model has no
    // rate is unknown, not 0: its stock goes alone). The send and the orphaned-issue pass
    // (OrphanedOperationalIssues.ResolveClearedOffersAsync) ask this one function.
    internal static bool StandardOfferRefused(string platformCode, ChannelOffer offer, ProductVariant variant, IReadOnlyDictionary<Guid, CardPanelPrice> cards) =>
        !string.Equals(offer.Currency, "TRY", StringComparison.OrdinalIgnoreCase)
        || string.Equals(platformCode, PlatformCodes.Trendyol, StringComparison.OrdinalIgnoreCase) && !OutboundInForce(platformCode, offer, variant, cards, 0m, 0m).Known
            && !OfferModelVat.PriceUnknown(offer, cards.GetValueOrDefault(variant.ProductId).VatRate);

    // Why a line goes with its stock alone: no price in force, or a price without VAT whose model has no rate to add.
    internal static string PriceNotSentNote(ChannelOffer offer, ProductVariant variant, IReadOnlyDictionary<Guid, CardPanelPrice> cards) =>
        OfferModelVat.PriceUnknown(offer, cards.GetValueOrDefault(variant.ProductId).VatRate) ? PanelPriceOfferPolicy.PriceVatUnknownNote : PanelPriceOfferPolicy.PriceNotSentNote;

    // The prices that leave the panel: VAT added for an offer kept without VAT, two decimals. A send gives the offer with its
    // model's rate (PricedInForce, OfferModelVat.Of); on the stored row these are the values of its price mark alone.
    internal static decimal OutboundSalePrice(ChannelOffer offer) =>
        ChannelOfferPricePolicy.Outbound(offer.SalePrice, offer.VatRate, offer.VatInclusion, offer.RoundingMode);

    internal static decimal OutboundListPrice(ChannelOffer offer) =>
        Math.Max(ChannelOfferPricePolicy.Outbound(offer.ListPrice, offer.VatRate, offer.VatInclusion, offer.RoundingMode), OutboundSalePrice(offer));

    // The sent-price marker of the Trendyol, Hepsiburada and Shopify requests, over the outbound prices.
    // A two-decimal price keeps the marker it had before outbound rounding, so no offer is resent for it.
    // Invariant culture, as N11's: the live server runs invariant, so the marks it stored keep their value, and a culture
    // set on the machine later cannot turn every mark into a change (scan of 2 Dec 2026).
    internal static string StandardPriceHash(decimal listPrice, decimal salePrice, long priceVersion) =>
        Hash(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{listPrice:0.####}|{salePrice:0.####}|TRY|{priceVersion}"));

    internal static string StandardPriceHash(ChannelOffer offer) =>
        StandardPriceHash(OutboundListPrice(offer), OutboundSalePrice(offer), offer.PriceVersion);

    internal static (decimal ListPrice, decimal SalePrice) N11Prices(ChannelOffer offer)
    {
        var salePrice = N11PriceInventoryRules.Price(OutboundSalePrice(offer));
        return (Math.Max(N11PriceInventoryRules.Price(OutboundListPrice(offer)), salePrice), salePrice);
    }

    internal static string N11PriceHash(ChannelOffer offer)
    {
        var (listPrice, salePrice) = N11Prices(offer);
        // Invariant culture: the mark must not depend on the machine's decimal separator (the live server runs invariant).
        return Hash(string.Create(CultureInfo.InvariantCulture, $"{listPrice:0.00}|{salePrice:0.00}|TRY|{offer.PriceVersion}"));
    }

    // How many price versions back a Pazarama price mark is looked for (PazaramaHeldPrice); an older mark leaves the held
    // price unknown, so the price goes, as before.
    internal const int PazaramaPriceMarkVersionsBack = 64;

    // One price version of an offer as its price history (ChannelPriceHistory) records it.
    internal sealed record PriceHistoryVersion(long PriceVersion, decimal ListPrice, decimal SalePrice);

    // The price Pazarama holds as far as the panel knows, or null when that is not known and the price goes.
    // It is known only while the offer's stored price stayed what it is now since the price mark (LastPriceHash): the
    // mark's version is found in the price history, and every version from it to the current one must be in the history
    // with the current list and sale price. Any other price in between (a send whose result has not come, or stayed
    // uncertain, may have taken it to Pazarama: review of 24 Nov 2026), a missing version, a mark further back than
    // PazaramaPriceMarkVersionsBack, or no mark at all leaves it unknown. A version bump that kept the price (a VAT rate
    // saved on a VAT-inclusive offer) keeps it known. Then: the price Pazarama last confirmed for this barcode, else one
    // known without a code (read from it, or held before a panel price pulled the stored price), else the stored price
    // the mark names. The mark does not say where it came from: a confirmed send, the catalog read, or a baseline that
    // only decided not to send (automatic writes switched on, MarkCurrentValuesSentAsync; an offer opened under B,
    // PanelPriceOffers). A baseline is taken as held too, which is what B decided (its values count as sent); a price that
    // changes after it still goes.
    internal static (decimal List, decimal Sale)? PazaramaHeldPrice(ChannelOffer offer, string barcode, decimal storedList, decimal storedSale, IReadOnlyCollection<PriceHistoryVersion> history)
    {
        if (offer.LastPriceHash is null) return null;
        var byVersion = history.GroupBy(row => row.PriceVersion).ToDictionary(group => group.Key, group => group.ToList());
        long? markVersion = null;
        for (var version = offer.PriceVersion; version >= 1 && version > offer.PriceVersion - PazaramaPriceMarkVersionsBack && markVersion is null; version--)
            if (byVersion.TryGetValue(version, out var rows) && rows.Any(row => string.Equals(PazaramaMarkHash(offer, row), offer.LastPriceHash, StringComparison.Ordinal)))
                markVersion = version;
        if (markVersion is not { } mark) return null;
        for (var version = mark; version <= offer.PriceVersion; version++)
            if (!byVersion.TryGetValue(version, out var rows) || rows.Any(row => row.ListPrice != offer.ListPrice || row.SalePrice != offer.SalePrice))
                return null;
        if (offer.LastSentSalePrice is { } sale && (offer.LastSentCode is null || string.Equals(offer.LastSentCode, barcode, StringComparison.Ordinal)))
            return (PazaramaPriceInventoryRules.Price(offer.LastSentListPrice ?? sale), PazaramaPriceInventoryRules.Price(sale));
        return (storedList, storedSale);
    }

    // The price mark a Pazarama send of a recorded price version leaves, under the offer's VAT settings now.
    private static string PazaramaMarkHash(ChannelOffer offer, PriceHistoryVersion row)
    {
        var (listPrice, salePrice) = PazaramaPrices(row.ListPrice, row.SalePrice, offer);
        return PazaramaPriceInventoryRules.PriceHash(listPrice, salePrice, row.PriceVersion);
    }

    // The offers' recorded price versions within PazaramaPriceMarkVersionsBack of their current one.
    private async Task<Dictionary<Guid, List<PriceHistoryVersion>>> PazaramaPriceHistoryAsync(Guid tenantId, Guid[] offerIds, CancellationToken cancellationToken)
    {
        if (offerIds.Length == 0) return [];
        var rows = await (from history in db.ChannelPriceHistory.AsNoTracking()
                          join offer in db.ChannelOffers.AsNoTracking() on new { history.TenantId, history.OfferId } equals new { offer.TenantId, OfferId = offer.Id }
                          where history.TenantId == tenantId && offerIds.Contains(history.OfferId)
                              && history.PriceVersion <= offer.PriceVersion && history.PriceVersion > offer.PriceVersion - PazaramaPriceMarkVersionsBack
                          select new { history.OfferId, history.PriceVersion, history.ListPrice, history.SalePrice })
            .ToListAsync(cancellationToken);
        return rows.GroupBy(row => row.OfferId).ToDictionary(group => group.Key, group => group.Select(row => new PriceHistoryVersion(row.PriceVersion, row.ListPrice, row.SalePrice)).ToList());
    }

    internal static (decimal ListPrice, decimal SalePrice) PazaramaPrices(ChannelOffer offer) => PazaramaPrices(offer.ListPrice, offer.SalePrice, offer);

    // Pazarama's prices for a stored list and sale price under the offer's VAT settings.
    private static (decimal ListPrice, decimal SalePrice) PazaramaPrices(decimal storedList, decimal storedSale, ChannelOffer settings)
    {
        var outboundSale = ChannelOfferPricePolicy.Outbound(storedSale, settings.VatRate, settings.VatInclusion, settings.RoundingMode);
        var outboundList = Math.Max(ChannelOfferPricePolicy.Outbound(storedList, settings.VatRate, settings.VatInclusion, settings.RoundingMode), outboundSale);
        var salePrice = PazaramaPriceInventoryRules.Price(outboundSale);
        return (Math.Max(PazaramaPriceInventoryRules.Price(outboundList), salePrice), salePrice);
    }

    internal static string PttAvmPriceHash(ChannelOffer offer) =>
        PttAvmPriceInventoryRules.PriceHash(PttAvmPriceInventoryRules.Price(OutboundSalePrice(offer)), PttAvmPriceInventoryRules.VatRate(offer.VatRate), offer.PriceVersion);

    // The price mark a send of the offer's current values leaves behind (LastPriceHash), as each platform's build
    // computes it. The baseline taken when automatic writes are switched on (owner decision B) writes it.
    internal static string CurrentPriceHash(string platformCode, ChannelOffer offer) => platformCode.Trim().ToUpperInvariant() switch
    {
        PlatformCodes.N11 => N11PriceHash(offer),
        PlatformCodes.Pazarama => PazaramaPriceInventoryRules.PriceHash(PazaramaPrices(offer).ListPrice, PazaramaPrices(offer).SalePrice, offer.PriceVersion),
        PlatformCodes.PttAvm => PttAvmPriceHash(offer),
        _ => StandardPriceHash(offer)
    };

    internal static string MissingInventoryMessage(IReadOnlyList<string> skus) =>
        $"MAIN stok kaydı olmayan {skus.Count} aktif teklif fiyat-stok gönderimine alınmadı: {VariantIssueText.CodeList(skus, skus.Count)}. Bu varyantlar için stok kaydı oluşturun.";

    internal static ServiceResult<PriceInventoryDraft> MissingInventory(IReadOnlyList<string> skus) =>
        ServiceResult<PriceInventoryDraft>.Fail("INVENTORY_REQUIRED", MissingInventoryMessage(skus), 422);

    internal static ServiceResult<PriceInventoryDraft> NoChanges(IReadOnlyList<string> missingInventory) =>
        ServiceResult<PriceInventoryDraft>.Fail("NO_EXTERNAL_CHANGES", "Pazaryerine gönderilecek yeni fiyat veya stok değişikliği yok." + (missingInventory.Count > 0 ? " " + MissingInventoryMessage(missingInventory) : ""), 409);

    internal static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
