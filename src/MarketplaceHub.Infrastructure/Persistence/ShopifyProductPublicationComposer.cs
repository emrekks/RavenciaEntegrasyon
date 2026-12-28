using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Imports;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

// A model-code family (the colour cards of one brand and model code) is one Shopify product: every card's variants
// go under one handle with the cards' options merged (Renk + Beden). productSet replaces the variant list, so every
// publication of a card carries the whole family; a card's own job then records only its own variants.
internal sealed class ShopifyProductPublicationComposer(AppDbContext db, IConfiguration configuration, PublicationSharedReads? shared = null)
{
    internal const string MetafieldNamespace = "marketplacehub";
    internal const string ProductIdMetafieldKey = "ravencia_product_id";
    internal const string FamilyMetafieldKey = "ravencia_family_key";
    internal const string PayloadHashMetafieldKey = "payload_hash";
    private const int MaximumVariantCount = 250;
    private const int MaximumFileCount = 250;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    public async Task<ServiceResult<ProductPublicationDraft>> BuildAsync(Guid tenantId, Guid productId, Guid connectionId, CancellationToken cancellationToken, PublicationDryRun? run = null)
    {
        var product = await EffectiveCatalog.Products(db).SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == productId, shared, cancellationToken);
        if (product is null) return Fail("PRODUCT_NOT_FOUND", "Ürün kaydı bulunamadı.", 404);
        if (product.Status == ProductStatus.Archived) return Fail("PRODUCT_ARCHIVED", "Arşivlenmiş ürün yayınlanamaz.");
        if (product.Status == ProductStatus.Draft) return Fail(ProductDraftPolicy.SendBlockedCode, ProductDraftPolicy.SendBlockedMessage);

