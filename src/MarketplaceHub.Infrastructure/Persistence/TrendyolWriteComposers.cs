using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Hepsiburada;
using MarketplaceHub.Infrastructure.Adapters.Pazarama;
using MarketplaceHub.Infrastructure.Adapters.PttAvm;
using MarketplaceHub.Infrastructure.Adapters.Trendyol;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

internal sealed record ProductUpdateDraft(Guid ProfileId, ProductUpdatePublication Publication, IReadOnlyList<PublicationVariantDraft> Variants)
{
    // The card's variants the update leaves out (Hepsiburada: no HB code link, not on Hepsiburada yet), each with its
    // reason; Variants holds only the variants it sends. Null when it leaves none out (and then not written, so a draft
    // that sends every variant reads as before).
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ProductUpdateSkippedVariant>? SkippedVariants { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<Guid>? SkippedVariantIds { get; init; }
}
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
}

internal sealed record InvalidPriceInventoryOffer(Guid VariantId, string Sku, string Code, string Message);

internal sealed class ProductUpdateComposer(AppDbContext db, IConfiguration configuration)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    // sections: the requests of an approved Trendyol product that go (content with only its picked fields, variant,
    // delivery); null is all of them.
    // A product Trendyol has not approved yet takes one full update whatever was picked; a Hepsiburada product takes its
    // whole product package when one of its fields was picked, and the dispatch time apart when DELIVERY was.
    public async Task<ServiceResult<ProductUpdateDraft>> BuildAsync(Guid tenantId, Guid productId, Guid connectionId, CancellationToken cancellationToken, ProductUpdateSections? sections = null)
    {
        sections ??= ProductUpdateSections.All;
        if (!sections.Any) return ServiceResult<ProductUpdateDraft>.Fail("PRODUCT_UPDATE_FIELDS_REQUIRED", "Gönderilecek en az bir ürün bilgisi alanı seçin.", 422);
        var platformCode = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == connectionId).Select(x => x.PlatformCode).SingleOrDefaultAsync(cancellationToken);
        if (string.Equals(platformCode, PlatformCodes.Hepsiburada, StringComparison.OrdinalIgnoreCase))
        {
            // The product package and the dispatch time (a shipping-info upload) go apart; each only when picked.
            if (!sections.Hepsiburada && !sections.Delivery) return ServiceResult<ProductUpdateDraft>.Fail("PRODUCT_UPDATE_FIELDS_UNSUPPORTED", "Seçilen ürün bilgileri Hepsiburada'ya gönderilemiyor.", 422);
            return await new HepsiburadaProductUpdateComposer(db, configuration).BuildAsync(tenantId, productId, connectionId, cancellationToken, sections);
        }
        // Pazarama takes the VAT rate alone (CatalogService lets only that pick through).
        if (string.Equals(platformCode, PlatformCodes.Pazarama, StringComparison.OrdinalIgnoreCase))
            return await new PazaramaProductUpdateComposer(db).BuildAsync(tenantId, productId, connectionId, cancellationToken);
        // Trendyol takes no warranty: a pick of that alone has nothing to send there (it must not send the whole card of
        // a product Trendyol has not approved yet).
        if (!sections.Trendyol) return ServiceResult<ProductUpdateDraft>.Fail("PRODUCT_UPDATE_FIELDS_UNSUPPORTED", "Seçilen ürün bilgileri Trendyol'a gönderilemiyor.", 422);
        // A card Trendyol split into one content per colour is updated content by content (the job finds each barcode's
        // content right before the send), so the publication composer's split stop does not hold an update back.
        // The desi is checked below, once it is known whether this update sends one (live 7.11.2026: RYP003T, approved,
        // stopped on a missing desi although the owner had not picked Desi).
        // The price offers and stock rows are checked the same way: only the whole card of an unapproved product and a VAT
        // pick send them (live 10.11.2026: MZ052BOD, Görseller alone, refused two colours for variants without a price).
        var create = await new ProductPublicationComposer(db, configuration).BuildAsync(tenantId, productId, connectionId, cancellationToken, contentSplitAllowed: true, desiRequired: false, salesDataOptional: true);
        if (!create.Succeeded) return ServiceResult<ProductUpdateDraft>.Fail(create.Error!.Code, create.Error.Message, create.Error.Status, create.Error.FieldErrors);
        var draft = create.Value!;
        var productLink = await db.MarketplaceProductLinks.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ProductId == productId, cancellationToken);
        var contentId = ApprovedContentId(productLink?.ExternalId);
        // Trendyol approved a product whose colours it split into contents of their own: its variants are linked (they
        // link only once approved) but no single content is the product's. It is not an unapproved product.
        // A variant Trendyol still reviews or refused (its listing APPROVAL_PENDING or REJECTED: the unapproved list) is
        // linked by an import too, but by its barcode: it is no approved content, so it never makes the card a split one
        // (live 14.11.2026: MZ056 Kahverengi/Mürdüm, rejected, must go to unapproved-bulk-update, not content-bulk-update).
        var variantIds = draft.Variants.Select(variant => variant.VariantId).ToArray();
        var heldVariantIds = await HeldVariantIdsAsync(db, tenantId, connectionId, variantIds, cancellationToken);
        var splitContents = productLink is null
            && await db.MarketplaceVariantLinks.AsNoTracking()
                .AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && variantIds.Contains(x.VariantId)
                    && !heldVariantIds.Contains(x.VariantId), cancellationToken);
        if (SalesDataIssue(draft, sections) is { } salesDataIssue)
            return ServiceResult<ProductUpdateDraft>.Fail(salesDataIssue.Code, salesDataIssue.Message, salesDataIssue.Status, salesDataIssue.FieldErrors);
        if (DesiMissingSku(draft, sections, unapproved: contentId is null && !splitContents) is { } missingDesiSku)
            return ServiceResult<ProductUpdateDraft>.Fail("DESI_REQUIRED", ProductPublicationComposer.DesiMissingMessage(missingDesiSku), 422);
        var publication = Split(productId, contentId, draft.PayloadJson, sections, splitContents);
        if (!publication.Succeeded) return ServiceResult<ProductUpdateDraft>.Fail(publication.Error!.Code, publication.Error.Message, publication.Error.Status);
        return ServiceResult<ProductUpdateDraft>.Ok(new(draft.ProfileId, publication.Value!, draft.Variants));
    }

    // Why the update cannot go when it sends a VAT rate: VAT Oranı picked and a variant without a usable offer. The
    // unapproved update sends no price or stock (UnapprovedUpdatePayload), so it needs none either; a field the card
    // lacks is left out there.
    internal static ServiceError? SalesDataIssue(ProductPublicationDraft draft, ProductUpdateSections sections) =>
        sections.VariantFields.VatRate ? draft.SalesDataIssue : null;

    // The first variant (by stock code) without a desi when this update sends one: the whole card of a product Trendyol
    // has not approved yet (dimensionalWeight is required there), or Desi picked. Null when no desi is needed or all have one.
    internal static string? DesiMissingSku(ProductPublicationDraft draft, ProductUpdateSections sections, bool unapproved)
    {
        if (!unapproved && !sections.VariantFields.Desi) return null;
        using var payload = JsonDocument.Parse(draft.PayloadJson);
        var missing = payload.RootElement.GetProperty("items").EnumerateArray()
            .Where(item => !item.TryGetProperty("dimensionalWeight", out var desi) || desi.ValueKind != JsonValueKind.Number || desi.GetDecimal() <= 0)
            .Select(item => Text(item, "barcode"))
            .ToHashSet(StringComparer.Ordinal);
        return draft.Variants.Where(variant => missing.Contains(variant.Barcode)).Select(variant => variant.Sku).Order(StringComparer.Ordinal).FirstOrDefault();
    }

    // The Trendyol create payload split into the update requests. contentIdText: the product link's id once Trendyol has
    // approved the product (null before: then the create payload goes whole to the unapproved update). splitContents: the
    // product is approved as one content per colour (no product link, its variants linked), so it is approved too.
    // The content request is written per barcode, without a contentId: Trendyol keeps one content per colour and the
    // product link holds at most one of them (live 6.11.2026: RYP006's link is one colour's content of six), so the job
    // asks Trendyol which content each barcode is in right before the send and sends each content once, with its own
    // variants' data (TrendyolContentGroups).
    // The product link's id as an approved content: Trendyol's contentId is a number. A product imported from the
    // unapproved list (waiting or rejected) is linked by its productMainId (that list has no contentId; live 14 Nov 2026:
    // MZ056, rejected), so it is still an unapproved product and goes whole to unapproved-bulk-update, the service
    // Trendyol names for sending a rejected product back to review (offline doc "Ürün Filtreleme - Onaysız Ürün v2").
    internal static string? ApprovedContentId(string? productLinkId) =>
        !string.IsNullOrWhiteSpace(productLinkId) && productLinkId.Trim().All(char.IsAsciiDigit) ? productLinkId.Trim() : null;

    // The card's variants whose listing on this connection Trendyol still reviews or refused (ImportedApprovalStates).
    internal static async Task<Guid[]> HeldVariantIdsAsync(AppDbContext db, Guid tenantId, Guid connectionId, IReadOnlyCollection<Guid> variantIds, CancellationToken cancellationToken) =>
        await (from listing in db.ChannelListingVariants.AsNoTracking().Where(PolicyExpressions.On<ChannelListingVariant, string?>(ImportedApprovalStates.IsHeldListingRule, listing => listing.ActualStatus))
               join profile in db.ChannelListingProfiles.AsNoTracking() on listing.ProfileId equals profile.Id
               where listing.TenantId == tenantId && profile.TenantId == tenantId && profile.ConnectionId == connectionId
                   && variantIds.Contains(listing.VariantId)
               select listing.VariantId).Distinct().ToArrayAsync(cancellationToken);

    // The fields "Ürün Güncelleme - Onaysız Ürün v2" does not take: it updates the product information only (offline
    // trendyol-api-son.md ~9036; its sample request names no quantity or price). Price and stock never ride along
    // (automatic price/stock writes are off by owner choice, 1.11.2026).
    private static readonly HashSet<string> UnapprovedUpdateLeftOut = new(StringComparer.Ordinal) { "quantity", "listPrice", "salePrice", "currencyType" };

    // The create payload as the unapproved update's request: each item without price and stock and without a field the
    // card has no value for. Trendyol deletes a field sent as null (same doc: "bir alanı null olarak göndermek … mevcut
    // değerin ürün üzerinden tamamen silinmesine neden olur"), so such a field is left out and stays as Trendyol has it.
    internal static string UnapprovedUpdatePayload(string createPayloadJson)
    {
        if (JsonNode.Parse(createPayloadJson) is not JsonObject root || root["items"] is not JsonArray items) return createPayloadJson;
        foreach (var item in items.OfType<JsonObject>())
        {
            foreach (var name in item.Where(pair => pair.Value is null || UnapprovedUpdateLeftOut.Contains(pair.Key)).Select(pair => pair.Key).ToList())
                item.Remove(name);
        }
        return root.ToJsonString();
    }

    internal static ServiceResult<ProductUpdatePublication> Split(Guid productId, string? contentIdText, string createPayloadJson, ProductUpdateSections sections, bool splitContents = false)
    {
        var mode = contentIdText is null && !splitContents ? "UNAPPROVED" : "APPROVED";
        using var source = JsonDocument.Parse(createPayloadJson);
        if (!source.RootElement.TryGetProperty("items", out var sourceItems) || sourceItems.ValueKind != JsonValueKind.Array || sourceItems.GetArrayLength() == 0)
            return ServiceResult<ProductUpdatePublication>.Fail("PRODUCT_UPDATE_PAYLOAD_INVALID", "Ürün güncellemesi hazırlanamadı; Trendyol'a gönderilmedi. Ürünü kaydedip yeniden deneyin.", 422);

        var unapprovedPayload = mode == "UNAPPROVED" ? UnapprovedUpdatePayload(createPayloadJson) : createPayloadJson;
        var contentItems = new List<Dictionary<string, object?>>();
        var variantItems = new List<Dictionary<string, object?>>();
        var deliveryItems = new List<Dictionary<string, object?>>();

        if (mode == "APPROVED")
        {
            var parts = sections.ContentFields;
            foreach (var item in sourceItems.EnumerateArray())
            {
                // A request whose fields were not picked goes empty; the job skips an empty phase without a call.
                // The content request carries only the picked content fields: content-bulk-update takes a partial update
                // (only contentId is required), so a field left out stays as Trendyol has it. The attributes go as the
                // whole list (colour, size and Menşei included) whenever they go: Trendyol takes no part of them. A
                // field not picked is left out of the item, never written as null (the serializer writes a dictionary's
                // null values).
                if (parts.Any)
                {
                    var content = new Dictionary<string, object?> { ["barcode"] = Text(item, "barcode") };
                    if (parts.Title) AddPresent(content, item, "title");
                    if (parts.Description) AddPresent(content, item, "description");
                    if (parts.Images) AddPresent(content, item, "images");
                    if (parts.Attributes) AddPresent(content, item, "attributes");
                    if (content.Count > 1) contentItems.Add(content);
                }
                // The variant request carries the barcode and only the picked variant fields: Trendyol's guide takes a
                // partial update there (the barcode and the field to change) and deletes a field sent as null (Ürün
                // Güncelleme Onaylı Ürün v2, Varyant Güncelleme, checked 6.11.2026). No stock code or origin: nothing
                // picks them, and an empty origin would wipe Menşei. A value the card lacks is left out, never sent as
                // null; an item left with its barcode alone does not go.
                var variantParts = sections.VariantFields;
                if (variantParts.Any)
                {
                    var variant = new Dictionary<string, object?> { ["barcode"] = Text(item, "barcode") };
                    if (variantParts.VatRate) AddPresent(variant, item, "vatRate");
                    if (variantParts.Desi) AddPresent(variant, item, "dimensionalWeight");
                    if (variant.Count > 1) variantItems.Add(variant);
                }
                // The delivery item goes only with its delivery options object, so it never carries a null.
                if (sections.Delivery && item.TryGetProperty("deliveryOption", out var delivery) && delivery.ValueKind == JsonValueKind.Object)
                {
                    deliveryItems.Add(new Dictionary<string, object?>
                    {
                        ["barcode"] = Text(item, "barcode"),
                        ["deliveryOptions"] = delivery.Clone()
                    });
                }
            }
        }

        // A pick with nothing behind it (the delivery alone on a product with no delivery time) makes no job.
        if (mode == "APPROVED" && contentItems.Count == 0 && variantItems.Count == 0 && deliveryItems.Count == 0)
            return ServiceResult<ProductUpdatePublication>.Fail("PRODUCT_UPDATE_NOTHING_TO_SEND", sections.Delivery && !sections.ContentFields.Any && !sections.VariantFields.Any
                ? "Teslimat Süresi gönderilemedi: ürün kartında teslimat süresi yok. Ürün kartına teslimat süresini girip tekrar deneyin."
                : "Seçilen ürün bilgileri için Trendyol'a gönderilecek değer yok.", 422);
        var contentPayload = JsonSerializer.Serialize(new Dictionary<string, object?> { ["items"] = contentItems }, JsonOptions);
        var variantPayload = JsonSerializer.Serialize(new Dictionary<string, object?> { ["items"] = variantItems }, JsonOptions);
        var deliveryPayload = JsonSerializer.Serialize(new Dictionary<string, object?> { ["items"] = deliveryItems }, JsonOptions);
        var canonical = string.Join("\n", mode, unapprovedPayload, contentPayload, variantPayload, deliveryPayload);
        var hash = Hash(canonical);
        return ServiceResult<ProductUpdatePublication>.Ok(new(productId, mode, hash, unapprovedPayload, contentPayload, variantPayload, deliveryPayload));
    }

    private static object? Clone(JsonElement source, string name) => source.TryGetProperty(name, out var value) && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined) ? value.Clone() : null;
    private static void AddPresent(Dictionary<string, object?> target, JsonElement source, string name)
    {
        if (Clone(source, name) is { } value) target[name] = value;
    }
    private static string Text(JsonElement source, string name) => source.TryGetProperty(name, out var value) ? value.ToString() : "";
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}

