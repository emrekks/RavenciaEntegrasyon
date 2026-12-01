using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MarketplaceHub.Application;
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
        var create = await new ProductPublicationComposer(db, configuration).BuildAsync(tenantId, productId, connectionId, cancellationToken);
        if (!create.Succeeded) return ServiceResult<ProductUpdateDraft>.Fail(create.Error!.Code, create.Error.Message, create.Error.Status, create.Error.FieldErrors);
        var draft = create.Value!;
        var merchantId = await db.PlatformConnections.AsNoTracking()
            .Where(connection => connection.TenantId == tenantId && connection.Id == connectionId && connection.PlatformCode == "HEPSIBURADA")
            .Select(connection => connection.ExternalStoreId)
            .SingleOrDefaultAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(merchantId)) return ServiceResult<ProductUpdateDraft>.Fail("HEPSIBURADA_CONNECTION_REQUIRED", "Hepsiburada bağlantısı bulunamadı.", 404);

        var variantIds = draft.Variants.Select(variant => variant.VariantId).ToArray();
        var remoteLinks = await db.MarketplaceVariantLinks.AsNoTracking()
            .Where(link => link.TenantId == tenantId && link.ConnectionId == connectionId && variantIds.Contains(link.VariantId))
            .ToDictionaryAsync(link => link.VariantId, link => link.ExternalId, cancellationToken);
        var composed = ComposeItems(draft.PayloadJson, draft.Variants, remoteLinks);
        if (!composed.Succeeded) return ServiceResult<ProductUpdateDraft>.Fail(composed.Error!.Code, composed.Error.Message, composed.Error.Status);
        var (items, linked, unlinked) = composed.Value!;
        IReadOnlyList<ProductUpdateSkippedVariant> skipped = unlinked.Count == 0 ? [] : await SkippedVariantsAsync(tenantId, unlinked, cancellationToken);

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
            dispatchJson = DispatchTimePayload(merchantId, linked.Select(variant => (remoteLinks[variant.VariantId], variant.Sku)), ProductPublicationComposer.DeliveryDays(listingDays, productDays));
        }
        if (payloadJson is null && dispatchJson is null)
            return ServiceResult<ProductUpdateDraft>.Fail("PRODUCT_UPDATE_NOTHING_TO_SEND", "Seçilen ürün bilgileri için Hepsiburada'ya gönderilecek değer yok (ürün kartında teslimat süresi yok).", 422);
        var productLinkExists = await db.MarketplaceProductLinks.AsNoTracking().AnyAsync(link => link.TenantId == tenantId && link.ConnectionId == connectionId && link.ProductId == productId, cancellationToken);
        var mode = productLinkExists ? "APPROVED" : "UNAPPROVED";
        // The left-out variants are part of what the job is (it names them in its result), so they are part of its hash;
        // a card with none left out hashes as before.
        var update = new ProductUpdatePublication(productId, mode, Hash(PayloadIdentity(payloadJson, dispatchJson, unlinked.Select(variant => variant.VariantId))),
            mode == "UNAPPROVED" ? payloadJson ?? empty : empty, mode == "APPROVED" ? payloadJson ?? noItems : noItems, noItems, dispatchJson ?? noItems);
        // Variants holds the variants the update sends: the job settles and records only those, and the card's other
        // variants keep their state (CatalogService writes the payload hash to the sent ones alone).
        return ServiceResult<ProductUpdateDraft>.Ok(new(draft.ProfileId, update, linked) { SkippedVariants = skipped, SkippedVariantIds = [.. unlinked.Select(variant => variant.VariantId)] });
    }

    internal static string PayloadIdentity(string? payloadJson, string? dispatchJson, IEnumerable<Guid> leftOutVariantIds)
    {
        var identity = string.Join("\n", payloadJson ?? "", dispatchJson ?? "");
        var leftOut = leftOutVariantIds.Select(id => id.ToString("N")).Order(StringComparer.Ordinal).ToList();
        return leftOut.Count == 0 ? identity : identity + "\nnot-sent:" + string.Join(",", leftOut);
    }

    internal sealed record ComposedItems(IReadOnlyList<Dictionary<string, object?>> Items, IReadOnlyList<PublicationVariantDraft> Linked, IReadOnlyList<PublicationVariantDraft> Unlinked);

    // The ticket-api items of the card's variants Hepsiburada holds (a non-empty HB code link), in the card's variant
    // order. A variant without a link is not on Hepsiburada yet (a new size not published there): it is left out and
    // named in Unlinked, and the others still go (owner, 1 Dec 2026). A card none of whose variants is linked has
    // nothing to update and is refused. sourcePayloadJson: the publication composer's rows, one per card variant.
    internal static ServiceResult<ComposedItems> ComposeItems(string sourcePayloadJson, IReadOnlyList<PublicationVariantDraft> variants, IReadOnlyDictionary<Guid, string> hbSkus)
    {
        bool Linked(PublicationVariantDraft variant) => hbSkus.TryGetValue(variant.VariantId, out var hbSku) && !string.IsNullOrWhiteSpace(hbSku);
        var linked = variants.Where(Linked).ToList();
        var unlinked = variants.Where(variant => !Linked(variant)).ToList();
        if (linked.Count == 0)
            return ServiceResult<ComposedItems>.Fail("HEPSIBURADA_HB_SKU_REQUIRED", "Bu renk Hepsiburada'da henüz ürün olarak yok: hiçbir varyantının Hepsiburada ürün kodu (HB kodu) bağlantısı yok, güncellenecek ürün bulunamadı. Önce Yayınla ile Hepsiburada'ya gönderin.", 409);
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
            items.Add(UpdateItem(hbSkus[variant.VariantId], variant.Sku, ReadAttributes(sourceItem)));
        }
        return ServiceResult<ComposedItems>.Ok(new(items, linked, unlinked));
    }

    // The variants left out, each named by its option values in the card's option order ("Lacivert / 2XL").
    private async Task<IReadOnlyList<ProductUpdateSkippedVariant>> SkippedVariantsAsync(Guid tenantId, IReadOnlyList<PublicationVariantDraft> unlinked, CancellationToken cancellationToken)
    {
        var ids = unlinked.Select(variant => variant.VariantId).ToArray();
        var rows = await (from assignment in db.VariantOptionValues.AsNoTracking()
                          join option in db.ProductOptions.AsNoTracking() on assignment.OptionId equals option.Id
                          join value in db.ProductOptionValues.AsNoTracking() on assignment.OptionValueId equals value.Id
                          where assignment.TenantId == tenantId && ids.Contains(assignment.VariantId)
                          select new { assignment.VariantId, option.SortOrder, option.Label, Value = value.Label })
            .ToListAsync(cancellationToken);
        var options = rows.GroupBy(row => row.VariantId).ToDictionary(group => group.Key, group => OptionsLabel(group.Select(row => (row.SortOrder, row.Label, row.Value))));
        return [.. unlinked.Select(variant => SkippedVariant(variant.Sku, options.GetValueOrDefault(variant.VariantId)))];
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
    // warranty is left out, never sent as null or empty: a card without one keeps the warranty Hepsiburada holds.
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
        updateItem["desi"] = String(attributes, "kg");
        for (var imageIndex = 1; imageIndex <= 10; imageIndex++)
        {
            var image = String(attributes, $"Image{imageIndex}");
            if (!string.IsNullOrWhiteSpace(image)) updateItem[$"image{imageIndex}"] = image;
        }
        if (!string.IsNullOrWhiteSpace(String(attributes, "Video1"))) updateItem["video"] = String(attributes, "Video1");
        return updateItem;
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
