using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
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
    // The stock code Hepsiburada lists a variant under, where its link keeps one: the items carry it in place of the panel's code.
    [System.Text.Json.Serialization.JsonIgnore] public IReadOnlyDictionary<Guid, string>? ListedSkus { get; init; }
    // The optional field values the attribute list goes without (no current value mapping, never sent there before): a warning.
    [System.Text.Json.Serialization.JsonIgnore] public IReadOnlyList<PublicationLeftOutValue>? LeftOutValues { get; init; }
    // The picked fields that stay behind because the marketplace takes them only with every required attribute (RequiredAttributeGaps).
    [System.Text.Json.Serialization.JsonIgnore] public ProductUpdateHeld? Held { get; init; }
}

internal sealed class ProductUpdateComposer(AppDbContext db, IConfiguration configuration, TimeProvider? timeProvider = null)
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
    // run: the publish window's check of a Trendyol card that goes as an update (PublicationDryRun); null for a send.
    public async Task<ServiceResult<ProductUpdateDraft>> BuildAsync(Guid tenantId, Guid productId, Guid connectionId, CancellationToken cancellationToken, ProductUpdateSections? sections = null, PublicationDryRun? run = null)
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
        // An empty required attribute stops only what carries the attributes: the whole card of an unapproved product and the
        // attribute list (owner, 23 Dec 2026). The publish check (run) lists it as Yayınla would.
        var gaps = run is null ? new RequiredAttributeGaps() : null;
        var create = await new ProductPublicationComposer(db, configuration, run?.Shared, timeProvider)
            .BuildAsync(tenantId, productId, connectionId, cancellationToken, contentSplitAllowed: true, desiRequired: false, salesDataOptional: true, run: run, gaps: gaps);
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
        ProductUpdateHeld? stays = null;
        if (gaps is { Any: true })
        {
            var unapproved = contentId is null && !splitContents;
            var others = sections with { ContentParts = sections.ContentFields with { Attributes = false } };
            var nothingElse = !others.ContentFields.Any && !others.Variants && !others.Delivery;
            if (unapproved || sections.ContentFields.Attributes && nothingElse)
                return gaps.Refusal("Trendyol", whole: unapproved);
            if (sections.ContentFields.Attributes) (sections, stays) = (others, gaps.HeldAttributes());
            draft = draft with { PayloadJson = WithoutAttributes(draft.PayloadJson) };
        }
        if (SalesDataIssue(draft, sections) is { } salesDataIssue)
            return ServiceResult<ProductUpdateDraft>.Fail(salesDataIssue.Code, salesDataIssue.Message, salesDataIssue.Status, salesDataIssue.FieldErrors);
        // The attribute list goes without an optional field's unmapped value (a warning, LeftOutValues) unless Trendyol may hold it.
        var leftOut = SendsAttributeList(draft, sections, unapproved: contentId is null && !splitContents) ? draft.LeftOutValues : [];
        if (await PublicationLeftOutHistory.MayHoldAsync(db, tenantId, connectionId, productId, leftOut, (timeProvider ?? TimeProvider.System).GetUtcNow(), cancellationToken) is { Count: > 0 } held)
            return ServiceResult<ProductUpdateDraft>.Fail(PublicationValueRefusal.Code, PublicationValueRefusal.WouldDelete("Trendyol", held), 422).On(held);
        if (DesiMissingSku(draft, sections, unapproved: contentId is null && !splitContents) is { } missingDesiSku)
            return ServiceResult<ProductUpdateDraft>.Fail("DESI_REQUIRED", ProductPublicationComposer.DesiMissingMessage(missingDesiSku), 422);
        var publication = Split(productId, contentId, draft.PayloadJson, sections, splitContents);
        // The attribute list stayed behind and the rest has nothing to send: both reasons are the answer.
        if (stays is not null && publication.Error?.Code == NothingToSendCode) return gaps!.Refusal("Trendyol", whole: false, publication.Error.Message);
        if (!publication.Succeeded) return ServiceResult<ProductUpdateDraft>.Fail(publication.Error!.Code, publication.Error.Message, publication.Error.Status);
        return ServiceResult<ProductUpdateDraft>.Ok(new(draft.ProfileId, publication.Value!, draft.Variants) { LeftOutValues = leftOut.Count > 0 ? leftOut : null, Held = stays });
    }

    // Why the update cannot go when it sends a VAT rate: VAT Oranı picked and a variant without a usable offer. The
    // unapproved update sends no price or stock (UnapprovedUpdatePayload), so it needs none either; a field the card
    // lacks is left out there.
    internal static ServiceError? SalesDataIssue(ProductPublicationDraft draft, ProductUpdateSections sections) =>
        sections.VariantFields.VatRate ? draft.SalesDataIssue : null;

    // Whether the update sends the attribute list while the card has an optional field's value Trendyol cannot take
    // (ProductPublicationDraft.LeftOutValues): Trendyol replaces the whole list ("Attribute'lardan herhangi biri güncellenecekse tüm
    // attribute ve değerleri gönderilmelidir", offline trendyol-api-son.md ~258, ~31722), so a list without that value would delete it
    // there if Trendyol holds it. The whole card of an unapproved product always sends the list; an approved one when Özellikler was
    // picked. It then stops only for the values Trendyol may hold (PublicationLeftOutHistory: never sent by the panel goes on).
    internal static bool SendsAttributeList(ProductPublicationDraft draft, ProductUpdateSections sections, bool unapproved) =>
        draft.LeftOutValues.Count > 0 && (unapproved || sections.ContentFields.Attributes);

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

    // The job keeps the create payload beside its requests: an incomplete attribute list is not kept there either, so it can
    // never be sent nor read as a list Trendyol was sent (PublicationLeftOutHistory).
    private static string WithoutAttributes(string createPayloadJson)
    {
        var root = JsonNode.Parse(createPayloadJson)!;
        foreach (var item in root["items"]!.AsArray().OfType<JsonObject>()) item.Remove("attributes");
        return root.ToJsonString();
    }

    internal const string NothingToSendCode = "PRODUCT_UPDATE_NOTHING_TO_SEND";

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
            return ServiceResult<ProductUpdatePublication>.Fail(NothingToSendCode, sections.Delivery && !sections.ContentFields.Any && !sections.VariantFields.Any
                ? RequiredAttributeGaps.DeliveryEmptyMessage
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