// What a price and stock build is for (PriceInventoryComposer.BuildAsync; P7 of the 9 Dec 2026 review gathered its fifteen
// parameters here). Every option defaults to what the parameter it replaced defaulted to (null or false), so a call that
// leaves one out means what it meant before. VariantId/ProductId: the send's scope (null: the whole connection).
// Automatic: a send the system starts on its own (a stock or price change, the reconcile scan). It leaves out a code
// the marketplace refused twice (REJECTED) even for one variant, as a bulk send does (only a send started from the
// panel tries such a code again), and it reports an offer it cannot send instead of failing the whole batch.
// HoldPrice/HoldStock: "Platformlarda Güncelle" sent only the stock or only the price (Trendyol, Hepsiburada and
// Shopify lines can leave either out); the part left out is held, not recorded as sent.
// ResendVariantIds: "Stoğu Pazaryerlerine Yeniden Gönder" (owner, 30 Nov 2026) for these variants only. The build is
// limited to them and their stock goes whatever the offer's stock mark says (the baseline marked every offer as sent
// without sending it); everything else is built as for a send that is due. The price goes only where the marketplace
// takes no stock without it (PTT AVM); on n11 and Pazarama it is held like a part the user did not pick, and Trendyol,
// Hepsiburada and Shopify are built with HoldPrice by the caller. Nothing is settled without a request. Null: as before.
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
}

