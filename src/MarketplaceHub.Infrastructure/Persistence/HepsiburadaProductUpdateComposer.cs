using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

internal sealed class HepsiburadaProductUpdateComposer(AppDbContext db, IConfiguration configuration)
{
    // sections: Hepsiburada is the product package (ticket-api), Delivery the dispatch time (listing shipping-info upload);
    // null is both.
    public async Task<ServiceResult<ProductUpdateDraft>> BuildAsync(Guid tenantId, Guid productId, Guid connectionId, CancellationToken cancellationToken, ProductUpdateSections? sections = null)
    {
        sections ??= ProductUpdateSections.All;
        var gaps = new RequiredAttributeGaps();
        // A narrow pick: its fields without the category, attributes, price and stock the whole package needs.
        var create = sections.HepsiburadaNarrow is { } narrow
            ? await new HepsiburadaProductPublicationComposer(db, configuration).BuildNarrowAsync(tenantId, productId, connectionId, narrow, cancellationToken)
            : await new ProductPublicationComposer(db, configuration).BuildAsync(tenantId, productId, connectionId, cancellationToken, gaps: gaps, vatRequired: sections.Hepsiburada);
        if (!create.Succeeded) return ServiceResult<ProductUpdateDraft>.Fail(create.Error!.Code, create.Error.Message, create.Error.Status, create.Error.FieldErrors);
        // The package goes only with every required attribute; the dispatch time (an upload of its own) needs none of them.
        ProductUpdateHeld? held = null;
        if (gaps.Any && sections.Hepsiburada)
        {
            if (sections.HepsiburadaNarrowWaitsForBulk) return gaps.ListPackageRefusal();
            if (!sections.Delivery) return gaps.Refusal("Hepsiburada", whole: true);
            held = gaps.HeldPackage([.. ProductUpdateFields.SupportedBy(PlatformCodes.Hepsiburada).Where(field => field != ProductUpdateFields.Delivery)]);
            sections = sections with { Hepsiburada = false };
        }
        var draft = create.Value!;
        var merchantId = await db.PlatformConnections.AsNoTracking()
            .Where(connection => connection.TenantId == tenantId && connection.Id == connectionId && connection.PlatformCode == PlatformCodes.Hepsiburada)
            .Select(connection => connection.ExternalStoreId)
            .SingleOrDefaultAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(merchantId)) return ServiceResult<ProductUpdateDraft>.Fail("HEPSIBURADA_CONNECTION_REQUIRED", "Hepsiburada bağlantısı bulunamadı.", 404);

        var variantIds = draft.Variants.Select(variant => variant.VariantId).ToArray();
        var links = await db.MarketplaceVariantLinks.AsNoTracking()
            .Where(link => link.TenantId == tenantId && link.ConnectionId == connectionId && variantIds.Contains(link.VariantId))
            .ToListAsync(cancellationToken);
        var applied = (await db.PriceStockSendLogs.AsNoTracking()
            .Where(log => log.TenantId == tenantId && log.ConnectionId == connectionId && variantIds.Contains(log.VariantId) && log.Result == PriceStockSendResults.Applied)
            .Select(log => log.VariantId).Distinct().ToListAsync(cancellationToken)).ToHashSet();
        // A code whose listing was never seen open (live 1 Dec 2026: RYP003T04/11/12, matched in the catalog, every update
        // refused "Bu ürün satıcının envanterinde mevcut değil") is left out like an unlinked one, with its own reason.
        var notOpen = links.Where(link => ListingNotOpen(link, applied.Contains(link.VariantId))).Select(link => link.VariantId).ToHashSet();
        // The stock code Hepsiburada lists the variant under, where it is not the panel's (as the price and stock send).
        var listedSkus = links.Where(link => !string.IsNullOrWhiteSpace(link.ExternalSku)).ToDictionary(link => link.VariantId, link => link.ExternalSku!.Trim());
        // A code the file cannot carry leaves its own variant out, not the card.
        var open = draft.Variants.Where(variant => links.Any(link => link.VariantId == variant.VariantId && !notOpen.Contains(link.VariantId)));
        var badCode = HepsiburadaListedCodes.Unsendable(open.Select(variant => (variant.VariantId, (string?)listedSkus.GetValueOrDefault(variant.VariantId, variant.Sku))));
        var remoteLinks = links.Where(link => !notOpen.Contains(link.VariantId) && !badCode.Contains(link.VariantId)).ToDictionary(link => link.VariantId, link => link.ExternalId);
        if (remoteLinks.Count == 0 && badCode.Count > 0)
            return ServiceResult<ProductUpdateDraft>.Fail(PriceStockOfferIssueCodes.HepsiburadaListingCodeInvalid, JobVariantResultPolicy.HepsiburadaListingCodeInvalidReason, 409);
        var composed = ComposeItems(draft.PayloadJson, draft.Variants, remoteLinks, sections.HepsiburadaNarrow, listedSkus);
        if (!composed.Succeeded) return ServiceResult<ProductUpdateDraft>.Fail(composed.Error!.Code, composed.Error.Message, composed.Error.Status);
        var (items, linked, unlinked) = composed.Value!;
        var skipped = unlinked.Count == 0 ? null : await SkippedVariantsAsync(tenantId, unlinked, cancellationToken, notOpen, badCode);