        var profile = run.ProfileOf(await db.ChannelListingProfiles.AsNoTracking()
            .SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ProductId == productId && x.ConnectionId == connectionId, cancellationToken), tenantId, productId, connectionId);
        if (profile is null) return Fail("LISTING_PROFILE_REQUIRED", MissingPublicationMessage);
        if (!profile.Enabled) return Fail("LISTING_PROFILE_DISABLED", "Bu mağazadaki Shopify yayın kaydı devre dışı; yayın işi oluşturulamaz.");

        var modelCode = await db.ProductVariants.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ProductId == productId && x.ModelCode != null)
            .OrderBy(x => x.SortOrder).ThenBy(x => x.Id)
            .Select(x => x.ModelCode)
            .FirstOrDefaultAsync(shared, cancellationToken);
        var familyKey = ProductFamilyKeyPolicy.FamilyKey(productId, product.BrandId, modelCode);
        // Model Kaydı Faz 2: the family by the card's model (FamilyId), with the model-code rule for cards not linked yet.
        var familyIds = await ProductModelLinks.FamilyAwareAsync(db, tenantId, product.FamilyId,
            await ProductFamilyScope.ProductIdsAsync(db, tenantId, product.BrandId, modelCode, db.ProductVariants.AsNoTracking(), cancellationToken, shared: shared),
            db.Products.AsNoTracking(), cancellationToken, shared: shared);
        if (!familyIds.Contains(productId)) familyIds.Add(productId);
        // Card order is creation order (the id breaks a tie), so the colours keep one order on every publication.
        var members = await EffectiveCatalog.Products(db)
            .Where(x => x.TenantId == tenantId && familyIds.Contains(x.Id) && x.Status == ProductStatus.Active) // never an archived card or a draft
            .OrderBy(x => x.CreatedAt).ThenBy(x => x.Id)
            .ToListAsync(shared, cancellationToken);
        var lead = members[0];
        var memberIds = members.Select(x => x.Id).ToArray();
        var workspace = await db.Tenants.AsNoTracking().Where(x => x.Id == tenantId).Select(x => new { x.Code, x.DisplayName }).FirstOrDefaultAsync(shared, cancellationToken)
            ?? throw new InvalidOperationException("The workspace of the published card does not exist.");
        var handle = ShopifyHandle(workspace.Code, productId, familyKey);
        if (await ShopifyMovedAddress.IsMovedAsync(db, tenantId, connectionId, memberIds, handle, cancellationToken))
            if (run.Stops(Fail(ShopifyMovedAddress.RefusalCode, ShopifyMovedAddress.Message, 409)) is { } moved) return moved;
        var leadProfile = await db.ChannelListingProfiles.AsNoTracking()
            .SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ProductId == lead.Id, cancellationToken);

        // The product type sent is the one the panel category is mapped to on this store (Eşleştirmeler › Kategori Eşleme ›
        // Shopify), like every other marketplace's category; without a mapping nothing is sent and nothing is mapped here
        // (owner decision 14 Nov 2026: the panel category name went out as the product type before).
        var productType = lead.CategoryId is Guid leadCategoryId ? await MappedProductTypeAsync(db, tenantId, connectionId, leadCategoryId, cancellationToken, shared) : null;
        if (productType is null)
            if (run.Stops(Fail(CategoryMappingRequiredCode, CategoryMappingRequiredMessage, field: "categoryId")) is { } refusal) return refusal;

        var title = (leadProfile?.TitleOverride ?? lead.Title).Trim();
        var description = (leadProfile?.DescriptionOverride ?? lead.Description).Trim();
        if (title.Length is < 1 or > 255)
            if (run.Stops(Fail("PRODUCT_TITLE_INVALID", "Shopify ürün adı 1-255 karakter olmalıdır.", field: "title")) is { } refusal) return refusal;
        if (description.Length is < 1 or > 30000)
            if (run.Stops(Fail("PRODUCT_DESCRIPTION_INVALID", "Shopify ürün açıklaması 1-30000 karakter olmalıdır.", field: "description")) is { } refusal) return refusal;

        var memberIndex = members.Select((member, index) => (member.Id, index)).ToDictionary(x => x.Id, x => x.index);
        var variants = (await db.ProductVariants.AsNoTracking()
                .Where(x => x.TenantId == tenantId && memberIds.Contains(x.ProductId) && x.Status != ProductStatus.Archived)
                .ToListAsync(shared, cancellationToken))
            .OrderBy(x => memberIndex[x.ProductId]).ThenBy(x => x.SortOrder).ThenBy(x => x.Id)
            .ToList();
        if (VariantsError(members, variants) is { } variantsError) return variantsError;

        var variantIds = variants.Select(variant => variant.Id).ToArray();
        var optionRows = await (from variantOption in db.VariantOptionValues.AsNoTracking()
                                join option in db.ProductOptions.AsNoTracking() on new { variantOption.TenantId, variantOption.OptionId } equals new { option.TenantId, OptionId = option.Id }
                                join optionValue in db.ProductOptionValues.AsNoTracking() on new { variantOption.TenantId, variantOption.OptionValueId } equals new { optionValue.TenantId, OptionValueId = optionValue.Id }
                                where variantOption.TenantId == tenantId && variantIds.Contains(variantOption.VariantId) && memberIds.Contains(option.ProductId)
                                select new { variantOption.VariantId, option.ProductId, option.Label, OptionSort = option.SortOrder, ValueLabel = optionValue.Label, ValueSort = optionValue.SortOrder })
            .ToListAsync(shared, cancellationToken);
        List<ShopifyOptionPlanError>? broken = run is null ? null : [];
        var optionPlan = PlanOptions(variants.Select(variant =>
        {
            var values = optionRows.Where(row => row.VariantId == variant.Id && row.ProductId == variant.ProductId)
                .Select(row => new ShopifyOptionValue(row.Label, row.OptionSort, row.ValueLabel, row.ValueSort))
                .ToList();
            return new ShopifyVariantOptionRow(
                variant.Id,
                variant.Sku.Trim(),
                memberIndex[variant.ProductId],
                values.Count > 0 ? values : SignatureOptionValues(variant.OptionSignature, variant.SortOrder));
        }).ToList(), broken);
        foreach (var each in broken ?? [])
            if (run.StopsVariant(Fail(each.Code, each.Message, field: "variants"), each.Sku) is { } eachRefusal) return eachRefusal;
        if (optionPlan.Error is { } optionError && run.Stops(Fail(optionError.Code, optionError.Message, field: "variants")) is { } optionRefusal) return optionRefusal;

        var offers = await db.ChannelOffers.AsNoTracking()
            .Where(offer => offer.TenantId == tenantId && offer.ConnectionId == connectionId && variantIds.Contains(offer.VariantId) && offer.Status == "ACTIVE")
            .ToDictionaryAsync(offer => offer.VariantId, cancellationToken);
        run.OffersOf(offers, variantIds);
        var modelVatRates = members.ToDictionary(x => x.Id, x => x.VatRate);
        var inventories = await db.InventoryItems.AsNoTracking()
            .Where(inventory => inventory.TenantId == tenantId && variantIds.Contains(inventory.VariantId) && inventory.LocationCode == "MAIN")
            .ToDictionaryAsync(inventory => inventory.VariantId, cancellationToken);
        if (variants.FirstOrDefault(variant => !offers.ContainsKey(variant.Id)) is { } unpriced)
            if (run.Stops(Fail("CHANNEL_OFFER_REQUIRED", $"Shopify için her varyantta etkin fiyat teklifi tanımlanmalıdır; '{unpriced.Sku}' ({MemberTitle(members, unpriced.ProductId)}) için yok.")) is { } unoffered) return unoffered;
        if (variants.FirstOrDefault(variant => !inventories.ContainsKey(variant.Id)) is { } unstocked)
            if (run.Stops(Fail("INVENTORY_REQUIRED", $"Shopify için her varyantta MAIN stok kaydı gerekir; '{unstocked.Sku}' ({MemberTitle(members, unstocked.ProductId)}) için yok.")) is { } unrecorded) return unrecorded;

        var brand = lead.BrandId is Guid brandId
            ? await db.Brands.AsNoTracking().Where(item => item.TenantId == tenantId && item.Id == brandId).Select(item => item.Name).SingleOrDefaultAsync(shared, cancellationToken)
            : null;

        var mediaRows = await (from media in db.ProductMedia.AsNoTracking()
                               join asset in db.FileAssets.AsNoTracking() on media.FileAssetId equals asset.Id
                               where media.TenantId == tenantId && memberIds.Contains(media.ProductId) && media.Status == "ACTIVE"
                                   && asset.TenantId == tenantId && asset.Status == "ACTIVE" && asset.ArchivedAt == null
                                   && (asset.Classification == "PRODUCT_MEDIA_URL" || asset.Classification == "PRODUCT_MEDIA")
                               orderby media.SortOrder, media.Id
                               select new { media.ProductId, media.VariantId, media.SortOrder, asset.Id, asset.Classification, asset.RelativePath })
            .ToListAsync(shared, cancellationToken);
        if (mediaRows.Where(media => media.Classification == "PRODUCT_MEDIA_URL").Any(media => !ProductPublicationComposer.IsPublicHttpsUrl(media.RelativePath.Trim())))
            if (run.Stops(Fail("PRODUCT_MEDIA_PUBLIC_URL_INVALID", "Shopify görsellerinin tamamı güvenli ve herkese açık HTTPS adresi olmalıdır.", field: "images")) is { } refusal) return refusal;
        var mediaUrls = mediaRows.Select(media => (media.Id, Row: new ShopifyMediaRow(media.ProductId, media.VariantId, media.SortOrder, media.Classification == "PRODUCT_MEDIA_URL"
                ? media.RelativePath.Trim()
                : ProductPublicationComposer.BuildPublicProductMediaUrl(configuration["Marketplace:PublicBaseUrl"], media.Id) ?? "")))
            .Where(media => !string.IsNullOrWhiteSpace(media.Row.Url))
            .ToList();
        // O6: every card's size chart goes last, once, like on the other marketplaces.
        var sizeChartAssetIds = (await SizeCharts.SizeChartPlacement.AssetIdsAsync(db, tenantId, memberIds, cancellationToken)).ToHashSet();
        var mediaPlan = PlanMedia(
            mediaUrls.Select(media => media.Row).ToList(),
            memberIds,
            variants.Select(variant => (variant.Id, variant.ProductId)).ToList(),
            mediaUrls.Where(media => sizeChartAssetIds.Contains(media.Id)).Select(media => media.Row.Url).ToList());
        var imageUrls = mediaPlan.ProductUrls;
        if (imageUrls.Count == 0)
            if (run.Stops(Fail("PRODUCT_MEDIA_PUBLIC_URL_REQUIRED", "Shopify yayını için en az bir HTTPS ürün görseli gerekir. Yerel görseller için Marketplace:PublicBaseUrl ayarını yapılandırın.", field: "images")) is { } refusal) return refusal;
        var files = imageUrls.Select(url => FileInput(url, title)).ToArray();

        if (run.Found<ProductPublicationDraft>() is { } unbuildable) return unbuildable;
        var plan = optionPlan.Plan!;
        var productVariants = new List<Dictionary<string, object?>>(variants.Count);
        var draftVariants = new List<PublicationVariantDraft>();
        foreach (var variant in variants)
        {
            var offer = OfferModelVat.Of(offers[variant.Id], modelVatRates.GetValueOrDefault(variant.ProductId));
            // Shopify takes no VAT rate; one is needed only to add the VAT to a price kept without it.
            if (OfferModelVat.PriceUnknown(offer, offer.VatRate) && run.StopsVariant(Fail(OfferModelVat.RequiredCode, OfferModelVat.RequiredMessage(variant.Sku)), variant.Sku) is { } unrated) return unrated;
            if (!IsCurrencyCode(offer.Currency) || offer.SalePrice <= 0 || offer.ListPrice < offer.SalePrice)
                if (run.StopsVariant(Fail("CHANNEL_OFFER_INVALID", $"'{variant.Sku}' için geçerli para birimi ve listPrice >= salePrice > 0 kuralı gerekir."), variant.Sku) is { } refusal) return refusal;
            if (offer.SalePrice > 999999999999m || offer.ListPrice > 999999999999m)
                if (run.StopsVariant(Fail("CHANNEL_OFFER_INVALID", $"'{variant.Sku}' fiyatı Shopify sınırını aşıyor."), variant.Sku) is { } refusal) return refusal;
            var publishable = InventoryProjection.ChannelPublishable(inventories[variant.Id].Available, offer.SafetyStock);
            if (publishable < 0 || publishable > int.MaxValue)
                if (run.StopsVariant(Fail("INVENTORY_QUANTITY_INVALID", $"'{variant.Sku}' için yayınlanabilir stok Shopify'ın tam sayı sınırında değil."), variant.Sku) is { } refusal) return refusal;

            if (run.Found<ProductPublicationDraft>() is not null) continue;
            var sku = variant.Sku.Trim();
            var barcode = variant.Barcode?.Trim();
            var salePrice = PriceInventoryComposer.OutboundSalePrice(offer);
            var listPrice = PriceInventoryComposer.OutboundListPrice(offer);
            var variantImage = mediaPlan.VariantUrls.GetValueOrDefault(variant.Id);
            productVariants.Add(VariantInput(sku, barcode, salePrice, listPrice, publishable, plan.VariantValues[variant.Id], variantImage, title));
            // This card's job records only this card's variants; the family's other cards have jobs of their own.
            if (variant.ProductId == productId) draftVariants.Add(new(variant.Id, sku, barcode ?? string.Empty));
        }

        if (run.Found<ProductPublicationDraft>() is { } found) return found;
        var descriptionHtml = DescriptionHtml(description);
        var metafields = new List<ShopifyMetafieldInput> { Metafield(ProductIdMetafieldKey, lead.Id.ToString("D")) };
        if (IsModelFamily(familyKey)) metafields.Add(Metafield(FamilyMetafieldKey, familyKey));
        var input = new Dictionary<string, object?>
        {
            ["title"] = title,
            ["descriptionHtml"] = descriptionHtml,
            ["handle"] = handle,
            ["productType"] = productType,
            ["vendor"] = string.IsNullOrWhiteSpace(brand) ? workspace.DisplayName.Trim() : brand.Trim(),
            ["status"] = "ACTIVE",
            ["metafields"] = metafields,
            ["productOptions"] = plan.Options.Select((option, index) => new Dictionary<string, object?>
            {
                ["name"] = option.Name,
                ["position"] = index + 1,
                ["values"] = option.Values.Select(value => new { name = value }).ToArray()
            }).ToList(),
            ["variants"] = productVariants,
            ["files"] = files
        };
        // The hash of everything else rides along as a metafield: another card of the family publishing the same
        // content is recognised in Shopify and not written again.
        var payloadHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(input, JsonOptions))));
        metafields.Add(Metafield(PayloadHashMetafieldKey, payloadHash));
        var payloadJson = JsonSerializer.Serialize(input, JsonOptions);
        return ServiceResult<ProductPublicationDraft>.Ok(new(profile.Id, string.Empty, string.Empty, payloadHash, payloadJson, draftVariants));
    }

    internal const string CategoryMappingRequiredCode = "CATEGORY_MAPPING_REQUIRED";
    // No Shopify record: the product on Shopify was matched from Shopify, not published by the panel (no record is made for
    // a Shopify import), and the panel updates only a product it published there (its owner metafield).
    internal const string MissingPublicationMessage = "Bu ürünün Shopify yayın kaydı yok: Shopify'daki ürün panelden yayınlanmadı, Shopify'dan eşleştirildi. "
        + "Panel Shopify'da yalnız kendi yayınladığı ürünü günceller; bu ürünün bilgilerini Shopify yönetim panelinden değiştirin.";
    internal const string CategoryMappingRequiredMessage = "Yayın öncesi güncel Shopify kategori eşlemesi gerekir; ürün kategorisini Eşleştirmeler › Kategori Eşleme › Shopify sekmesinden mağazanın bir ürün türüyle eşleyin.";

    // The store's product type the panel category is mapped to: a verified mapping on the current CATEGORIES list whose
    // entry (a flat product type) is still active, sent exactly as the store holds it; null when there is none.
    internal static Task<string?> MappedProductTypeAsync(AppDbContext db, Guid tenantId, Guid connectionId, Guid categoryId, CancellationToken cancellationToken, PublicationSharedReads? shared = null) =>
        (from mapping in db.CategoryMappings.AsNoTracking()
         join snapshot in db.ReferenceSnapshots.AsNoTracking() on mapping.SnapshotId equals snapshot.Id
         join item in db.ReferenceEntriesOf(tenantId) on new { mapping.SnapshotId, mapping.ExternalId } equals new { item.SnapshotId, item.ExternalId }
         where mapping.TenantId == tenantId && mapping.ConnectionId == connectionId && mapping.LocalId == categoryId && mapping.Status == "VERIFIED"
             && snapshot.TenantId == tenantId && snapshot.ConnectionId == connectionId && snapshot.ResourceType == "CATEGORIES" && snapshot.IsCurrent
             && item.TenantId == tenantId && item.ResourceType == "CATEGORIES" && item.IsActive && item.ParentExternalId == null
         select (string?)item.ExternalId)
        .FirstOrDefaultAsync(shared, cancellationToken);

    // The same handle and the same variant SKUs: prices and stock may have moved since, the variant list has not.
    internal static bool SameVariantSkus(string queuedPayloadJson, string currentPayloadJson)
    {
        static (string? Handle, string[] Skus) Read(string json)
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var handle = root.TryGetProperty("handle", out var value) ? value.GetString() : null;
            var skus = root.TryGetProperty("variants", out var variants) && variants.ValueKind == JsonValueKind.Array
                ? variants.EnumerateArray().Select(variant => variant.TryGetProperty("sku", out var sku) ? sku.GetString()?.Trim().ToUpperInvariant() ?? "" : "").Order(StringComparer.Ordinal).ToArray()
                : [];
            return (handle, skus);
        }
        try
        {
            var queued = Read(queuedPayloadJson);
            var current = Read(currentPayloadJson);
            return string.Equals(queued.Handle, current.Handle, StringComparison.Ordinal) && queued.Skus.SequenceEqual(current.Skus, StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static bool IsModelFamily(string familyKey) => familyKey.StartsWith("model:", StringComparison.Ordinal);

    // The panel keeps descriptions as rich-text HTML: that goes to Shopify as HTML, through the import allowlist. A
    // description without tags is plain text, written as one paragraph with its line breaks.
    internal static string DescriptionHtml(string description) => Regex.IsMatch(description, "<[a-zA-Z/!]")
        ? ImportedHtmlSanitizer.Sanitize(description)
        : "<p>" + WebUtility.HtmlEncode(description).Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "<br />", StringComparison.Ordinal) + "</p>";

    // A product without a model code keeps its own handle; a model family has one handle for all its cards. It starts with the workspace's
    // code, which never changes: every update finds the product by its handle.
    internal static string ShopifyHandle(string workspaceCode, Guid productId, string familyKey) => IsModelFamily(familyKey)
        ? $"{workspaceCode.ToLowerInvariant()}-model-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(familyKey)))[..20].ToLowerInvariant()}"
        : $"{workspaceCode.ToLowerInvariant()}-{productId:N}";

    // Some imported colour cards (live 2026-10-28: MZ054YNC, MZ053TCD, MZ035YNC) hold their colour and size only in
    // the variant's option signature ("Renk: Bordo | Beden: L"), with no option value rows; every other marketplace
    // reads that signature, so Shopify reads it too instead of refusing the family. Web Color is no Shopify option.
    internal static IReadOnlyList<ShopifyOptionValue> SignatureOptionValues(string? signature, int variantSortOrder) =>
        VariantOptionSignature.Parse(signature)
            .Where(option => !VariantOptionSignature.IsWebColorName(option.Key))
            .Select((option, index) => new ShopifyOptionValue(option.Key, index, option.Value, variantSortOrder))
            .ToList();

    // Shopify admin groups the variant list by the product's first option, so the colour option (Renk/Color, the
    // same names the option signature puts first) goes first; the other options keep the panel's order.
    // found: a check's list of every variant's broken option; a send (null) ends at the first.
    internal static ShopifyOptionPlanResult PlanOptions(IReadOnlyList<ShopifyVariantOptionRow> rows, List<ShopifyOptionPlanError>? found = null)
    {
        var names = rows.SelectMany(row => row.Values)
            .Where(value => !string.IsNullOrWhiteSpace(value.Option))
            .GroupBy(value => value.Option.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(group => (Name: group.First().Option.Trim(), Sort: group.Min(value => value.OptionSort)))
            .OrderBy(item => VariantOptionSignature.IsColorName(item.Name) ? 0 : 1)
            .ThenBy(item => item.Sort).ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .Select(item => item.Name)
            .ToList();
        if (names.Count > 3)
            return new(null, new("SHOPIFY_OPTION_LIMIT_EXCEEDED", $"Shopify bir üründe en fazla üç varyant seçeneği destekler; kartlarda {names.Count} seçenek var ({string.Join(", ", names)})."));
        if (names.Count == 0)
        {
            if (rows.Count > 1)
                return new(null, new("SHOPIFY_VARIANT_OPTIONS_REQUIRED", "Birden fazla varyant Shopify'da ancak renk, beden gibi bir seçenekle ayrılabilir; varyantlara seçenek değeri verin."));
            return new(new([("Title", ["Default Title"])], rows.ToDictionary(row => row.VariantId, _ => (IReadOnlyList<(string, string)>)[("Title", "Default Title")])), null);
        }

        var variantValues = new Dictionary<Guid, IReadOnlyList<(string OptionName, string Value)>>();
        var combinations = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            var values = new List<(string OptionName, string Value)>(names.Count);
            foreach (var name in names)
            {
                var matches = row.Values.Where(value => string.Equals(value.Option.Trim(), name, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(value.Value)).ToList();
                if (matches.Count != 1)
                {
                    var error = new ShopifyOptionPlanError("SHOPIFY_VARIANT_OPTIONS_REQUIRED", $"'{row.Sku}' için '{name}' seçeneğinde tek bir değer bulunmalıdır; model ailesinin tüm kartları aynı seçenekleri taşımalıdır.", row.Sku);
                    if (found is null) return new(null, error);
                    found.Add(error);
                    continue;
                }
                values.Add((name, matches[0].Value.Trim()));
            }
            if (values.Count < names.Count) continue;
            var combination = string.Join(" / ", values.Select(value => value.Value));
            if (!combinations.TryAdd(combination, row.Sku))
            {
                var error = new ShopifyOptionPlanError("SHOPIFY_VARIANT_OPTIONS_DUPLICATE", $"'{combinations[combination]}' ve '{row.Sku}' aynı seçenek değerlerini taşıyor ({combination}); Shopify bunları ayrı varyant olarak açamaz.");
                if (found is null) return new(null, error);
                found.Add(error);
            }
            variantValues[row.VariantId] = values;
        }
        if (found is { Count: > 0 }) return new(null, found[0]);

        var options = names.Select(name => (Name: name, Values: (IReadOnlyList<string>)rows
            .SelectMany(row => row.Values
                .Where(value => string.Equals(value.Option.Trim(), name, StringComparison.OrdinalIgnoreCase))
                .Select(value => (row.MemberIndex, value.ValueSort, Value: value.Value.Trim())))
            .OrderBy(item => item.MemberIndex).ThenBy(item => item.ValueSort).ThenBy(item => item.Value, StringComparer.OrdinalIgnoreCase)
            .Select(item => item.Value)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList())).ToList();
        return new(new(options, variantValues), null);
    }

    // Shopify gets every picture of the cards in the editor's order: each card's gallery (its product-level rows by sort
    // order), then any picture only a variant of it carries. The variant rows are the colour pictures and sort 0, 1, 2
    // inside each colour, so ordering them with the gallery jumbled the order (live 2026-11-01: RYP006/RYP007 went with
    // 8 of their 18 pictures, out of order, and no variant picture). A variant shows the first of its own pictures; one
    // without its own shows its card's first picture when the family has several cards, as before.
    // sizeChartUrls: the cards' size charts, which go after every other picture, once each, and stay when the list is
    // longer than Shopify takes (O6).
    internal static ShopifyMediaPlan PlanMedia(IReadOnlyList<ShopifyMediaRow> rows, IReadOnlyList<Guid> memberIds, IReadOnlyList<(Guid VariantId, Guid ProductId)> variants, IReadOnlyCollection<string>? sizeChartUrls = null)
    {
        var variantIndex = variants.Select((variant, index) => (variant.VariantId, index)).ToDictionary(x => x.VariantId, x => x.index);
        var imagesByMember = memberIds.ToDictionary(memberId => memberId, memberId => rows
            .Where(row => row.ProductId == memberId && row.VariantId is null)
            .OrderBy(row => row.SortOrder)
            .Concat(rows
                .Where(row => row.ProductId == memberId && row.VariantId is Guid variantId && variantIndex.ContainsKey(variantId))
                .OrderBy(row => variantIndex[row.VariantId!.Value]).ThenBy(row => row.SortOrder))
            .Select(row => row.Url)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList());
        var productUrls = SizeCharts.SizeChartPlacement.TakeKeepingCharts(
            memberIds.SelectMany(memberId => imagesByMember[memberId]).Distinct(StringComparer.OrdinalIgnoreCase).ToList(), MaximumFileCount, sizeChartUrls ?? []);
        var sent = productUrls.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var variantUrls = new Dictionary<Guid, string>();
        foreach (var (variantId, productId) in variants)
        {
            // The variant's first picture in the panel's order: its card's strip decides, not the variant's own numbering.
            var own = PublicationVariantMedia.InPanelOrder(
                    rows.Where(row => row.VariantId == variantId).OrderBy(row => row.SortOrder),
                    rows.Where(row => row.ProductId == productId && row.VariantId is null).OrderBy(row => row.SortOrder),
                    row => row.Url, StringComparer.OrdinalIgnoreCase)
                .Select(row => row.Url).FirstOrDefault(sent.Contains);
            var image = own ?? (memberIds.Count > 1 ? imagesByMember.GetValueOrDefault(productId)?.FirstOrDefault(sent.Contains) : null);
            if (image is not null) variantUrls[variantId] = image;
        }
        return new(productUrls, variantUrls);
    }

    private static ShopifyFileInput FileInput(string url, string alt) => new(url, "IMAGE", alt);

    private static ShopifyMetafieldInput Metafield(string key, string value) => new(MetafieldNamespace, key, "single_line_text_field", value);

    private static string MemberTitle(IReadOnlyList<CatalogCard> members, Guid productId) => members.FirstOrDefault(member => member.Id == productId)?.Title ?? productId.ToString("D");

    private static bool IsCurrencyCode(string? value) => value is { Length: 3 } && value.All(character => character is >= 'A' and <= 'Z');

    // The family's variant list against Shopify's rules: every card has a variant, the count limit, unique SKUs and valid barcodes.
    private static ServiceResult<ProductPublicationDraft>? VariantsError(IReadOnlyList<CatalogCard> members, List<ProductVariant> variants)
    {
        foreach (var member in members)
            if (!variants.Any(variant => variant.ProductId == member.Id))
                return Fail("PRODUCT_VARIANT_REQUIRED", $"Shopify yayını için '{member.Title}' kartında en az bir etkin varyant gerekir.");
        if (variants.Count > MaximumVariantCount) return Fail("PRODUCT_VARIANT_LIMIT_EXCEEDED",
            $"Shopify bağlantısı için tek yayın isteğinde en fazla {MaximumVariantCount} varyant gönderilebilir; model ailesinin kartlarında {variants.Count} varyant var.");
        if (variants.Any(variant => string.IsNullOrWhiteSpace(variant.Sku) || variant.Sku.Trim().Length > 100)) return Fail("SKU_INVALID", "Tüm Shopify varyantlarda en fazla 100 karakterlik SKU bulunmalıdır.", field: "variants");
        if (variants.Select(variant => variant.Sku.Trim()).Distinct(StringComparer.OrdinalIgnoreCase)
            .Count() != variants.Count) return Fail("SKU_DUPLICATE",
            "Shopify ürünündeki varyant SKU değerleri model ailesinin tüm kartlarında benzersiz olmalıdır.", field: "variants");
        if (variants.Any(variant => !string.IsNullOrWhiteSpace(variant.Barcode)
                && (variant.Barcode.Trim().Length > 40 || !variant.Barcode.Trim().All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_'))))
            return Fail("BARCODE_INVALID", "Shopify varyant barkodu en fazla 40 karakter olabilir ve yalnızca harf, rakam, nokta, tire veya alt çizgi içerebilir.", field: "variants");
        return null;
    }

    // One productSet variant input.
    private static Dictionary<string, object?> VariantInput(string sku, string? barcode, decimal salePrice, decimal listPrice, decimal publishable,
        IReadOnlyList<(string OptionName, string Value)> optionValues, string? variantImage, string title) => new()
        {
            ["sku"] = sku,
            // ProductVariantSetInput.barcode is deprecated (2026-10); barcodes replaces the variant's whole barcode list.
            ["barcodes"] = string.IsNullOrWhiteSpace(barcode) ? null : new[] { new { value = barcode } },
            ["price"] = salePrice.ToString("0.00", CultureInfo.InvariantCulture),
            ["compareAtPrice"] = listPrice > salePrice ? listPrice.ToString("0.00", CultureInfo.InvariantCulture) : null,
            ["inventoryItem"] = new { tracked = true, requiresShipping = true },
            ["inventoryQuantity"] = decimal.ToInt32(decimal.Truncate(publishable)),
            ["optionValues"] = optionValues.Select(value => new { optionName = value.OptionName, name = value.Value }).ToArray(),
            // The product files carry the same entry, as Shopify requires; Shopify attaches it once the media is ready.
            ["file"] = variantImage is null ? null : FileInput(variantImage, title)
        };

    private static ServiceResult<ProductPublicationDraft> Fail(string code, string message, int status = 422, string? field = null)
    {
        IReadOnlyDictionary<string, string[]>? fieldErrors = field is null ? null : new Dictionary<string, string[]> { [field] = [message] };
        return ServiceResult<ProductPublicationDraft>.Fail(code, message, status, fieldErrors);
    }
}

internal sealed record ShopifyFileInput(string OriginalSource, string ContentType, string Alt);
internal sealed record ShopifyMediaRow(Guid ProductId, Guid? VariantId, int SortOrder, string Url);
internal sealed record ShopifyMediaPlan(IReadOnlyList<string> ProductUrls, IReadOnlyDictionary<Guid, string> VariantUrls);
internal sealed record ShopifyMetafieldInput(string Namespace, string Key, string Type, string Value);
internal sealed record ShopifyOptionValue(string Option, int OptionSort, string Value, int ValueSort);
internal sealed record ShopifyVariantOptionRow(Guid VariantId, string Sku, int MemberIndex, IReadOnlyList<ShopifyOptionValue> Values);
internal sealed record ShopifyOptionPlan(IReadOnlyList<(string Name, IReadOnlyList<string> Values)> Options, IReadOnlyDictionary<Guid, IReadOnlyList<(string OptionName, string Value)>> VariantValues);
internal sealed record ShopifyOptionPlanError(string Code, string Message, string Sku = "");
internal sealed record ShopifyOptionPlanResult(ShopifyOptionPlan? Plan, ShopifyOptionPlanError? Error);