// observations: the offer write model's shadow (phase F0) is handed what each build computed and decided; it writes nothing
// here, queries nothing and changes no line (null: not observed).
internal sealed class PriceInventoryComposer(AppDbContext db, OfferWriteObservations? observations = null, TimeProvider? timeProvider = null)
{
    private const int MaximumBatchSize = 1000;

    // The options are PriceInventoryBuildOptions; each one left out keeps the meaning it had as a parameter left out.
    public async Task<ServiceResult<PriceInventoryDraft>> BuildAsync(Guid tenantId, Guid connectionId, PriceInventoryBuildOptions options, CancellationToken cancellationToken)
    {
        var (automatic, holdPrice, holdStock) = (options.Automatic, options.HoldPrice, options.HoldStock);
        holdFirstPrices = options.HoldFirstPrices && automatic && options.ResendVariantIds is null;
        resendFulfilledPrice = options.ResendFulfilledPrice && options.ResendVariantIds is not null && options.ResendPrice;
        firstPricesHeld.Clear();
        if (holdPrice && holdStock) return ServiceResult<PriceInventoryDraft>.Fail("PRICE_INVENTORY_FIELDS_REQUIRED", "Fiyat veya stoktan en az biri seçilmelidir.", 422);
        var connection = await db.PlatformConnections.AsNoTracking()
            .Where(item => item.TenantId == tenantId && item.Id == connectionId)
            .Select(item => new { item.PlatformCode, item.ExternalStoreId })
            .SingleOrDefaultAsync(cancellationToken);
        if (connection is null) return ServiceResult<PriceInventoryDraft>.Fail("CONNECTION_NOT_FOUND", "Pazaryeri bağlantısı bulunamadı.", 404);
        var invalid = new List<InvalidPriceInventoryOffer>();
        listingPending.Clear();
        var resend = options.ResendVariantIds?.Distinct().ToArray();
        heldPrices = options.PriceHeldVariantIds is { Count: > 0 } held ? held.ToHashSet() : [];
        observations?.Begin(tenantId, connectionId, connection.PlatformCode, decision: automatic && resend is null && !holdPrice && !holdStock);
        var result = await BuildForPlatformAsync(connection.PlatformCode, connection.ExternalStoreId, tenantId, connectionId, cancellationToken,
            options.VariantId, options.ProductId, automatic, invalid, holdPrice, holdStock, resend, options.ResendRideAlong, options.ResendPrice,
            options.PttAvmPartialAllowed);
        InvalidOffers = invalid;
        return WithInvalidOffers(result, invalid);
    }

    private HashSet<Guid> heldPrices = [];
    private bool holdFirstPrices;
    private bool resendFulfilledPrice;
    private readonly HashSet<Guid> firstPricesHeld = [];

    // Whether the retry pass holds this offer's price: the nightly run's own first-ever rule (FullStockReconcileRuns.
    // FirstEverPrice), applied only where the line would carry a price, as the nightly plan does.
    private bool FirstPriceHeld(ChannelOffer offer, string code) =>
        holdFirstPrices && FullStockReconcileRuns.FirstEverPrice(offer.LastSentCode, offer.LastSentSalePrice, code);

    // The variants whose first-ever price the last retry build held, the lines it skipped by the loop shield too (one
    // notice per unchanged set, PriceStockService.ReconcileStock).
    public IReadOnlyCollection<Guid> FirstPricesHeld => firstPricesHeld;

    // The offers the last automatic build left out, also when it had nothing else to send.
    public IReadOnlyList<InvalidPriceInventoryOffer> InvalidOffers { get; private set; } = [];