        var noItems = "{\"items\":[]}";
        var empty = "{}";
        // The product package goes only when one of its fields was picked; a pick of the dispatch time alone sends none.
        var payloadJson = sections.Hepsiburada ? JsonSerializer.Serialize(new { merchantId, items }) : null;
        string? dispatchJson = null;
        if (sections.Delivery)
        {
            // Teslimat Süresi: the listing's own override, else the product card's days (as Trendyol's deliveryDuration).
            var listingDays = await db.ChannelListingProfiles.AsNoTracking().Where(profile => profile.TenantId == tenantId && profile.Id == draft.ProfileId).Select(profile => profile.DeliveryTimeDays).SingleOrDefaultAsync(cancellationToken);
            var productDays = await EffectiveCatalog.Products(db).Where(product => product.TenantId == tenantId && product.Id == productId).Select(product => product.DeliveryDays).SingleOrDefaultAsync(cancellationToken);
            var dispatched = linked.Select(variant => (remoteLinks[variant.VariantId], listedSkus.GetValueOrDefault(variant.VariantId, variant.Sku)));
            dispatchJson = DispatchTimePayload(merchantId, dispatched, ProductPublicationComposer.DeliveryDays(listingDays, productDays));
        }
        // The package stayed behind for a required attribute and the card has no delivery time: both reasons are the answer.
        if (payloadJson is null && dispatchJson is null && held is not null) return gaps.Refusal("Hepsiburada", whole: true, RequiredAttributeGaps.DeliveryEmptyMessage);
        if (payloadJson is null && dispatchJson is null)
            return ServiceResult<ProductUpdateDraft>.Fail(ProductUpdateComposer.NothingToSendCode, "Seçilen ürün bilgileri için Hepsiburada'ya gönderilecek değer yok (ürün kartında teslimat süresi yok).", 422);
        var productLinkExists = await db.MarketplaceProductLinks.AsNoTracking().AnyAsync(link => link.TenantId == tenantId && link.ConnectionId == connectionId && link.ProductId == productId, cancellationToken);
        var mode = productLinkExists ? "APPROVED" : "UNAPPROVED";
        var update = new ProductUpdatePublication(productId, mode, Hash(string.Join("\n", payloadJson ?? "", dispatchJson ?? "")),
            mode == "UNAPPROVED" ? payloadJson ?? empty : empty, mode == "APPROVED" ? payloadJson ?? noItems : noItems, noItems, dispatchJson ?? noItems);
        // Variants holds the variants the update sends: the job settles and records only those, and the card's other
        // variants keep their state (CatalogService writes the payload hash to the sent ones alone).
        var skippedIds = skipped is null ? null : unlinked.Select(variant => variant.VariantId).ToList();
        return ServiceResult<ProductUpdateDraft>.Ok(new(draft.ProfileId, update, linked) { Held = held, ListedSkus = listedSkus, SkippedVariants = skipped, SkippedVariantIds = skippedIds });
    }

    internal sealed record ComposedItems(IReadOnlyList<Dictionary<string, object?>> Items, IReadOnlyList<PublicationVariantDraft> Linked, IReadOnlyList<PublicationVariantDraft> Unlinked);

    // The ticket-api items of the card's variants Hepsiburada holds (a non-empty HB code link), in the card's variant
    // order. A variant without a link is not on Hepsiburada yet (a new size not published there): it is left out and
    // named in Unlinked, and the others still go (owner, 1 Dec 2026). A card none of whose variants is linked has
    // nothing to update and is refused. sourcePayloadJson: the publication composer's rows, one per card variant. narrow: the picked fields that go alone (NarrowItem); null is the whole package.
    internal static ServiceResult<ComposedItems> ComposeItems(string sourcePayloadJson, IReadOnlyList<PublicationVariantDraft> variants, IReadOnlyDictionary<Guid, string> hbSkus,
        ProductContentParts? narrow = null, IReadOnlyDictionary<Guid, string>? listedSkus = null)
    {
        bool Linked(PublicationVariantDraft variant) => hbSkus.TryGetValue(variant.VariantId, out var hbSku) && !string.IsNullOrWhiteSpace(hbSku);
        var linked = variants.Where(Linked).ToList();
        var unlinked = variants.Where(variant => !Linked(variant)).ToList();
        if (linked.Count == 0)
            return ServiceResult<ComposedItems>
                .Fail("HEPSIBURADA_HB_SKU_REQUIRED",
                    "Bu renk Hepsiburada'da henüz ürün olarak yok: hiçbir varyantının Hepsiburada ürün kodu (HB kodu) bağlantısı yok, güncellenecek ürün bulunamadı. Önce Yayınla ile Hepsiburada'ya gönderin.",
                    409);
        if (linked.Select(variant => hbSkus[variant.VariantId]).Distinct(StringComparer.OrdinalIgnoreCase).Count() != linked.Count)
            return ServiceResult<ComposedItems>.Fail("HEPSIBURADA_HB_SKU_AMBIGUOUS", "Birden fazla varyant aynı Hepsiburada ürün koduna (HB kodu) bağlı; güncelleme durduruldu. Hepsiburada ürün eşleştirmesini kontrol edin.", 409);

        using var source = JsonDocument.Parse(sourcePayloadJson);
        if (source.RootElement.ValueKind != JsonValueKind.Array || source.RootElement.GetArrayLength() != variants.Count)
            return ServiceResult<ComposedItems>.Fail("PRODUCT_UPDATE_PAYLOAD_INVALID", "Hepsiburada ürün güncelleme kaynak satırları varyantlarla eşleşmiyor.", 422);

        var sourceBySku = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in source.RootElement.EnumerateArray())
        {
            var attributes = ReadAttributes(item);
            var merchantSku = attributes.TryGetValue("merchantSku", out var rawSku) && rawSku.ValueKind == JsonValueKind.String ? rawSku.GetString() : null;
            if (string.IsNullOrWhiteSpace(merchantSku) || !sourceBySku.TryAdd(merchantSku, item))
                return ServiceResult<ComposedItems>.Fail("PRODUCT_UPDATE_SKU_INVALID", "Hepsiburada güncellemesinde bazı varyantların stok kodu eksik ya da tekrar ediyor; stok kodlarını düzeltip yeniden deneyin.", 422);
        }

        // UpdateItem copies every value it keeps (strings, cloned attributes), so the items outlive the source document.
        var items = new List<Dictionary<string, object?>>(linked.Count);
        foreach (var variant in linked)
        {
            if (!sourceBySku.TryGetValue(variant.Sku, out var sourceItem))
                return ServiceResult<ComposedItems>.Fail("PRODUCT_UPDATE_SKU_MISMATCH", "Hepsiburada güncellemesindeki bir stok kodu paneldeki varyantla eşleşmiyor; stok kodlarını kontrol edip yeniden deneyin.", 422);
            var attributes = ReadAttributes(sourceItem);
            var listedSku = listedSkus?.GetValueOrDefault(variant.VariantId) ?? variant.Sku;
            var item = narrow is null ? UpdateItem(hbSkus[variant.VariantId], listedSku, attributes) : NarrowItem(hbSkus[variant.VariantId], listedSku, attributes, narrow);
            if (narrow is { Title: true } && !item.ContainsKey("productName") || narrow is { Description: true } && !item.ContainsKey("productDescription"))
                return ServiceResult<ComposedItems>.Fail("PRODUCT_UPDATE_TEXT_REQUIRED", $"'{variant.Sku}' için Hepsiburada'ya gidecek ürün adı ya da açıklama boş; boş değer Hepsiburada'dakini silebileceği için gönderilmedi.", 422);
            if (narrow is { Images: true } && !item.ContainsKey("image1"))
                return ServiceResult<ComposedItems>.Fail("PRODUCT_MEDIA_PUBLIC_URL_REQUIRED", $"'{variant.Sku}' için Hepsiburada'ya gidecek görsel yok; görselsiz istek mevcut görselleri silebileceği için gönderilmedi.", 422);
            items.Add(item);
        }
        return ServiceResult<ComposedItems>.Ok(new(items, linked, unlinked));
    }

    // The variants left out, each named by its option values in the card's option order ("Lacivert / 2XL").
    // A link whose listing was never seen open: waiting for it (LISTING_PENDING), or refused as an unknown listing
    // (SUSPECT/REJECTED with a ListingNotFound-like reason) without any listing read, lookup found or applied price/stock
    // line. A link ever seen live is updated as before.
    internal static bool ListingNotOpen(MarketplaceVariantLink link, bool priceStockApplied)
    {
        if (link.HealthStatus == MarketplaceVariantLinkHealth.ListingPending) return true;
        var refusedUnknown = link.HealthStatus is MarketplaceVariantLinkHealth.Suspect or MarketplaceVariantLinkHealth.Rejected && MarketplaceVariantLinkHealth.MeansUnknownCode(null, link.HealthReason);
        var everLive = link.SaleStateReadAt is not null || link.LastLookupOutcome == MarketplaceListingLookupOutcome.Found || priceStockApplied;
        return refusedUnknown && !everLive;
    }

    private async Task<IReadOnlyList<ProductUpdateSkippedVariant>> SkippedVariantsAsync(Guid tenantId, IReadOnlyList<PublicationVariantDraft> unlinked, CancellationToken cancellationToken,
        IReadOnlySet<Guid>? notOpen = null, IReadOnlySet<Guid>? badCode = null)
    {
        var ids = unlinked.Select(variant => variant.VariantId).ToArray();
        var rows = await (from assignment in db.VariantOptionValues.AsNoTracking()
                          join option in db.ProductOptions.AsNoTracking() on assignment.OptionId equals option.Id
                          join value in db.ProductOptionValues.AsNoTracking() on assignment.OptionValueId equals value.Id
                          // The option and the value on the tenant too (ARC-011): the value's key carries the tenant and every option is its
                          // tenant's own, so the rows are the same.
                          where assignment.TenantId == tenantId && option.TenantId == tenantId && value.TenantId == tenantId && ids.Contains(assignment.VariantId)
                          select new { assignment.VariantId, option.SortOrder, option.Label, Value = value.Label })
            .ToListAsync(cancellationToken);
        var options = rows.GroupBy(row => row.VariantId).ToDictionary(group => group.Key, group => OptionsLabel(group.Select(row => (row.SortOrder, row.Label, row.Value))));
        return [.. unlinked.Select(variant => badCode?.Contains(variant.VariantId) == true
            ? new ProductUpdateSkippedVariant(variant.Sku, options.GetValueOrDefault(variant.VariantId),
                PriceStockOfferIssueCodes.HepsiburadaListingCodeInvalid, JobVariantResultPolicy.HepsiburadaListingCodeInvalidReason)
            : notOpen?.Contains(variant.VariantId) == true
            ? new ProductUpdateSkippedVariant(variant.Sku, options.GetValueOrDefault(variant.VariantId), JobVariantResultPolicy.HepsiburadaListingNotOpenCode, JobVariantResultPolicy.HepsiburadaListingNotOpenReason)
            : SkippedVariant(variant.Sku, options.GetValueOrDefault(variant.VariantId)))];
    }

    internal static ProductUpdateSkippedVariant SkippedVariant(string sku, string? options) =>
        new(sku, options, JobVariantResultPolicy.HepsiburadaNotListedCode, JobVariantResultPolicy.HepsiburadaNotListedReason);

    // "Lacivert / 2XL": the option values in their order; null when the variant has none.
    internal static string? OptionsLabel(IEnumerable<(int SortOrder, string Label, string Value)> options)
    {
        var values = options.OrderBy(option => option.SortOrder).ThenBy(option => option.Label, StringComparer.Ordinal)
            .Select(option => option.Value?.Trim()).Where(value => !string.IsNullOrEmpty(value)).ToList();
        return values.Count == 0 ? null : string.Join(" / ", values);
    }

    // The listing shipping-info upload (POST listings/merchantid/{merchantId}/shipping-info-uploads) per listing:
    // hepsiburadaSku, merchantSku and dispatchTime (whole days to hand the order to the carrier). Every other field of that
    // request (cargo companies, addresses, shipping profile) is left out, never sent empty. Null when the card holds no
    // days: an unknown dispatch time is not sent.
    internal static string? DispatchTimePayload(string merchantId, IEnumerable<(string HepsiburadaSku, string MerchantSku)> listings, int? days)
    {
        if (days is not > 0) return null;
        var items = listings.Select(listing => new Dictionary<string, object> { ["hepsiburadaSku"] = listing.HepsiburadaSku, ["merchantSku"] = listing.MerchantSku, ["dispatchTime"] = days.Value }).ToList();
        return items.Count == 0 ? null : JsonSerializer.Serialize(new { merchantId, items });
    }

    // One ticket-api item. Hepsiburada updates every field the item carries (an empty value clears it), so an unknown
    // warranty or desi is left out, never sent as null or empty: a card without one keeps the value Hepsiburada holds.
    internal static Dictionary<string, object?> UpdateItem(string hbSku, string merchantSku, IReadOnlyDictionary<string, JsonElement> attributes)
    {
        var updateItem = new Dictionary<string, object?>
        {
            ["hbSku"] = hbSku,
            ["merchantSku"] = merchantSku,
            ["productName"] = String(attributes, "UrunAdi"),
            ["productDescription"] = String(attributes, "UrunAciklamasi"),
            ["barcode"] = String(attributes, "Barcode"),
            ["attributes"] = attributes.Where(pair => !HepsiburadaProductPublicationComposer.ReservedAttributeKeys.Contains(pair.Key) && !pair.Key.StartsWith("Image", StringComparison.Ordinal))
                .ToDictionary(pair => pair.Key, pair => (object?)pair.Value.Clone(), StringComparer.Ordinal),
            ["kdv"] = String(attributes, "tax_vat_rate")
        };
        var warranty = Scalar(attributes, "GarantiSuresi");
        if (!string.IsNullOrWhiteSpace(warranty)) updateItem["warrantyPeriod"] = warranty;
        if (String(attributes, "kg") is { } desi && !string.IsNullOrWhiteSpace(desi)) updateItem["desi"] = desi;
        for (var imageIndex = 1; imageIndex <= 10; imageIndex++)
        {
            var image = String(attributes, $"Image{imageIndex}");
            if (!string.IsNullOrWhiteSpace(image)) updateItem[$"image{imageIndex}"] = image;
        }
        if (!string.IsNullOrWhiteSpace(String(attributes, "Video1"))) updateItem["video"] = String(attributes, "Video1");
        return updateItem;
    }

    // The narrow item (HepsiburadaNarrowContent): the identity (hbSku, merchantSku) and the picked ones of productName, productDescription and
    // image1..imageN, nothing else, so Hepsiburada keeps every other field as it holds it (hepsiburada-api-son.md:2817: "sadece güncellenmek
    // istenen alanların iletilmesi önemlidir"). A picked field without a value is left out here and ComposeItems then refuses the card
    // (BuildNarrowAsync already does): an empty value never goes, as it could read as clearing the field.
    internal static Dictionary<string, object?> NarrowItem(string hbSku, string merchantSku, IReadOnlyDictionary<string, JsonElement> attributes, ProductContentParts parts)
    {
        var item = new Dictionary<string, object?> { ["hbSku"] = hbSku, ["merchantSku"] = merchantSku };
        if (parts.Title && String(attributes, "UrunAdi") is { } title && !string.IsNullOrWhiteSpace(title)) item["productName"] = title;
        if (parts.Description && String(attributes, "UrunAciklamasi") is { } description && !string.IsNullOrWhiteSpace(description)) item["productDescription"] = description;
        if (!parts.Images) return item;
        for (var imageIndex = 1; imageIndex <= 10; imageIndex++)
        {
            var image = String(attributes, $"Image{imageIndex}");
            if (!string.IsNullOrWhiteSpace(image)) item[$"image{imageIndex}"] = image;
        }
        return item;
    }

    private static Dictionary<string, JsonElement> ReadAttributes(JsonElement item)
    {
        if (!item.TryGetProperty("attributes", out var attributes) || attributes.ValueKind != JsonValueKind.Object)
            return new(StringComparer.OrdinalIgnoreCase);
        return attributes.EnumerateObject().ToDictionary(property => property.Name, property => property.Value, StringComparer.OrdinalIgnoreCase);
    }

    private static string? String(IReadOnlyDictionary<string, JsonElement> attributes, string key) =>
        attributes.TryGetValue(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    // The publication writes the warranty as a number (months); a text value is read as it is.
    private static string? Scalar(IReadOnlyDictionary<string, JsonElement> attributes, string key) =>
        attributes.TryGetValue(key, out var value) ? value.ValueKind switch { JsonValueKind.String => value.GetString(), JsonValueKind.Number => value.GetRawText(), _ => null } : null;

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