    // The stock codes the last build left out because Hepsiburada has not shown their listing yet (LISTING_PENDING).
    public IReadOnlyList<string> ListingPendingSkus => listingPending;
    private readonly List<string> listingPending = [];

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
    private static ServiceResult<PriceInventoryDraft>? Refuse(bool automatic, List<InvalidPriceInventoryOffer> invalid, Guid variantId, string sku, string code, string message, int status = 422)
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
        var force = resend is not null;
        var connection = new { PlatformCode = platformCode, ExternalStoreId = externalStoreId };
        // Only a send from the panel for one variant tries a twice-refused code again.
        var variantScoped = variantId is not null && !automatic;
        // n11, Pazarama and PTT AVM are not offered a partial send (their requests are built whole), and a Shopify line
        // always sets the stock.
        var code = platformCode.ToUpperInvariant();
        if ((holdPrice || holdStock) && code is PlatformCodes.N11 or PlatformCodes.Pazarama or PlatformCodes.PttAvm || holdStock && code == PlatformCodes.Shopify)
            return ServiceResult<PriceInventoryDraft>.Fail("PRICE_INVENTORY_FIELDS_UNSUPPORTED", "Bu pazaryeri fiyatı ve stoğu ayrı ayrı göndermeyi desteklemiyor.", 422);
        // PTT AVM widens a product to its model family itself (its request is built per PTT AVM product).
        if (string.Equals(connection.PlatformCode, PlatformCodes.PttAvm, StringComparison.OrdinalIgnoreCase))
            return await BuildPttAvmAsync(tenantId, connectionId, cancellationToken, variantId, productId, variantScoped, automatic, invalid, resend, resendRideAlong, pttAvmPartialAllowed);
        var productScope = await ProductFamilyScopeAsync(tenantId, productId, cancellationToken);
        if (string.Equals(connection.PlatformCode, PlatformCodes.N11, StringComparison.OrdinalIgnoreCase))
            return await BuildN11Async(tenantId, connectionId, cancellationToken, variantId, productScope, variantScoped, automatic, invalid, resend, resendPrice);
        if (string.Equals(connection.PlatformCode, PlatformCodes.Pazarama, StringComparison.OrdinalIgnoreCase))
            return await BuildPazaramaAsync(tenantId, connectionId, cancellationToken, variantId, productScope, variantScoped, automatic, invalid, resend, resendPrice);
        var (isHepsiburada, isTrendyol) = (string.Equals(connection.PlatformCode, PlatformCodes.Hepsiburada, StringComparison.OrdinalIgnoreCase), string.Equals(connection.PlatformCode, PlatformCodes.Trendyol, StringComparison.OrdinalIgnoreCase));
        // Shopify addresses a variant by its own id (the link id an import stored); the barcode is only the fallback
        // for a variant published from the panel and never imported.
        var isShopify = string.Equals(connection.PlatformCode, PlatformCodes.Shopify, StringComparison.OrdinalIgnoreCase);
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
        listingPending.AddRange(published.Where(row => row.Link?.HealthStatus == MarketplaceVariantLinkHealth.ListingPending).Select(row => row.Variant.Sku));
        var skippedByHealth = published.RemoveAll(row => row.Link is not null && MarketplaceVariantLinkHealth.SkipsPush(row.Link.HealthStatus, variantScoped));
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
            if (row.Link.HealthStatus == MarketplaceVariantLinkHealth.ListingPending) listingPending.Add(row.Variant.Sku);
            if (MarketplaceVariantLinkHealth.SkipsPush(row.Link.HealthStatus, variantScoped)) { skippedByHealth++; continue; }
            rows.Add(new(row.Offer, row.Variant, row.Inventory, row.Link.ExternalBarcode ?? (isShopify ? row.Link.ExternalId : row.Link.ExternalSku!), row.Link.ExternalSku, row.Link.ExternalId, true,
                isShopify ? row.Link.ExternalId : null, row.Link.FulfilledByMarketplace));
        }
        if (rows.Count == 0 && skippedByHealth > 0) return NoChanges([]);
        if (rows.Count == 0) return ServiceResult<PriceInventoryDraft>.Fail("LIVE_OFFER_REQUIRED", "Fiyat-stok gönderimi için LIVE eşleşmiş ya da pazar yerinden çekilmiş varyant ve ACTIVE teklif gerekir.", 422);
        var missingInventory = rows.Where(row => row.Inventory is null).Select(row => row.Variant.Sku).ToList();
        if (missingInventory.Count == rows.Count) return MissingInventory(missingInventory);

        var lines = new List<PriceInventoryPushLine>();
        var settled = new List<SettledOffer>();
        var cards = await CardPanelPricesAsync(tenantId, rows.Select(row => row.Variant.ProductId), cancellationToken);
        // Owner decision of 27 Nov 2026 (TrendyolPriceRefusal): a Trendyol row whose price Trendyol refused goes with its
        // stock alone while the price to send is the refused one; a send from the panel for that one variant still tries it.
        var refusedPrices = isTrendyol && !variantScoped ? await TrendyolPriceRefusal.OpenMarksAsync(db, tenantId, connectionId, cancellationToken) : [];
        var model = isTrendyol ? await OfferWriteModelDecider.ForBuildAsync(db, observations, tenantId, connection.PlatformCode, rows.Select(row => (row.Offer, row.Inventory)), cancellationToken) : OfferWriteModelDecider.Legacy;
        foreach (var row in rows)
        {
            if (row.Inventory is not { } inventory) continue;
            var salePrice = OutboundSalePrice(row.Offer);
            var listPrice = OutboundListPrice(row.Offer);
            // Trendyol's 0 TL rule (owner, 18 Nov 2026: "0 TL'liler fiyatsız kalsın") is judged on the price in force: an offer
            // stored at 0 with a saved panel price goes at the panel price; without a price in force it stays out as before.
            // Hepsiburada and Shopify take the stock alone (below). The values come from the one source (OfferDesiredValues).
            var desired = OfferDesiredValues.Standard(connection.PlatformCode, row.Offer, row.Variant, cards, inventory, row.FulfilledByMarketplace);
            var (sendList, sendSale, priceKnown) = (desired.ListPrice, desired.SalePrice, desired.PriceKnown);
            if (StandardOfferRefused(connection.PlatformCode, row.Offer, row.Variant, cards))
            {
                if (Refuse(automatic, invalid, row.Variant.Id, row.Variant.Sku, "CHANNEL_OFFER_INVALID", $"'{row.Variant.Sku}' için TRY ve listPrice >= salePrice > 0 kuralı gerekir.") is { } refused) return refused;
                continue;
            }
            // The merchant SKU is the panel SKU unless Hepsiburada itself reported it (an import read it back).
            if (isHepsiburada && (string.IsNullOrWhiteSpace(row.MerchantSku) || !row.MarketplaceCodes && !string.Equals(row.MerchantSku, row.Variant.Sku, StringComparison.Ordinal) || string.IsNullOrWhiteSpace(row.HepsiburadaSku)))
            {
                if (Refuse(automatic, invalid, row.Variant.Id, row.Variant.Sku, "HEPSIBURADA_LISTING_LINK_REQUIRED", $"'{row.Variant.Sku}' için doğrulanmış merchantSku ve hbSku eşleştirmesi gerekir.", 409) is { } refused) return refused;
                continue;
            }
            var quantity = desired.Quantity;
            // The marks stay the stored offer's (decision B, the baseline, the reconcile scan): a panel price change alone
            // queues nothing; it goes with the variant's next stock or price send.
            var priceHash = StandardPriceHash(listPrice, salePrice, row.Offer.PriceVersion);
            observations?.Desired(row.Offer, row.Barcode.Trim(), desired, inventory.ProjectionVersion, priceHash);
            if (!force && row.Offer.LastPriceHash == priceHash && row.Offer.LastStockProjectionVersion == inventory.ProjectionVersion) continue;
            var barcode = row.Barcode.Trim();
            var firstPriceHeld = FirstPriceHeld(row.Offer, barcode);
            var quantityOmitted = false;
            var priceOmitted = false;
            var priceRefused = false;
            if (isTrendyol)
            {
                // Owner rule of 18 Nov 2026: the price in force goes with every stock line, even when it equals the value
                // Trendyol last confirmed: the marketplace's value may have been changed outside the panel (a campaign set
                // by hand), and the panel is the source. Only the stock keeps the "what differs from the confirmed value"
                // rule; a price change without a stock change still goes only when it differs.
                // A resend carries the stock whatever the marks and the last confirmed value say.
                var fields = force ? new PriceInventorySendPolicy.SentFields(true, false) : model.TrendyolFields(row.Offer, barcode, desired, priceHash, inventory.ProjectionVersion);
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
                    continue;
                }
                quantityOmitted = !fields.Quantity;
                priceOmitted = !price;
            }
            else if (isHepsiburada && row.FulfilledByMarketplace == true)
            {
                // A resend of the stock has nothing to send for a listing whose stock Hepsiburada keeps. A nightly DIFF run's
                // batch (K-1, resendFulfilledPrice) sends its price alone, whatever the price mark says (the read found it
                // different); without a price in force there is nothing to send.
                if (force)
                {
                    if (!resendFulfilledPrice || !priceKnown) continue;
                }
                // A listing Hepsiburada fulfils (isFulfilledByHB) keeps its stock at Hepsiburada: only the price goes, and a
                // stock change alone has nothing to send.
                else if (row.Offer.LastPriceHash == priceHash || !priceKnown) { settled.Add(new(row.Offer.Id, row.Offer.Version, priceHash, inventory.ProjectionVersion)); continue; }
                quantityOmitted = true;
            }
            // Hepsiburada and Shopify (owner rule of 18 Nov 2026): the stock goes with the price in force, one request
            // (Hepsiburada's listing upload takes both; Shopify writes the price then the stock in the same job, a cut
            // after the price leaving the line PRICE_ONLY_APPLIED to be sent again). No price in force: the stock alone.
            else priceOmitted = !priceKnown;
            // A part the user did not pick is held: left out of the request and not settled, so it still goes later.
            // A refused price is held the same way: not recorded as sent when the stock-only line is accepted.
            if (firstPriceHeld && !priceOmitted) firstPricesHeld.Add(row.Variant.Id);
            var priceHeld = (holdPrice || heldPrices.Contains(row.Variant.Id) || firstPriceHeld) && !priceOmitted || priceRefused;
            var stockHeld = holdStock && !quantityOmitted;
            if (priceHeld) priceOmitted = true;
            if (stockHeld) quantityOmitted = true;
            if (priceOmitted && quantityOmitted) continue;
            // The loop shield of the retry pass: a held first price beside a stock already sent has nothing to send. Not
            // settled, so the price mark keeps saying the price did not go.
            if (firstPriceHeld && priceHeld && row.Offer.LastStockProjectionVersion == inventory.ProjectionVersion) continue;
            lines.Add(new(row.Variant.Id, row.Offer.Id, barcode, quantity, sendList, sendSale, "TRY", inventory.ProjectionVersion,
                row.Offer.PriceVersion, priceHash, row.MerchantSku?.Trim(), row.HepsiburadaSku?.Trim(), row.ExternalVariantId?.Trim(),
                quantityOmitted, priceOmitted, row.Offer.SafetyStock, priceHeld, stockHeld,
                quantityOmitted ? null : priceRefused ? TrendyolPriceRefusal.StockOnlyNote : !priceKnown ? PanelPriceOfferPolicy.PriceNotSentNote : null));
        }
        observations?.Decided(lines, settled.Select(x => x.OfferId), firstPricesHeld);
        if (!force) await SettleAsync(tenantId, settled, cancellationToken);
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

    // Trendyol: {"items":[{barcode, quantity?, salePrice?, listPrice?}]}. The document allows a line with only the stock
    // or only the prices; the prices always go together.
    internal static string TrendyolPayload(IReadOnlyList<PriceInventoryPushLine> lines)
    {
        var items = new JsonArray();
        foreach (var line in lines)
        {
            var item = new JsonObject { ["barcode"] = line.Barcode };
            if (!line.QuantityOmitted) item["quantity"] = checked((int)Math.Min((decimal)int.MaxValue, line.Quantity));
            if (!line.PriceOmitted)
            {
                item["salePrice"] = line.SalePrice;
                item["listPrice"] = line.ListPrice;
            }
            items.Add(item);
        }
        return new JsonObject { ["items"] = items }.ToJsonString();
    }

    // Hepsiburada: {"merchantId", "items":[{hepsiburadaSku, merchantSku, price?, availableStock?}]}; a listing Hepsiburada
    // fulfils carries no stock, and a stock change alone carries no price (the listing upload updates the fields it is
    // given).
    internal static string HepsiburadaPayload(string merchantId, IReadOnlyList<PriceInventoryPushLine> lines)
    {
        var items = new JsonArray();
        foreach (var line in lines)
        {
            var item = new JsonObject { ["hepsiburadaSku"] = line.HepsiburadaSku, ["merchantSku"] = line.MerchantSku };
            if (!line.PriceOmitted) item["price"] = line.SalePrice;
            if (!line.QuantityOmitted) item["availableStock"] = checked((int)Math.Min((decimal)int.MaxValue, line.Quantity));
            items.Add(item);
        }
        return new JsonObject { ["merchantId"] = merchantId, ["items"] = items }.ToJsonString();
    }

    // Shopify: {"items":[{barcode, variantId, quantity, salePrice?, listPrice?}]}; a stock change alone carries no price,
    // so the variant's price is not written again (productVariantsBulkUpdate is skipped).
    internal static string ShopifyPayload(IReadOnlyList<PriceInventoryPushLine> lines)
    {
        var items = new JsonArray();
        foreach (var line in lines)
        {
            var item = new JsonObject { ["barcode"] = line.Barcode, ["variantId"] = line.ExternalVariantId, ["quantity"] = checked((int)Math.Min((decimal)int.MaxValue, line.Quantity)) };
            if (!line.PriceOmitted)
            {
                item["salePrice"] = line.SalePrice;
                item["listPrice"] = line.ListPrice;
            }
            items.Add(item);
        }
        return new JsonObject { ["items"] = items }.ToJsonString();
    }

    // An offer whose new version carries the values the marketplace already holds: its marks move on without a request.
    // Only the row as it was read is moved (its concurrency version); a row changed meanwhile is judged again next time.
    private sealed record SettledOffer(Guid OfferId, long Version, string PriceHash, long ProjectionVersion);

    private async Task SettleAsync(Guid tenantId, IReadOnlyList<SettledOffer> settled, CancellationToken cancellationToken)
    {
        foreach (var offer in settled.Take(MaximumBatchSize))
            await db.ChannelOffers
                .Where(x => x.TenantId == tenantId && x.Id == offer.OfferId && x.Version == offer.Version)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.LastPriceHash, offer.PriceHash)
                    .SetProperty(x => x.LastStockProjectionVersion, offer.ProjectionVersion)
                    .SetProperty(x => x.Version, x => x.Version + 1), cancellationToken);
    }

    private sealed record GenericPriceInventoryRow(ChannelOffer Offer, ProductVariant Variant, InventoryItem? Inventory, string Barcode,
        string? MerchantSku, string? HepsiburadaSku, bool MarketplaceCodes, string? ExternalVariantId = null, bool? FulfilledByMarketplace = null);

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
        foreach (var row in candidates.Where(row => row.Inventory is not null))
        {
            var merchantSku = row.Variant.Sku.Trim();
            var hepsiburadaSku = row.ExternalId.Trim();
            var salePrice = OutboundSalePrice(row.Offer);
            var listPrice = OutboundListPrice(row.Offer);
            // The upload takes one line per merchantSku and hbSku, a positive TRY price and SKUs without
            // spaces (HepsiburadaHttpClient.ValidPriceInventoryPayload); other offers stay out of the batch.
            if (!string.Equals(row.Offer.Currency, "TRY", StringComparison.OrdinalIgnoreCase) || salePrice <= 0
                || merchantSku.Length == 0 || merchantSku.Any(char.IsWhiteSpace)
                || !merchantSkus.Add(merchantSku) || !hepsiburadaSkus.Add(hepsiburadaSku)) continue;
            var quantity = decimal.Floor(Math.Max(0, row.Inventory!.Available - row.Offer.SafetyStock));
            var priceHash = StandardPriceHash(listPrice, salePrice, row.Offer.PriceVersion);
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
        var missingInventory = rows.Where(row => row.Inventory is null).Select(row => row.Variant.Sku).ToList();
        if (missingInventory.Count == rows.Count) return MissingInventory(missingInventory);

        var lines = new List<PriceInventoryPushLine>();
        var settled = new List<SettledOffer>();
        var cards = await CardPanelPricesAsync(tenantId, rows.Select(row => row.Variant.ProductId), cancellationToken);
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
            if (!force && row.Offer.LastPriceHash == priceHash && row.Offer.LastStockProjectionVersion == row.Inventory.ProjectionVersion) continue;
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
                    PriceNote: !priceKnown ? PanelPriceOfferPolicy.PriceNotSentNote : null));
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
            if (priceKnown && FirstPriceHeld(row.Offer, row.StockCode.Trim()))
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
                PriceNote: !priceKnown ? PanelPriceOfferPolicy.PriceNotSentNote : null));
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
                          select new { Offer = offer, Variant = variant, Inventory = inventory, Barcode = remoteLink.ExternalId, Health = remoteLink.HealthStatus })
            .ToListAsync(cancellationToken);
        if (rows.RemoveAll(row => MarketplaceVariantLinkHealth.SkipsPush(row.Health, variantScoped)) > 0 && rows.Count == 0) return NoChanges([]);
        if (rows.Count == 0) return ServiceResult<PriceInventoryDraft>.Fail("LIVE_OFFER_REQUIRED", "Pazarama fiyat-stok gönderimi için Pazarama barkoduna bağlı varyant ve ACTIVE Pazarama teklifi gerekir.", 422);
        var missingInventory = rows.Where(row => row.Inventory is null).Select(row => row.Variant.Sku).ToList();
        if (missingInventory.Count == rows.Count) return MissingInventory(missingInventory);

        var lines = new List<(PriceInventoryPushLine Line, bool Price, bool Stock)>();
        var settled = new List<SettledOffer>();
        var cards = await CardPanelPricesAsync(tenantId, rows.Select(row => row.Variant.ProductId), cancellationToken);
        // The price history of the offers with something to send, for what Pazarama holds (PazaramaHeldPrice).
        var histories = await PazaramaPriceHistoryAsync(tenantId, rows
            .Where(row => row.Inventory is not null && (force && resendPrice || row.Offer.LastStockProjectionVersion != row.Inventory.ProjectionVersion
                || row.Offer.LastPriceHash != PazaramaPriceInventoryRules.PriceHash(PazaramaPrices(row.Offer).ListPrice, PazaramaPrices(row.Offer).SalePrice, row.Offer.PriceVersion)))
            .Select(row => row.Offer.Id).Distinct().ToArray(), cancellationToken);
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
            if (!priceChanged && !stockChanged) continue;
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
            var firstPriceHeld = priceKnown && differs && FirstPriceHeld(row.Offer, barcode);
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
                PriceNote: !priceKnown ? PanelPriceOfferPolicy.PriceNotSentNote : null), sendsPrice, stockChanged));
        }
        observations?.Decided(lines.Select(x => x.Line), settled.Select(x => x.OfferId), firstPricesHeld);
        if (!force) await SettleAsync(tenantId, settled, cancellationToken);
        if (lines.Count == 0) return NoChanges(missingInventory);
        // A barcode may be linked to two variants only by mistake; one request must not carry it twice.
        lines = lines.GroupBy(x => x.Line.Barcode, StringComparer.OrdinalIgnoreCase).Select(group => group.First()).Take(PazaramaPriceInventoryRules.MaxItemsPerRequest).ToList();
        var payload = PazaramaPriceInventoryRules.Payload(lines);
        return ServiceResult<PriceInventoryDraft>.Ok(new(Hash(payload), payload, lines.Select(x => x.Line).ToList()) { MissingInventorySkus = missingInventory });
    }

    // PTT AVM has no listing profile in the panel either: an offer is sent when its variant is linked to PTT AVM.
    // Price (VAT inclusive, with the offer's VAT rate when PTT AVM accepts it) and stock go in one request; PTT AVM
    // has no separate list price. A product without variants goes by its own code with its stock. A product with
    // variants goes by its PTT AVM barcode (the model code the mapping keeps on the product link) with the variants
    // that changed, each named by its colour and size: the product price is the lowest variant price and each variant
    // carries its difference, so a send carrying prices carries every variant (a variant left out could be repriced).
    // Owner, 2 Dec 2026: an automatic stock send (an order, a stock edit) of a product whose every variant PTT AVM last
    // confirmed at the price in force under the same code carries only the variants whose stock changed, without any price
    // (PttAvmPartialVariantPolicy), as many products per request as the policy allows; a send from the panel, the catch-up
    // scan (partialOnly empty), a resend, a full reconciliation and any price change go whole, as does every send of a
    // connection whose partial sends were found unsafe.
    private async Task<ServiceResult<PriceInventoryDraft>> BuildPttAvmAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken,
        Guid? variantId, Guid? productId, bool variantScoped, bool automatic, List<InvalidPriceInventoryOffer> invalid, Guid[]? resend,
        bool resendRideAlong, IReadOnlyCollection<string>? partialOnly)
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
        var partialProducts = new List<PttAvmPartialProduct>();
        var mixedPrices = new List<string>();
        // One variant is priced against its whole product, so a single-variant send reads the product's offers.
        if (variantId is { } onlyVariant)
        {
            productId = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == onlyVariant).Select(x => (Guid?)x.ProductId).SingleOrDefaultAsync(cancellationToken);
            if (productId is null) return ServiceResult<PriceInventoryDraft>.Fail("LIVE_OFFER_REQUIRED", "PttAVM fiyat-stok gönderimi için PttAVM'ye bağlı varyant ve ACTIVE PttAVM teklifi gerekir.", 422);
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
        var rows = await (from offer in db.ChannelOffers.AsNoTracking()
                          join variant in db.ProductVariants.AsNoTracking() on new { offer.TenantId, offer.VariantId } equals new { variant.TenantId, VariantId = variant.Id }
                          join remoteLink in db.MarketplaceVariantLinks.AsNoTracking() on new { offer.TenantId, offer.ConnectionId, offer.VariantId } equals new { remoteLink.TenantId, remoteLink.ConnectionId, remoteLink.VariantId }
                          join inventory in db.InventoryItems.AsNoTracking().Where(x => x.LocationCode == "MAIN") on new { offer.TenantId, offer.VariantId } equals new { inventory.TenantId, inventory.VariantId } into inventories
                          from inventory in inventories.DefaultIfEmpty()
                          where offer.TenantId == tenantId && offer.ConnectionId == connectionId && offer.Status == "ACTIVE"
                               && (scope == null || scope.Contains(variant.ProductId))
                          orderby variant.ProductId, variant.SortOrder, variant.Id
                          select new { Offer = offer, Variant = variant, Inventory = inventory, Code = remoteLink.ExternalId, Health = remoteLink.HealthStatus })
            .ToListAsync(cancellationToken);
        // A code PTT AVM no longer knows is left out; one twice refused stays out of product and bulk sends.
        if (rows.RemoveAll(row => MarketplaceVariantLinkHealth.SkipsPush(row.Health, variantScoped)) > 0 && rows.Count == 0) return NoChanges([]);
        if (rows.Count == 0) return ServiceResult<PriceInventoryDraft>.Fail("LIVE_OFFER_REQUIRED", "PttAVM fiyat-stok gönderimi için PttAVM'ye bağlı varyant ve ACTIVE PttAVM teklifi gerekir.", 422);
        var missingInventory = rows.Where(row => row.Inventory is null).Select(row => row.Variant.Sku).ToList();
        if (missingInventory.Count == rows.Count) return MissingInventory(missingInventory);
        var productIds = rows.Select(row => row.Variant.ProductId).Distinct().ToArray();
        var productCodes = (await db.MarketplaceProductLinks.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && productIds.Contains(x.ProductId) && x.ExternalCode != null)
                .Select(x => new { x.ProductId, x.ExternalCode })
                .ToListAsync(cancellationToken))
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
                .Select(x => new { x.Id, x.FamilyId })
                .ToListAsync(cancellationToken))
            .Where(x => !productCodes.ContainsKey(x.Id))
            .ToDictionary(x => x.Id, x => x.FamilyId!.Value);
        var codeByFamily = new Dictionary<Guid, string>();
        foreach (var familyId in familyOf.Values.Distinct())
            if (await MarketplaceModelLinks.ForCardAsync(db, tenantId, connectionId, familyId, cancellationToken) is { ExternalCode: { } familyCode } && !string.IsNullOrWhiteSpace(familyCode))
                codeByFamily[familyId] = familyCode.Trim();
        string? PttProductCode(Guid productId, string? modelCode) =>
            productCodes.TryGetValue(productId, out var code) ? code
            : familyOf.TryGetValue(productId, out var family) && codeByFamily.TryGetValue(family, out var modelLinkCode) ? modelLinkCode
            : modelCode is not null && codesByModel.Contains(modelCode) ? modelCode.Trim() : null;

        var items = new List<PttAvmPriceInventoryRules.Item>();
        var lines = new List<PriceInventoryPushLine>();
        var sentBarcodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cards = await CardPanelPricesAsync(tenantId, rows.Select(row => row.Variant.ProductId), cancellationToken);
        var resendDrafts = resend is null ? [] : (await db.Products.AsNoTracking()
                .Where(x => x.TenantId == tenantId && productIds.Contains(x.Id) && x.Status == ProductStatus.Draft)
                .Select(x => x.Id).ToListAsync(cancellationToken))
            .ToHashSet();
        foreach (var group in rows.Where(row => row.Inventory is not null).GroupBy(row => PttProductCode(row.Variant.ProductId, row.Variant.ModelCode) ?? $"panel:{row.Variant.ProductId:N}"))
        {
            // A resend sends only the PTT AVM products that hold one of its variants, each whole (with its price in force: PTT
            // AVM takes no stock without a price), whatever the marks say.
            if (resend is not null && !group.Any(row => resend.Contains(row.Variant.Id))) continue;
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
                    continue;
                }
            }
            var priced = new List<(PriceInventoryPushLine Line, decimal? VatRate, bool PriceChanged, bool Changed, string? OptionSignature, bool PriceConfirmed, decimal? LastSentQuantity)>();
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
                    if (Refuse(automatic, invalid, row.Variant.Id, row.Variant.Sku, "CHANNEL_OFFER_INVALID", PttAvmPriceRefusal(row.Variant.Sku)) is { } refused) return refused;
                    productRefused = true;
                    refusedSkus.Add(row.Variant.Sku);
                    continue;
                }
                var code = row.Code.Trim();
                if (PttAvmCodeRefused(code))
                {
                    if (Refuse(automatic, invalid, row.Variant.Id, row.Variant.Sku, "CHANNEL_OFFER_INVALID", PttAvmCodeRefusal(row.Variant.Sku)) is { } refused) return refused;
                    productRefused = true;
                    refusedSkus.Add(row.Variant.Sku);
                    continue;
                }
                var vatRate = desired.VatRate;
                var quantity = desired.Quantity;
                var priceHash = PttAvmPriceHash(row.Offer);
                observations?.Desired(row.Offer, code, desired, row.Inventory!.ProjectionVersion, priceHash);
                var priceChanged = row.Offer.LastPriceHash != priceHash;
                var changed = resend is not null || priceChanged || row.Offer.LastStockProjectionVersion != row.Inventory.ProjectionVersion;
                // UpdateProductsStockPrice takes no stock without a price (PriceWithVAT is required). Owner rule of 18 Nov
                // 2026: the price in force goes with every stock change, not the price PTT AVM last confirmed (which may have
                // been changed by hand there); the panel is the source.
                // PTT AVM last confirmed this code at the price in force: a stock-only send leaves that price as it is.
                var sameCode = string.Equals(row.Offer.LastSentCode, code, StringComparison.Ordinal);
                var priceConfirmed = sameCode && row.Offer.LastSentSalePrice == salePrice;
                priced.Add((new(row.Variant.Id, row.Offer.Id, code, quantity, salePrice, salePrice, "TRY", row.Inventory.ProjectionVersion,
                    row.Offer.PriceVersion, priceHash, SafetyStock: row.Offer.SafetyStock),
                    vatRate, priceChanged, changed, row.Variant.OptionSignature, priceConfirmed, sameCode ? row.Offer.LastSentQuantity : null));
            }
            // A resend names why a variant it selected did not go: a sibling of the same PTT AVM product could not be sent.
            if (productRefused && resend is not null)
                foreach (var entry in priced) invalid.Add(new(entry.Line.VariantId, group.First(row => row.Offer.Id == entry.Line.OfferId).Variant.Sku, "CHANNEL_OFFER_INVALID", StockResendPolicy.PttAvmSiblingRefusedMessage(refusedSkus)));
            if (productRefused || !priced.Any(x => x.Changed)) continue;
            // The retry pass holds no PTT AVM price (owner, 3 Dec 2026): PTT AVM takes no stock without its price and leaving
            // a product out would leave its stock unsent too (oversell risk), so its products go whole with their price.
            var productCode = group.Key.StartsWith("panel:", StringComparison.Ordinal) ? null : group.Key;
            if (resend is not null && productCode is null && priced.Count > 1)
                foreach (var entry in priced) invalid.Add(new(entry.Line.VariantId, group.First(row => row.Offer.Id == entry.Line.OfferId).Variant.Sku, "CHANNEL_OFFER_INVALID", StockResendPolicy.PttAvmProductCodeMissingMessage));
            var only = priced.Count == 1 ? priced[0] : default;
            // A product without variants: PTT AVM keeps it by the variant's own code. An old option-id link
            // ("FK4530/7101") names no product; it waits for the next product mapping.
            if (priced.Count == 1 && (productCode is null ? !PttAvmVariantMapper.IsModelVariantId(only.Line.Barcode) : CatalogKeyNormalizer.SameKey(productCode, only.Line.Barcode)))
            {
                var barcode = productCode ?? only.Line.Barcode;
                if (!sentBarcodes.Add(barcode)) continue;
                items.Add(new(barcode, only.Line.SalePrice, only.VatRate, (int)only.Line.Quantity));
                lines.Add(only.Line with { ExternalVariantId = barcode });
            }
            else
            {
                // A product with variants is sent by its PTT AVM barcode only; before the mapping recorded it, it waits.
                if (productCode is null || !sentBarcodes.Add(productCode)) continue;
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
                        if (Refuse(automatic, invalid, entry.Line.VariantId, Sku(entry.Line), "CHANNEL_OFFER_INVALID", PttAvmAttributesRefusal(Sku(entry.Line), productCode)) is { } refused) return refused;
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
                if (variants.Count == 0) continue;
                // PTT AVM holds every variant of the product, so the limits count the whole family, sent or not.
                var familyStock = priced.Where(x => PttAvmVariantAttributes(x.OptionSignature).Count > 0).Sum(x => (int)x.Line.Quantity);
                if (familyCount > PttAvmPriceInventoryRules.MaxVariantsPerProduct || familyStock > PttAvmPriceInventoryRules.MaxQuantity)
                {
                    var reason = familyCount > PttAvmPriceInventoryRules.MaxVariantsPerProduct
                        ? $"PttAVM bir üründe en fazla {PttAvmPriceInventoryRules.MaxVariantsPerProduct} varyant tutar; {productCode} ürününde {familyCount} varyant gönderilecekti."
                        : $"PttAVM bir ürünün stoğunu varyantlarının toplamı olarak tutar ve en fazla {PttAvmPriceInventoryRules.MaxQuantity} kabul eder; {productCode} ürününün varyant stokları toplamı {familyStock}.";
                    foreach (var line in lines.Where(line => line.ExternalVariantId == productCode).ToList())
                        if (Refuse(automatic, invalid, line.VariantId, Sku(line), "CHANNEL_OFFER_INVALID", $"'{Sku(line)}': {reason} Fiyat ve stok gönderilmedi.") is { } refused) return refused;
                    lines.RemoveAll(line => line.ExternalVariantId == productCode);
                    continue;
                }
                if (partial)
                {
                    items.Add(new(productCode, null, null, null, variants));
                    partialProducts.Add(new(productCode, sentVariantIds, sentQuantity, familyQuantity, previousFamilyQuantity, sentPreviousQuantity, sentCodes, priced.Select(x => x.Line.VariantId).ToList()));
                }
                else items.Add(new(productCode, basePrice, priced[0].VatRate, null, variants));
            }
            if (items.Count >= PttAvmPriceInventoryRules.MaxItemsPerRequest) break;
        }
        observations?.Decided(lines, [], firstPricesHeld);
        if (items.Count == 0) return NoChanges(missingInventory);
        var payload = PttAvmPriceInventoryRules.Payload(items);
        return ServiceResult<PriceInventoryDraft>
            .Ok(new(Hash(payload), payload, lines)
            {
                MissingInventorySkus = missingInventory,
                PttAvmPartial = partialProducts.Count > 0
                ? partialProducts : null,
                PttAvmMixedPrices = mixedPrices.Count > 0 ? mixedPrices : null
            });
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

    // The saved panel prices of the cards the given variants belong to (the variant's own are on the variant row).
    private Task<Dictionary<Guid, (decimal? Sale, decimal? List)>> CardPanelPricesAsync(Guid tenantId, IEnumerable<Guid> productIds, CancellationToken cancellationToken) =>
        CardPanelPricesAsync(db, tenantId, productIds, cancellationToken);

    internal static async Task<Dictionary<Guid, (decimal? Sale, decimal? List)>> CardPanelPricesAsync(AppDbContext db, Guid tenantId, IEnumerable<Guid> productIds, CancellationToken cancellationToken)
    {
        var ids = productIds.Distinct().ToArray();
        if (ids.Length == 0) return [];
        return (await db.Products.AsNoTracking().Where(x => x.TenantId == tenantId && ids.Contains(x.Id)).Select(x => new { x.Id, x.DefaultSalePrice, x.DefaultListPrice }).ToListAsync(cancellationToken))
            .ToDictionary(x => x.Id, x => (x.DefaultSalePrice, x.DefaultListPrice));
    }

    // Owner rule of 18 Nov 2026: the offer as a send prices it (PanelPriceOfferPolicy.InForce), a detached copy carrying the
    // price in force and the offer's own VAT and rounding; null when no price can be sent. The copy's marks are the
    // offer's: the send marks stay those of the stored price.
    internal static ChannelOffer? PricedInForce(string platformCode, ChannelOffer offer, ProductVariant variant, IReadOnlyDictionary<Guid, (decimal? Sale, decimal? List)> cards) =>
        PricedInForce(platformCode, offer, variant.ProductId, variant.DefaultSalePrice, variant.DefaultListPrice, cards);

    internal static ChannelOffer? PricedInForce(string platformCode, ChannelOffer offer, CatalogVariant variant, IReadOnlyDictionary<Guid, (decimal? Sale, decimal? List)> cards) =>
        PricedInForce(platformCode, offer, variant.ProductId, variant.DefaultSalePrice, variant.DefaultListPrice, cards);

    private static ChannelOffer? PricedInForce(string platformCode, ChannelOffer offer, Guid productId, decimal? variantSale, decimal? variantList, IReadOnlyDictionary<Guid, (decimal? Sale, decimal? List)> cards)
    {
        var card = cards.GetValueOrDefault(productId);
        if (PanelPriceOfferPolicy.InForce(platformCode, offer.FollowsPanelPrice, offer.ListPrice, offer.SalePrice, variantSale, card.Sale, variantList, card.List) is not { } inForce) return null;
        return new ChannelOffer
        {
            Id = offer.Id,
            TenantId = offer.TenantId,
            ConnectionId = offer.ConnectionId,
            VariantId = offer.VariantId,
            ListPrice = inForce.ListPrice,
            SalePrice = inForce.SalePrice,
            Currency = offer.Currency,
            VatRate = offer.VatRate,
            VatInclusion = offer.VatInclusion,
            RoundingMode = offer.RoundingMode,
            SafetyStock = offer.SafetyStock,
            Status = offer.Status,
            PriceVersion = offer.PriceVersion,
            LastPriceHash = offer.LastPriceHash,
            LastStockProjectionVersion = offer.LastStockProjectionVersion,
            LastSentCode = offer.LastSentCode,
            LastSentQuantity = offer.LastSentQuantity,
            LastSentSalePrice = offer.LastSentSalePrice,
            LastSentListPrice = offer.LastSentListPrice,
            LastSentAt = offer.LastSentAt,
            FollowsPanelPrice = offer.FollowsPanelPrice,
            Version = offer.Version
        };
    }

    // The PTT AVM price of an offer (VAT inclusive, two decimals) as both the price-stock send and the product publication
    // price it, so the product price and each variant's difference come from one function (review of 18 Nov 2026). 0: none.
    internal static decimal PttAvmPriceInForce(ChannelOffer offer, CatalogVariant variant, IReadOnlyDictionary<Guid, (decimal? Sale, decimal? List)> cards) =>
        PricedInForce(PlatformCodes.PttAvm, offer, variant, cards) is { } inForce ? PttAvmPriceInventoryRules.Price(OutboundSalePrice(inForce)) : 0m;

    internal static decimal PttAvmPriceInForce(ChannelOffer offer, ProductVariant variant, IReadOnlyDictionary<Guid, (decimal? Sale, decimal? List)> cards) =>
        PricedInForce(PlatformCodes.PttAvm, offer, variant, cards) is { } inForce ? PttAvmPriceInventoryRules.Price(OutboundSalePrice(inForce)) : 0m;

    // The outbound prices in force of a Trendyol, Hepsiburada or Shopify line, with whether they can be sent; without a
    // price in force, the stored outbound prices (left out of the request).
    internal static (decimal ListPrice, decimal SalePrice, bool Known) OutboundInForce(string platformCode, ChannelOffer offer,
        ProductVariant variant, IReadOnlyDictionary<Guid, (decimal? Sale, decimal? List)> cards, decimal storedList, decimal storedSale)
    {
        if (PricedInForce(platformCode, offer, variant, cards) is not { } inForce) return (storedList, storedSale, false);
        var sale = OutboundSalePrice(inForce);
        var list = OutboundListPrice(inForce);
        return sale > 0 && list >= sale ? (list, sale, true) : (storedList, storedSale, false);
    }

    // The platforms whose offers the line below judges (the Trendyol, Hepsiburada and Shopify build): the only check there
    // that raises CHANNEL_OFFER_INVALID.
    internal static readonly string[] StandardOfferPlatforms = [PlatformCodes.Trendyol, PlatformCodes.Hepsiburada, PlatformCodes.Shopify];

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
    internal static (decimal ListPrice, decimal SalePrice, bool Known) PazaramaInForce(ChannelOffer offer, ProductVariant variant, IReadOnlyDictionary<Guid, (decimal? Sale, decimal? List)> cards)
    {
        var inForce = PricedInForce(PlatformCodes.Pazarama, offer, variant, cards);
        var (listPrice, salePrice) = inForce is null ? PazaramaPrices(offer) : PazaramaPrices(inForce);
        return (listPrice, salePrice, inForce is not null && salePrice > 0);
    }

    // Pazaryeri Karşılaştırması: the list and sale price the price-stock send would carry for this offer on this marketplace
    // (the price in force: Özel Fiyat or the panel price, each platform's outbound VAT and rounding); null where the send
    // would carry none (no price in force; PTT AVM holds one price, no list price).
    internal static (decimal? ListPrice, decimal? SalePrice) ComparisonPrices(string platformCode, ChannelOffer offer, ProductVariant variant, IReadOnlyDictionary<Guid, (decimal? Sale, decimal? List)> cards)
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

    // Whether a Trendyol, Hepsiburada or Shopify line is left out as CHANNEL_OFFER_INVALID: another currency than TRY, or on
    // Trendyol no price in force (owner, 18 Nov 2026: "0 TL'liler fiyatsız kalsın"). The send and the orphaned-issue pass
    // (OrphanedOperationalIssues.ResolveClearedOffersAsync) ask this one function.
    internal static bool StandardOfferRefused(string platformCode, ChannelOffer offer, ProductVariant variant, IReadOnlyDictionary<Guid, (decimal? Sale, decimal? List)> cards) =>
        !string.Equals(offer.Currency, "TRY", StringComparison.OrdinalIgnoreCase)
        || string.Equals(platformCode, PlatformCodes.Trendyol, StringComparison.OrdinalIgnoreCase) && !OutboundInForce(platformCode, offer, variant, cards, 0m, 0m).Known;

    // The prices that leave the panel: VAT added for an offer kept without VAT, two decimals.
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
        $"MAIN stok kaydı olmayan {skus.Count} aktif teklif fiyat-stok gönderimine alınmadı: {string.Join(", ", skus.Take(10))}{(skus.Count > 10 ? ", …" : "")}. Bu varyantlar için stok kaydı oluşturun.";

    private static ServiceResult<PriceInventoryDraft> MissingInventory(IReadOnlyList<string> skus) =>
        ServiceResult<PriceInventoryDraft>.Fail("INVENTORY_REQUIRED", MissingInventoryMessage(skus), 422);

    private static ServiceResult<PriceInventoryDraft> NoChanges(IReadOnlyList<string> missingInventory) =>
        ServiceResult<PriceInventoryDraft>.Fail("NO_EXTERNAL_CHANGES", "Pazaryerine gönderilecek yeni fiyat veya stok değişikliği yok." + (missingInventory.Count > 0 ? " " + MissingInventoryMessage(missingInventory) : ""), 409);

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}

internal static class N11PriceInventoryRules
{
    public const int MaxSkusPerRequest = 1000;
    public const int MaxQuantity = 999_999;
    public const string Integrator = "Ravencia";

    public static decimal Price(decimal value) => decimal.Round(value, 2, MidpointRounding.AwayFromZero);

    public static decimal Quantity(decimal available) => Math.Clamp(decimal.Floor(Math.Max(0, available)), 0, MaxQuantity);

    // n11 rejects comma decimals and more than two decimal places, so prices
    // are written as invariant numbers carrying exactly two decimals.
    public static string Payload(IReadOnlyList<PriceInventoryPushLine> lines)
    {
        var skus = new JsonArray();
        foreach (var line in lines)
        {
            var sku = new JsonObject { ["stockCode"] = line.Barcode };
            // A stock change alone carries no price: n11 updates only the fields a SKU carries.
            if (!line.PriceOmitted)
            {
                sku["listPrice"] = TwoDecimals(line.ListPrice);
                sku["salePrice"] = TwoDecimals(line.SalePrice);
            }
            // n11depom SKUs take a price update only ("yalnızca fiyat güncellemesi yapılabilir"): no quantity at all.
            if (!line.QuantityOmitted) sku["quantity"] = (int)Quantity(line.Quantity);
            sku["currencyType"] = "TL";
            skus.Add(sku);
        }
        return new JsonObject { ["payload"] = new JsonObject { ["integrator"] = Integrator, ["skus"] = skus } }.ToJsonString();
    }

    internal static decimal TwoDecimals(decimal value) =>
        decimal.Parse(Price(value).ToString("0.00", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
}
