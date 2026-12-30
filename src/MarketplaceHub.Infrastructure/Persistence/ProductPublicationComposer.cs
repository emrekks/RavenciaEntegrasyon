using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Trendyol;
using MarketplaceHub.Infrastructure.Files;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

internal sealed class ProductPublicationComposer(AppDbContext db, IConfiguration configuration, PublicationSharedReads? shared = null, TimeProvider? timeProvider = null)
{
    internal const int MaximumPublicationImageCount = 8;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    // onlyUnsentVariants: Yayınla's send, which leaves out the card's variants already on the marketplace
    // (PublicationUnsentVariants); the update composers build from the whole card. contentSplitAllowed: the Trendyol
    // update, which writes a card Trendyol split into one content per colour content by content (TrendyolContentGroups);
    // Yayınla still stops on such a card. desiRequired false: the Trendyol update, which needs a desi only when it sends
    // one (DESI picked, or the whole card of a product Trendyol has not approved yet); a variant without a desi then
    // gets no dimensionalWeight and the update composer decides (DesiMissingSku). salesDataOptional: the Trendyol update,
    // which sends a price, VAT rate or stock only for the whole card of an unapproved product or a VAT pick; a variant
    // without a usable offer or stock row then goes without them and the update composer decides (SalesDataIssue). Live
    // 10.11.2026 (MZ052BOD, 7 colours): an images-only send refused two colours for variants without a price.
    // vatRequired false: a Hepsiburada update that sends the dispatch time alone.
    // gaps: the update, which notes the required attributes it cannot fill and decides by what it sends (RequiredAttributeGaps).
    public async Task<ServiceResult<ProductPublicationDraft>> BuildAsync(Guid tenantId, Guid productId, Guid connectionId, CancellationToken cancellationToken, bool onlyUnsentVariants = false, bool contentSplitAllowed = false, bool desiRequired = true, bool salesDataOptional = false,
        PublicationDryRun? run = null, RequiredAttributeGaps? gaps = null, bool vatRequired = true)
    {
        readValueMappings.Clear(); // kept for one build only
        var product = await EffectiveCatalog.Products(db).SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == productId, shared, cancellationToken);
        if (product is null) return NotFound<ProductPublicationDraft>();
        if (product.Status == ProductStatus.Archived) return Fail("PRODUCT_ARCHIVED", "Arşivlenmiş ürün yayınlanamaz.");
        if (product.Status == ProductStatus.Draft) return Fail(ProductDraftPolicy.SendBlockedCode, ProductDraftPolicy.SendBlockedMessage);

        var platformCode = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == connectionId).Select(x => x.PlatformCode).SingleOrDefaultAsync(shared, cancellationToken);
        var profile = run.ProfileOf(await db.ChannelListingProfiles.AsNoTracking()
            .SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ProductId == productId && x.ConnectionId == connectionId, cancellationToken), tenantId, productId, connectionId);
        if (profile is null) return Fail("LISTING_PROFILE_REQUIRED", ImportedListingProfiles.MissingPublicationMessage(ListingVerificationPolicy.PlatformName(platformCode)));
        if (!profile.Enabled) return Fail("LISTING_PROFILE_DISABLED", "Bu mağazadaki yayın kaydı devre dışı; yayın işi oluşturulamaz.");
        if (platformCode == PlatformCodes.Hepsiburada)
            return await new HepsiburadaProductPublicationComposer(db, configuration, shared).BuildAsync(tenantId, productId, connectionId, cancellationToken, onlyUnsentVariants, run, gaps, vatRequired);
        if (platformCode == PlatformCodes.N11)
            return await new N11ProductPublicationComposer(db, configuration, shared).BuildAsync(tenantId, productId, connectionId, cancellationToken, run);
        if (platformCode == PlatformCodes.Pazarama)
            return await new PazaramaProductPublicationComposer(db, configuration, shared).BuildAsync(tenantId, productId, connectionId, cancellationToken, onlyUnsentVariants, run);
        if (platformCode == PlatformCodes.PttAvm)
            return await new PttAvmProductPublicationComposer(db, configuration, shared).BuildAsync(tenantId, productId, connectionId, cancellationToken, run);
        // Trendyol: the stages below run in this order, each stopping the build with its refusal.
        var state = new TrendyolDraftState(tenantId, productId, connectionId, product, profile, onlyUnsentVariants, contentSplitAllowed, desiRequired, salesDataOptional) { Run = run, Gaps = gaps };
        if (await CheckTrendyolMappingsAsync(state, cancellationToken) is { } mappingFailure) return mappingFailure;
        if (await SelectTrendyolVariantsAsync(state, cancellationToken) is { } variantFailure) return variantFailure;
        if (await LoadTrendyolSalesDataAsync(state, cancellationToken) is { } salesFailure) return salesFailure;
        if (await LoadTrendyolMediaAsync(state, cancellationToken) is { } mediaFailure) return mediaFailure;
        return await ComposeTrendyolItemsAsync(state, cancellationToken);
    }

    // The category, brand and attribute mappings of the current snapshots, and every attribute the card uses mapped.
    private async Task<ServiceResult<ProductPublicationDraft>?> CheckTrendyolMappingsAsync(TrendyolDraftState state, CancellationToken cancellationToken)
    {
        var (tenantId, productId, connectionId, product, profile, run) = (state.TenantId, state.ProductId, state.ConnectionId, state.Product, state.Profile, state.Run);
        var categoryMapping = product.CategoryId is Guid categoryId
            ? await db.CategoryMappings.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.LocalId == categoryId && x.Status == "VERIFIED")
                .Join(db.ReferenceSnapshots.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == "CATEGORIES" && x.IsCurrent),
                    mapping => mapping.SnapshotId, snapshot => snapshot.Id, (mapping, _) => mapping).SingleOrDefaultAsync(shared, cancellationToken)
            : null;
        if (categoryMapping is null)
        {
            var unmapped = await CategoryMappingRequirement.MessageAsync(db, tenantId, connectionId, product.CategoryId, "Trendyol", cancellationToken, shared);
            if (run.Stops(Fail(CategoryMappingRequirement.Code, unmapped, "categoryId")) is { } refusal) return refusal;
        }
        var (brandMapping, brandRefusal) = await BrandMappingRequirement.ReadAsync(db, tenantId, connectionId, product.BrandId, "Trendyol", cancellationToken, shared);
        if (brandMapping is null && run.Stops(Fail(BrandMappingRequirement.Code, brandRefusal!, "brandId")) is { } unbranded) return unbranded;
        if (categoryMapping is null) return null;
        long externalBrandId = 0;
        if (!long.TryParse(categoryMapping.ExternalId, NumberStyles.None, CultureInfo.InvariantCulture, out var externalCategoryId)
            || brandMapping is not null && !long.TryParse(brandMapping.ExternalId, NumberStyles.None, CultureInfo.InvariantCulture, out externalBrandId))
            if (run.Stops(Fail("MAPPING_IDENTIFIER_INVALID", "Trendyol kategori ve marka kimlikleri sayısal olmalıdır.")) is { } refusal) return refusal;
        var mappingConflict = !string.IsNullOrWhiteSpace(profile.ExternalCategoryId) && profile.ExternalCategoryId != categoryMapping.ExternalId
            ? await ListingMappingConflict.CategoryAsync(db, categoryMapping, profile.ExternalCategoryId, "Trendyol", cancellationToken)
            : brandMapping is not null && !string.IsNullOrWhiteSpace(profile.ExternalBrandId) && profile.ExternalBrandId != brandMapping.ExternalId
                ? await ListingMappingConflict.BrandAsync(db, brandMapping, profile.ExternalBrandId, "Trendyol", cancellationToken)
                : null;
        if (mappingConflict is not null && run.Stops(Fail("LISTING_MAPPING_CONFLICT", mappingConflict, status: 409)) is { } conflicting) return conflicting;
        (state.CategoryMapping, state.BrandMapping, state.ExternalCategoryId, state.ExternalBrandId) = (categoryMapping, brandMapping!, externalCategoryId, externalBrandId);

        var attributeSnapshot = await db.ReferenceSnapshots.AsNoTracking()
            .SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == "CATEGORY_ATTRIBUTES" && x.ScopeExternalId == categoryMapping.ExternalId && x.IsCurrent, shared, cancellationToken);
        if (attributeSnapshot is null)
            return run.Stops(Fail("ATTRIBUTE_SNAPSHOT_REQUIRED",
                "Seçili Trendyol kategorisinin güncel özellik listesi gereklidir; Eşleştirmeler › Kategori Eşleme'de kategorinin özelliklerini Pazaryerinden Güncelle ile okuyun."));
        var remoteAttributes = await db.ReferenceEntriesOf(tenantId).Where(x => x.TenantId == tenantId && x.SnapshotId == attributeSnapshot.Id && x.ResourceType == "CATEGORY_ATTRIBUTES" && x.IsActive).ToListAsync(shared, cancellationToken);
        var attributeMappings = await db.AttributeMappings.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ScopeExternalId == categoryMapping.ExternalId && x.SnapshotId == attributeSnapshot.Id && x.Status == "VERIFIED").ToListAsync(shared, cancellationToken);
        if (AttributeFieldConflict.Find(attributeMappings) is { } conflict)
            return run.Stops(await AttributeFieldConflict.RefusalAsync<ProductPublicationDraft>(db, tenantId, connectionId, "Trendyol", categoryMapping.ExternalId, conflict, remoteAttributes, cancellationToken));
        var mappingByExternalId = attributeMappings.ToDictionary(x => x.ExternalId, StringComparer.Ordinal);
        var mappingByLocalId = attributeMappings
            .GroupBy(x => x.LocalId)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<AttributeMapping>)group.OrderBy(x => x.ExternalId).ToList());
        var requiredExternalIds = new HashSet<string>(remoteAttributes.Where(x => x.IsRequired == true).Select(x => x.ExternalId), StringComparer.Ordinal);
        var missingRequiredExternalIds = RequiredAttributeMappingPolicy.FindMissingExternalIds(
            attributeSnapshot.Id,
            requiredExternalIds.Select(externalId => new RequiredAttributeMappingReference(attributeSnapshot.Id, externalId)),
            attributeMappings.Select(x => new RequiredAttributeMappingReference(x.SnapshotId, x.ExternalId)));
        // Connection defaults (e.g. Menşei = TR) cover the attributes a product leaves empty, so a
        // required attribute with a usable default needs no panel attribute mapping.
        var attributeDefaults = await ResolveAttributeDefaultsAsync(tenantId, connectionId, categoryMapping.ExternalId, remoteAttributes, cancellationToken);
        var fieldDefaults = await ProductFieldSources.LoadAsync(db, tenantId, connectionId, remoteAttributes, cancellationToken, shared);
        foreach (var remote in remoteAttributes.Where(x => missingRequiredExternalIds.Contains(x.ExternalId) && !attributeDefaults.ContainsKey(x.ExternalId) && fieldDefaults.All(field => field.ExternalAttributeId != x.ExternalId)))
        {
            if (state.Gaps is { } gaps) gaps.Unmapped(remote.Name);
            else if (run.Stops(Fail("REQUIRED_ATTRIBUTE_MAPPING_REQUIRED", $"Zorunlu Trendyol özelliği '{remote.Name}' eşlenmemiş.").On(remote)) is { } refusal) return refusal;
        }

        // A panel attribute the marketplace category has no field for (Cep on Hepsiburada Bluz) is not sent: only mapped
        // attributes travel. Required marketplace fields are still checked above and per variant.
        var assignments = (await db.ProductAttributeAssignments.AsNoTracking().Where(x => x.TenantId == tenantId && x.ProductId == productId).OrderBy(x => x.SortOrder).ThenBy(x => x.Id).ToListAsync(shared, cancellationToken))
            .Where(x => mappingByLocalId.ContainsKey(x.AttributeId)).ToList();
        var mappedLocalAttributes = await db.AttributeDefinitions.AsNoTracking().Where(x => x.TenantId == tenantId && mappingByLocalId.Keys.Contains(x.Id)).ToListAsync(shared, cancellationToken);
        var mappedLocalValues = await db.AttributeValues.AsNoTracking().Where(x => x.TenantId == tenantId && mappingByLocalId.Keys.Contains(x.AttributeId) && x.IsActive).ToListAsync(shared, cancellationToken);
        (state.RemoteAttributes, state.MappingByLocalId, state.RequiredExternalIds, state.AttributeDefaults, state.FieldDefaults) = (remoteAttributes, mappingByLocalId, requiredExternalIds, attributeDefaults, fieldDefaults);
        (state.Assignments, state.MappedLocalAttributes, state.MappedLocalValues) = (assignments, mappedLocalAttributes, mappedLocalValues);
        foreach (var assignment in assignments)
            if (await CheckAssignmentAsync(state, assignment, cancellationToken) is { } unusable && run.Stops(unusable) is { } refusal) return refusal;
        return null;
    }

    // One attribute value of the card: its field and its current Trendyol value, or the refusal.
    private async Task<ServiceResult<ProductPublicationDraft>?> CheckAssignmentAsync(TrendyolDraftState state, ProductAttributeAssignment assignment, CancellationToken cancellationToken)
    {
        var (tenantId, connectionId, categoryMapping, remoteAttributes) = (state.TenantId, state.ConnectionId, state.CategoryMapping, state.RemoteAttributes);
        var (mappingByLocalId, mappedLocalValues, requiredExternalIds) = (state.MappingByLocalId, state.MappedLocalValues, state.RequiredExternalIds);
        if (!mappingByLocalId.TryGetValue(assignment.AttributeId, out var localMappings)) return Fail("ATTRIBUTE_MAPPING_REQUIRED", "Üründe kullanılan her özellik seçili Trendyol kategorisinin güncel alan listesinde eşlenmelidir.");
        var attributeMapping = SelectMappingForLocal(localMappings, remoteAttributes);
        var remote = remoteAttributes.SingleOrDefault(x => x.ExternalId == attributeMapping.ExternalId);
        if (remote is null) return Fail("ATTRIBUTE_MAPPING_REQUIRED", $"'{state.MappedLocalAttributes.FirstOrDefault(x => x.Id == assignment.AttributeId)?.Name}' özelliğinin eşlendiği alan Trendyol kategorisinin güncel alan listesinde bulunamadı.")
            .On(attributeMapping.ExternalId, state.MappedLocalAttributes.FirstOrDefault(x => x.Id == assignment.AttributeId)?.Name);
        if (TrendyolColorValuePolicy.UsesCustomPanelColorValue(remote.Name))
        {
            if (assignment.ValueId is Guid colorValueId && !mappedLocalValues.Any(value => value.AttributeId == assignment.AttributeId && value.Id == colorValueId))
                return Fail("ATTRIBUTE_VALUE_INVALID", $"'{remote.Name}' için seçilen panel renk değeri bulunamadı.").On(remote);
            if (assignment.ValueId is null && string.IsNullOrWhiteSpace(CustomValue(assignment)))
                return Fail("ATTRIBUTE_CUSTOM_VALUE_REQUIRED", $"'{remote.Name}' için boş olmayan renk değeri gerekir.").On(remote);
            return null;
        }
        if (assignment.ValueId is not Guid valueId)
        {
            if (remote.AllowsCustomValue != true) return Fail(PublicationValueRefusal.Code, PublicationValueRefusal.FreeValue(remote.Name, CustomValue(assignment))).On(remote, value: CustomValue(assignment));
            return null;
        }
        // No current Trendyol value: a required field refuses the card, an optional one is left out (owner, 19 Dec 2026; PublicationValueRefusal).
        var valueScope = $"{categoryMapping.ExternalId}/{attributeMapping.ExternalId}";
        var valueMappings = await VerifiedValueMappingsAsync(tenantId, connectionId, valueScope, valueId, cancellationToken);
        var valueLabel = mappedLocalValues.FirstOrDefault(value => value.Id == valueId)?.Value ?? "seçili değer";
        if (valueMappings.Usable.Count > 0) return null;
        if (!requiredExternalIds.Contains(remote.ExternalId)) { state.LeftOutAssignments[assignment.Id] = new(remote.ExternalId, remote.Name, valueLabel, valueMappings.All.Count > 0, valueId); return null; }
        return Fail(PublicationValueRefusal.Code, PublicationValueRefusal.For("Trendyol", remote.Name, valueLabel, stale: valueMappings.All.Count > 0)).On(remote, valueId, valueLabel);
    }

    // The card's variants, its productMainId, and the variants this send carries (an adding send leaves out the ones there
    // and sorts out those whose barcode or stock code cannot go).
    private async Task<ServiceResult<ProductPublicationDraft>?> SelectTrendyolVariantsAsync(TrendyolDraftState state, CancellationToken cancellationToken)
    {
        var (tenantId, productId, connectionId, product, profile, run) = (state.TenantId, state.ProductId, state.ConnectionId, state.Product, state.Profile, state.Run);
        var cardVariants = await EffectiveCatalog.Variants(db).Where(x => x.TenantId == tenantId && x.ProductId == productId && x.Status != ProductStatus.Archived).OrderBy(x => x.Id).ToListAsync(shared, cancellationToken);
        if (cardVariants.Count == 0) return Fail("PRODUCT_VARIANT_REQUIRED", "Yayın için en az bir etkin varyant gerekir.");
        state.CardVariants = cardVariants;
        // productMainId is the whole card's model code, so the variants a matched card adds join its Trendyol product.
        // KATALOG-14 phase D5b: the model's code (EffectiveCatalog.CardModelCodesAsync).
        var modelCodes = await EffectiveCatalog.CardModelCodesAsync(db, tenantId, productId, cardVariants.Select(x => x.ModelCode), cancellationToken, shared: shared);
        if (modelCodes.Count != 1 || string.IsNullOrWhiteSpace(modelCodes[0]) || modelCodes[0]!.Length > 40)
            if (run.Stops(Fail("MODEL_CODE_REQUIRED", "Varyant grubu tek bir ortak ve en fazla 40 karakterlik model kodu kullanmalıdır.")) is { } refusal) return refusal;
        // Model Kaydı Faz 2b: the productMainId the model link holds (TrendyolProductMainIdAsync).
        state.ProductMainId = await TrendyolProductMainIdAsync(db, tenantId, connectionId, product, cardVariants.Select(x => x.Id).ToArray(), modelCodes.FirstOrDefault() ?? "", cancellationToken);
        state.Variants = cardVariants;
        state.Present = new HashSet<Guid>();
        if (state.OnlyUnsentVariants)
        {
            state.Present = await PublicationUnsentVariants.PresentAsync(db, tenantId, connectionId, [.. cardVariants.Select(x => x.Id)], cancellationToken);
            if (PublicationUnsentVariants.Unsent(cardVariants, x => x.Id, state.Present) is not { } unsent) return Fail("PRODUCT_ALREADY_LIVE", PublicationUnsentVariants.AllPresentMessage("Trendyol"), status: 409);
            state.Variants = [.. unsent];
        }
        // A card Trendyol holds as several contents (one per colour) stops a send that writes the card's content. Yayınla
        // on such a card while some of its variants are there only creates the barcodes not there yet: a new size joins
        // its colour's content, a new colour opens its own content under the model code; no live content is written
        // (live 11.11.2026, RYP006: three new Mürdüm sizes of a six-colour card).
        var addsToListing = state.AddsToListing = state.OnlyUnsentVariants && state.Present.Count > 0;
        if (!state.ContentSplitAllowed && !addsToListing && ProductApprovalReconciliationPolicy.RequiresContentSplitReview(profile.LastRejectionCode))
            if (run.Stops(Fail("PRODUCT_APPROVAL_CONTENT_SPLIT", "Trendyol varyantları birden fazla içerik kimliğine ayırdı. Yanlış ilana yazmamak için ürün içeriği güncellemesi durduruldu; varyant durumları ayrı ayrı izlenebilir.", status: 409)) is { } refusal) return refusal;
        if (state.Variants.Count > 1000)
            if (run.Stops(Fail("PRODUCT_BATCH_LIMIT_EXCEEDED", "Tek yayın isteğinde en fazla 1000 varyant gönderilebilir.")) is { } refusal) return refusal;
        if (addsToListing)
        {
            state.Variants = [.. state.Variants.Where(x => state.Keep(x, BarcodeOrSkuIssue(x).Code, BarcodeOrSkuIssue(x).Message))];
            var free = new List<CatalogVariant>(state.Variants.Count);
            foreach (var variant in state.Variants)
            {
                var taken = await ConnectionDuplicateAsync(db, tenantId, connectionId, [variant.Id], [variant.Barcode!.Trim()], [], cancellationToken);
                if (state.Keep(variant, taken is null ? null : "BARCODE_DUPLICATE", taken is null ? null : ConnectionDuplicateMessage(taken))) free.Add(variant);
            }
            state.Variants = free;
            if (state.Variants.Count == 0) return SkippedAll(state);
        }
        var variants = state.Variants;
        if (variants.Any(x => string.IsNullOrWhiteSpace(x.Barcode) || x.Barcode.Trim().Length > 40 || !IsValidBarcode(x.Barcode.Trim()))) return Fail("BARCODE_INVALID", "Tüm varyantlarda en fazla 40 karakterlik; yalnız Türkçe karakter içermeyen harf, rakam, nokta, tire veya alt çizgiden oluşan barkod bulunmalıdır.");
        if (variants.Select(x => x.Barcode!.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() != variants.Count)
            if (run.Stops(Fail("BARCODE_DUPLICATE", "Yayınlanan varyant barkodları benzersiz olmalıdır.")) is { } refusal) return refusal;
        if (await ConnectionDuplicateAsync(db, tenantId, connectionId, variants.Select(x => x.Id).ToArray(), variants.Select(x => x.Barcode!.Trim()).ToArray(), [], cancellationToken) is { } takenBarcode)
            if (run.Stops(Fail("BARCODE_DUPLICATE", ConnectionDuplicateMessage(takenBarcode), status: 409)) is { } taken) return taken;
        if (variants.Any(x => string.IsNullOrWhiteSpace(x.Sku) || x.Sku.Trim().Length > 100))
            if (run.Stops(Fail("SKU_INVALID", "Tüm varyantlarda en fazla 100 karakterlik SKU bulunmalıdır.")) is { } refusal) return refusal;
        return null;
    }

    // The variants' options, Trendyol prices and MAIN stock rows; an adding send leaves out a variant without them.
    private async Task<ServiceResult<ProductPublicationDraft>?> LoadTrendyolSalesDataAsync(TrendyolDraftState state, CancellationToken cancellationToken)
    {
        var (tenantId, productId, connectionId) = (state.TenantId, state.ProductId, state.ConnectionId);
        var variantIds = state.Variants.Select(x => x.Id).ToArray();
        state.OptionRows = await VariantOptionRows.OfCardAsync(db, tenantId, productId, cancellationToken, shared);
        var offers = await db.ChannelOffers.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && variantIds.Contains(x.VariantId) && x.Status == "ACTIVE").ToDictionaryAsync(x => x.VariantId, cancellationToken);
        state.Run.OffersOf(offers, variantIds);
        OfferModelVat.Apply(offers, state.Product.VatRate);
        var inventories = await db.InventoryItems.AsNoTracking().Where(x => x.TenantId == tenantId && variantIds.Contains(x.VariantId) && x.LocationCode == "MAIN").ToDictionaryAsync(x => x.VariantId, cancellationToken);
        (state.Offers, state.Inventories) = (offers, inventories);
        if (state.AddsToListing && !state.SalesDataOptional)
        {
            state.Variants = [.. state.Variants.Where(x => state.Keep(x,
                !offers.ContainsKey(x.Id) ? "CHANNEL_OFFER_REQUIRED" : !inventories.ContainsKey(x.Id) ? "INVENTORY_REQUIRED" : null,
                !offers.ContainsKey(x.Id) ? "Etkin Trendyol fiyatı yok." : "MAIN stok kaydı yok."))];
            if (state.Variants.Count == 0) return SkippedAll(state);
        }
        if (state.Variants.Any(x => !offers.ContainsKey(x.Id))) state.SalesDataIssue = new("CHANNEL_OFFER_REQUIRED", "Her varyant için etkin Trendyol fiyat teklifi gerekir.", 422);
        else if (state.Variants.Any(x => !inventories.ContainsKey(x.Id))) state.SalesDataIssue = new("INVENTORY_REQUIRED", "Her varyant için MAIN stok kaydı gerekir.", 422);
        if (state.SalesDataIssue is not null && !state.SalesDataOptional)
            if (state.Run.Stops(Fail(state.SalesDataIssue.Code, state.SalesDataIssue.Message)) is { } refusal) return refusal;
        return null;
    }

    // The card's pictures, its colours and its size chart; an adding send leaves out a new colour without its own pictures.
    private async Task<ServiceResult<ProductPublicationDraft>?> LoadTrendyolMediaAsync(TrendyolDraftState state, CancellationToken cancellationToken)
    {
        var (tenantId, productId, product, cardVariants) = (state.TenantId, state.ProductId, state.Product, state.CardVariants);
        var sizeChartAssetId = state.SizeChartAssetId = await SizeCharts.SizeChartPlacement.ModelAssetIdAsync(db, tenantId, product, cardVariants, cancellationToken, shared: shared);
        // Every size of a colour goes with the colour's pictures (PublicationVariantMedia, colour rule).
        var colours = state.Colours = await PublicationColours.LoadAsync(db, tenantId, product, cardVariants, cancellationToken, shared: shared);
        var media = state.Media = await (from productMedia in db.ProductMedia.AsNoTracking()
                                         join asset in db.FileAssets.AsNoTracking() on productMedia.FileAssetId equals asset.Id
                                         where productMedia.TenantId == tenantId && productMedia.ProductId == productId && productMedia.Status == "ACTIVE" && asset.TenantId == tenantId && asset.Status == "ACTIVE" && asset.ArchivedAt == null && (asset.Classification == "PRODUCT_MEDIA_URL" || asset.Classification == "PRODUCT_MEDIA")
                                         orderby productMedia.SortOrder, productMedia.Id
                                         select new TrendyolMediaRow(productMedia.VariantId, productMedia.SortOrder, asset.Id, asset.Classification, asset.RelativePath)).ToListAsync(shared, cancellationToken);
        // The model's size chart for a card whose own rows lack it (another colour card holds it): it goes last all the same.
        var modelChart = await SizeCharts.SizeChartPlacement.MissingAssetAsync(db, tenantId, sizeChartAssetId, media.Select(x => x.Id), cancellationToken);
        state.ChartRow = modelChart is null ? null : new TrendyolMediaRow(null, int.MaxValue, modelChart.Id, modelChart.Classification, modelChart.RelativePath);
        if (state.AddsToListing)
        {
            var cardVariantIds = cardVariants.Select(x => x.Id).ToArray();
            var colourByVariant = (await (from option in db.ProductOptions.AsNoTracking()
                                          join optionValue in db.ProductOptionValues.AsNoTracking() on new { option.TenantId, OptionId = option.Id } equals new { optionValue.TenantId, OptionId = optionValue.OptionId }
                                          join variantOption in db.VariantOptionValues.AsNoTracking() on new { optionValue.TenantId, OptionValueId = optionValue.Id } equals new { variantOption.TenantId, OptionValueId = variantOption.OptionValueId }
                                          where option.TenantId == tenantId && option.ProductId == productId && cardVariantIds.Contains(variantOption.VariantId)
                                          select new { variantOption.VariantId, option.Label, ValueLabel = optionValue.Label }).ToListAsync(shared, cancellationToken))
                .Where(x => TrendyolColorValuePolicy.UsesCustomPanelColorValue(x.Label) && !string.IsNullOrWhiteSpace(x.ValueLabel))
                .GroupBy(x => x.VariantId)
                .ToDictionary(group => group.Key, group => group.First().ValueLabel);
            var withoutPictures = PublicationUnsentVariants.NewColourVariantsWithoutPictures(colourByVariant, state.Present, state.Variants.Select(x => x.Id), variantId => media.Any(item => item.VariantId is Guid owner && colours.SameColour(variantId, owner) && item.Id != sizeChartAssetId)).ToHashSet();
            state.Variants = [.. state.Variants.Where(x => state.Keep(x,
                withoutPictures.Contains(x.Id) ? PublicationUnsentVariants.NewColourPicturesRequiredCode : null,
                withoutPictures.Contains(x.Id) ? PublicationUnsentVariants.NewColourPicturesRequiredMessage(colourByVariant[x.Id]) : null))];
            if (state.Variants.Count == 0) return SkippedAll(state);
        }
        return null;
    }

    // The card's title, description and delivery days, then one item per variant (an adding send leaves out a variant
    // whose item cannot be built), then the draft.
    private async Task<ServiceResult<ProductPublicationDraft>> ComposeTrendyolItemsAsync(TrendyolDraftState state, CancellationToken cancellationToken)
    {
        var (product, profile) = (state.Product, state.Profile);
        var title = state.Title = (profile.TitleOverride ?? product.Title).Trim();
        var description = state.Description = (profile.DescriptionOverride ?? product.Description).Trim();
        if (title.Length is < 1 or > 100)
            if (state.Run.Stops(Fail("PRODUCT_TITLE_INVALID", "Trendyol yayın başlığı 1-100 karakter olmalıdır.")) is { } refusal) return refusal;
        if (description.Length is < 1 or > 30000)
            if (state.Run.Stops(Fail("PRODUCT_DESCRIPTION_INVALID", "Trendyol açıklaması 1-30000 karakter olmalıdır.")) is { } refusal) return refusal;
        if (!string.IsNullOrWhiteSpace(profile.Origin) && (profile.Origin.Trim().Length != 2 || !profile.Origin.Trim().All(char.IsLetter)))
            if (state.Run.Stops(Fail("ORIGIN_INVALID", "Menşei iki harfli ülke kodu olmalıdır.")) is { } refusal) return refusal;
        // Teslimat Süresi: a listing's own override, else the product card's days (Trendyol deliveryOption.deliveryDuration).
        state.DeliveryDays = DeliveryDays(profile.DeliveryTimeDays, product.DeliveryDays);

        if (state.Run.FoundBeforeItems<ProductPublicationDraft>() is { } unbuildable) return unbuildable;
        var items = state.Items = new List<Dictionary<string, object?>>(state.Variants.Count);
        state.DraftVariants = new List<PublicationVariantDraft>(state.Variants.Count);
        foreach (var variant in state.Variants)
        {
            // In a check the variant has a run of its own: what it finds keeps a first send back, and leaves only this variant out of an adding one.
            var run = state.Run is null ? null : new PublicationDryRun(new Dictionary<Guid, ChannelOffer>());
            if (await AddTrendyolItemAsync(state, run, variant, cancellationToken) is not { } itemFailure) continue;
            if (run.StopsVariant(itemFailure, variant.Sku) is { } refusal && !state.AddsToListing) return refusal;
            if (state.AddsToListing) state.LeaveOut(variant, run?.Refusals ?? [itemFailure.Error!]);
            else foreach (var reason in run!.Refusals) state.Run!.NoteVariant(reason, variant.Sku);
        }
        if (state.Run.Found<ProductPublicationDraft>() is { } found) return found;
        if (items.Count == 0) return SkippedAll(state);

        var payloadJson = JsonSerializer.Serialize(new Dictionary<string, object?> { ["items"] = items }, JsonOptions);
        var payloadHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payloadJson)));
        return ServiceResult<ProductPublicationDraft>.Ok(new(profile.Id, state.CategoryMapping.ExternalId, state.BrandMapping.ExternalId, payloadHash, payloadJson, state.DraftVariants)
        {
            SalesDataIssue = state.SalesDataIssue,
            SkippedVariants = state.Skipped,
            AddsToListing = state.AddsToListing,
            LeftOutValues = [.. state.LeftOutAssignments.Values.Concat(state.LeftOutWebColors).Distinct()]
        });
    }

    // One variant's item, added to the send; its failure otherwise (nothing added).
    private async Task<ServiceResult<ProductPublicationDraft>?> AddTrendyolItemAsync(TrendyolDraftState state, PublicationDryRun? run, CatalogVariant variant, CancellationToken cancellationToken)
    {
        var (sizeChartAssetId, profile) = (state.SizeChartAssetId, state.Profile);
        var offer = state.Offers.GetValueOrDefault(variant.Id);
        var inventory = state.Inventories.GetValueOrDefault(variant.Id);
        ServiceError? offerIssue = null;
        if (offer is not null && (!string.Equals(offer.Currency, "TRY", StringComparison.OrdinalIgnoreCase) || offer.SalePrice <= 0 || offer.ListPrice < offer.SalePrice)) offerIssue = new("CHANNEL_OFFER_INVALID", $"'{variant.Sku}' için TRY para birimi ve listPrice >= salePrice > 0 kuralı sağlanmalıdır.", 422);
        // D11: Trendyol accepts only the Turkish VAT rates.
        else if (offer is { VatRate: null }) offerIssue = new(OfferModelVat.RequiredCode, OfferModelVat.RequiredMessage(variant.Sku), 422);
        else if (offer is { VatRate: { } vatRate } && !IsTrendyolVatRate(vatRate)) offerIssue = new("VAT_RATE_INVALID", $"'{variant.Sku}' için KDV oranı {vatRate.ToString("0.##", CultureInfo.InvariantCulture)}; Trendyol için 0, 1, 10 veya 20 olmalıdır.", 422);
        if (offerIssue is not null && !state.SalesDataOptional && run.StopsVariant(Fail(offerIssue.Code, offerIssue.Message), variant.Sku) is { } priceRefusal) return priceRefusal;
        state.SalesDataIssue ??= offerIssue;
        // The price and VAT rate go only from a usable offer, the quantity only with its stock row too; without them
        // (salesDataOptional) the item leaves them out.
        var salesOffer = offerIssue is null ? offer : null;
        // D7 (K20): Trendyol prices the cargo by dimensionalWeight; a guessed 1 desi bills the wrong shipping cost.
        if (state.DesiRequired && !HasDesi(variant.Desi) && run.StopsVariant(Fail("DESI_REQUIRED", DesiMissingMessage(variant.Sku)), variant.Sku) is { } desiRefusal) return desiRefusal;

        // Explicit variant media replaces the product gallery for that
        // variant. This keeps marketplace colors from receiving every
        // product image while preserving the old product-level fallback.
        var relevantMedia = PublicationVariantMedia.For(state.Media, variant.Id, x => x.VariantId, x => x.Id, sizeChartAssetId, state.Colours, state.ChartRow);
        var relevantUrls = relevantMedia.Where(x => x.Classification == "PRODUCT_MEDIA_URL").Select(x => x.RelativePath.Trim()).ToList();
        if (relevantUrls.Any(url => !IsPublicHttpsUrl(url)))
            if (run.StopsVariant(Fail("PRODUCT_MEDIA_PUBLIC_URL_INVALID", $"'{variant.Sku}' için kayıtlı tüm PRODUCT_MEDIA_URL değerleri geçerli HTTPS adresi olmalıdır."), variant.Sku) is { } refusal) return refusal;
        var pictureUrls = relevantMedia
            .Select(item => (item.Id, Url: item.Classification == "PRODUCT_MEDIA_URL"
                ? item.RelativePath.Trim()
                : BuildPublicProductMediaUrl(configuration["Marketplace:PublicBaseUrl"], item.Id)))
            .ToList();
        var imageUrls = SelectPublicationImageUrls(pictureUrls.Select(item => item.Url), PublicationVariantMedia.SizeChartUrl(pictureUrls, sizeChartAssetId));
        if (imageUrls.Count == 0)
            if (run.StopsVariant(Fail("PRODUCT_MEDIA_PUBLIC_URL_REQUIRED", relevantMedia.Count > 0
                ? $"'{variant.Sku}' için yerel görseller HTTPS üzerinden sunulamıyor. Marketplace:PublicBaseUrl ayarını yapılandırın."
                : $"'{variant.Sku}' için en az bir geçerli HTTPS görsel adresi gerekir."), variant.Sku) is { } refusal) return refusal;

        var effectiveAssignments = VariantAttributeAssignments.ForVariant(state.Assignments, variant.Id).ToList();
        var payloadAttributes = new List<Dictionary<string, object?>>();
        var emittedRemoteAttributeIds = new HashSet<long>();
        // A check notes every field's own refusal and goes on; the field counts as filled then, so it is not called missing as well.
        if (await AddManualWebColorAsync(state, payloadAttributes, emittedRemoteAttributeIds, cancellationToken) is { } webColorFailure)
        {
            if (run.StopsVariant(webColorFailure, variant.Sku) is { } refusal) return refusal;
            foreach (var webColor in state.RemoteAttributes.Where(x => IsWebColorOptionName(x.Name)))
                if (long.TryParse(webColor.ExternalId, NumberStyles.None, CultureInfo.InvariantCulture, out var webColorId)) emittedRemoteAttributeIds.Add(webColorId);
        }
        if (await AddAssignedAttributesAsync(state, run, variant, effectiveAssignments, payloadAttributes, emittedRemoteAttributeIds, cancellationToken) is { } assignedFailure) return assignedFailure;
        if (await AddOptionAttributesAsync(state, run, variant, payloadAttributes, emittedRemoteAttributeIds, cancellationToken) is { } optionFailure) return optionFailure;
        await AddMissingWebColorAsync(state, payloadAttributes, emittedRemoteAttributeIds, cancellationToken);
        if (AddFilledAttributes(state, run, variant, payloadAttributes, emittedRemoteAttributeIds) is { } filledFailure && run.StopsVariant(filledFailure, variant.Sku) is { } unfilled) return unfilled;
        if (run.Found<ProductPublicationDraft>() is { } found) return found;

        var item = new Dictionary<string, object?>
        {
            ["barcode"] = variant.Barcode!.Trim(),
            ["title"] = state.Title,
            ["description"] = state.Description,
            ["productMainId"] = state.ProductMainId,
            ["brandId"] = state.ExternalBrandId,
            ["categoryId"] = state.ExternalCategoryId,
            ["quantity"] = salesOffer is not null && inventory is not null ? TrendyolStockRules.Quantity(Math.Max(0, inventory.Available - salesOffer.SafetyStock)) : null,
            ["stockCode"] = variant.Sku.Trim(),
            ["dimensionalWeight"] = HasDesi(variant.Desi) ? variant.Desi!.Value : null,
            ["origin"] = string.IsNullOrWhiteSpace(profile.Origin) ? null : profile.Origin.Trim().ToUpperInvariant(),
            ["listPrice"] = salesOffer is null ? null : PriceInventoryComposer.OutboundListPrice(salesOffer),
            ["salePrice"] = salesOffer is null ? null : PriceInventoryComposer.OutboundSalePrice(salesOffer),
            ["vatRate"] = (int?)salesOffer?.VatRate,
            ["deliveryOption"] = state.DeliveryDays is > 0 ? new Dictionary<string, object?> { ["deliveryDuration"] = state.DeliveryDays } : null,
            ["images"] = imageUrls.Select(url => new Dictionary<string, object?> { ["url"] = url }).ToList(),
            ["attributes"] = payloadAttributes
        };
        state.Items.Add(item);
        NoteMissingWebColor(state, payloadAttributes, emittedRemoteAttributeIds);
        state.DraftVariants.Add(new PublicationVariantDraft(variant.Id, variant.Sku.Trim(), variant.Barcode.Trim()));
        return null;
    }

    // A Web Color chosen in the editor (manual) goes to every variant instead of the one each variant's Renk gives.
    private async Task<ServiceResult<ProductPublicationDraft>?> AddManualWebColorAsync(TrendyolDraftState state, List<Dictionary<string, object?>> payloadAttributes, HashSet<long> emittedRemoteAttributeIds, CancellationToken cancellationToken)
    {
        var (tenantId, connectionId, remoteAttributes, mappingByLocalId) = (state.TenantId, state.ConnectionId, state.RemoteAttributes, state.MappingByLocalId);
        if (state.Product.TrendyolWebColorValueId is Guid manualWebColorId)
        {
            var manualWebColor = state.MappedLocalValues.FirstOrDefault(value => value.Id == manualWebColorId);
            var manualWebColorMapping = manualWebColor is null ? null : mappingByLocalId[manualWebColor.AttributeId]
                .FirstOrDefault(item => IsWebColorOptionName(remoteAttributes.SingleOrDefault(remoteItem => remoteItem.ExternalId == item.ExternalId)?.Name));
            if (manualWebColor is null || manualWebColorMapping is null || !long.TryParse(manualWebColorMapping.ExternalId, NumberStyles.None, CultureInfo.InvariantCulture, out var manualWebColorRemoteId))
                return Fail("WEB_COLOR_MAPPING_REQUIRED", "Seçilen Web Color için Trendyol Web Color eşlemesi bulunamadı.")
                    .On(remoteAttributes.FirstOrDefault(item => IsWebColorOptionName(item.Name))?.ExternalId, "Web Color", manualWebColorId, manualWebColor?.Value);
            var manualWebColorValue = await ExternalValueAsync(tenantId, connectionId, state.CategoryMapping.ExternalId, manualWebColorMapping.ExternalId, manualWebColor.Id, "Web Color", manualWebColor.Value, cancellationToken);
            if (Relayed(manualWebColorValue) is { } unusable) return unusable;
            payloadAttributes.Add(new Dictionary<string, object?> { ["attributeId"] = manualWebColorRemoteId, ["attributeValueId"] = manualWebColorValue.Value });
            emittedRemoteAttributeIds.Add(manualWebColorRemoteId);
        }
        return null;
    }

    private static bool SizeOptionDecides(TrendyolDraftState state, CatalogVariant variant, IGrouping<Guid, ProductAttributeAssignment> assigned)
    {
        if (assigned.Take(2).ToList() is not [{ ValueId: { } valueId }]) return false;
        var name = state.MappedLocalAttributes.FirstOrDefault(x => x.Id == assigned.Key)?.Name;
        var option = name is null ? null : state.OptionRows.FirstOrDefault(x => x.VariantId == variant.Id && NormalizeLabel(x.Label) == NormalizeLabel(name));
        return option is not null && SizeMarks.Option(state.MappedLocalValues, assigned.Key, option, state.OptionRows) is { LabelDecides: true } match && match.Value.Id == valueId;
    }

    // The card's (or the variant's own) attribute values, each under its mapped Trendyol attribute.
    private async Task<ServiceResult<ProductPublicationDraft>?> AddAssignedAttributesAsync(TrendyolDraftState state, PublicationDryRun? run, CatalogVariant variant, List<IGrouping<Guid, ProductAttributeAssignment>> effectiveAssignments,
        List<Dictionary<string, object?>> payloadAttributes, HashSet<long> emittedRemoteAttributeIds, CancellationToken cancellationToken)
    {
        var (tenantId, connectionId, categoryMapping, remoteAttributes, mappingByLocalId, mappedLocalValues) = (state.TenantId, state.ConnectionId, state.CategoryMapping, state.RemoteAttributes, state.MappingByLocalId, state.MappedLocalValues);
        foreach (var group in effectiveAssignments)
        {
            // Beden held on the variant as well: a value that differs from the variant's own size in the inch mark leaves the field to the option.
            if (SizeOptionDecides(state, variant, group)) continue;
            var localMappings = mappingByLocalId[group.Key];
            var mapping = SelectMappingForLocal(localMappings, remoteAttributes);
            var remote = remoteAttributes.Single(x => x.ExternalId == mapping.ExternalId);
            if (!long.TryParse(mapping.ExternalId, NumberStyles.None, CultureInfo.InvariantCulture, out var remoteAttributeId))
            {
                if (run.StopsVariant(Fail("MAPPING_IDENTIFIER_INVALID", "Trendyol özellik kimlikleri sayısal olmalıdır."), variant.Sku) is { } refusal) return refusal;
                continue;
            }
            // The values left out (an optional field's unmapped ones) are not sent; with none left the field goes empty and stays so:
            // no connection default or product field fills a field the product did give a value.
            var values = group.Where(value => !state.LeftOutAssignments.ContainsKey(value.Id)).ToList();
            if (values.Count == 0) { emittedRemoteAttributeIds.Add(remoteAttributeId); continue; }
            var customColorValue = TrendyolColorValuePolicy.UsesCustomPanelColorValue(remote.Name);
            var ambiguous = values.Count < 2 ? null
                : customColorValue ? $"'{remote.Name}' için aynı varyantta tek renk değeri gönderilebilir."
                : remote.AllowsMultipleValues != true ? $"'{remote.Name}' birden fazla değer kabul etmiyor."
                : values.Any(x => x.ValueId is null) ? $"'{remote.Name}' çoklu kullanımında yalnız eşlenmiş seçim değerleri kullanılabilir." : null;
            if (ambiguous is not null)
            {
                if (run.StopsVariant(Fail("ATTRIBUTE_ASSIGNMENT_AMBIGUOUS", ambiguous).On(remote), variant.Sku) is { } refusal) return refusal;
                emittedRemoteAttributeIds.Add(remoteAttributeId);
                continue;
            }

            var attribute = new Dictionary<string, object?> { ["attributeId"] = remoteAttributeId };
            if (values.Count > 1)
            {
                var remoteValues = new List<long>();
                foreach (var value in values)
                {
                    var externalValue = await ExternalValueAsync(tenantId, connectionId, categoryMapping.ExternalId, mapping.ExternalId, value.ValueId!.Value, remote.Name, mappedLocalValues.FirstOrDefault(item => item.Id == value.ValueId!.Value)?.Value ?? "seçili değer", cancellationToken);
                    if (Relayed(externalValue) is { } unusable && run.StopsVariant(unusable, variant.Sku) is { } refusal) return refusal;
                    remoteValues.Add(externalValue.Value);
                }
                attribute["attributeValueIds"] = remoteValues;
            }
            else if (values[0].ValueId is Guid valueId)
            {
                if (customColorValue)
                {
                    var colorValue = mappedLocalValues.SingleOrDefault(value => value.AttributeId == group.Key && value.Id == valueId);
                    if (colorValue is null)
                    {
                        if (run.StopsVariant(Fail("ATTRIBUTE_VALUE_INVALID", $"'{remote.Name}' için seçilen panel renk değeri bulunamadı.").On(remote), variant.Sku) is { } refusal) return refusal;
                        emittedRemoteAttributeIds.Add(remoteAttributeId);
                        continue;
                    }
                    if (!TrendyolColorValuePolicy.TrySetCustomPanelColorValue(attribute, remote.Name, colorValue.Value))
                    {
                        if (run.StopsVariant(Fail("ATTRIBUTE_VALUE_INVALID", $"'{remote.Name}' için renk değeri özel alana dönüştürülemedi.").On(remote), variant.Sku) is { } refusal) return refusal;
                        emittedRemoteAttributeIds.Add(remoteAttributeId);
                        continue;
                    }
                }
                else
                {
                    var externalValue = await ExternalValueAsync(tenantId, connectionId, categoryMapping.ExternalId, mapping.ExternalId, valueId, remote.Name, mappedLocalValues.FirstOrDefault(item => item.Id == valueId)?.Value ?? "seçili değer", cancellationToken);
                    if (Relayed(externalValue) is { } unusable && run.StopsVariant(unusable, variant.Sku) is { } refusal) return refusal;
                    attribute["attributeValueId"] = externalValue.Value;
                }
            }
            else
            {
                var customValue = CustomValue(values[0]);
                if (string.IsNullOrWhiteSpace(customValue))
                {
                    if (run.StopsVariant(Fail("ATTRIBUTE_CUSTOM_VALUE_REQUIRED", $"'{remote.Name}' için boş olmayan serbest değer gerekir.").On(remote), variant.Sku) is { } refusal) return refusal;
                    emittedRemoteAttributeIds.Add(remoteAttributeId);
                    continue;
                }
                if (!TrendyolColorValuePolicy.TrySetCustomPanelColorValue(attribute, remote.Name, customValue))
                    attribute["customAttributeValue"] = customValue;
            }
            payloadAttributes.Add(attribute);
            emittedRemoteAttributeIds.Add(remoteAttributeId);
        }
        return null;
    }

    // The variant's options (Renk, Beden), each under its mapped Trendyol attribute, and the Web Color its colour maps to.
    private async Task<ServiceResult<ProductPublicationDraft>?> AddOptionAttributesAsync(TrendyolDraftState state, PublicationDryRun? run, CatalogVariant variant,
        List<Dictionary<string, object?>> payloadAttributes, HashSet<long> emittedRemoteAttributeIds, CancellationToken cancellationToken)
    {
        var (tenantId, connectionId, categoryMapping, remoteAttributes, mappingByLocalId, mappedLocalValues) = (state.TenantId, state.ConnectionId, state.CategoryMapping, state.RemoteAttributes, state.MappingByLocalId, state.MappedLocalValues);
        foreach (var option in state.OptionRows.Where(x => x.VariantId == variant.Id).OrderBy(x => x.Label, StringComparer.OrdinalIgnoreCase))
        {
            var localAttribute = state.MappedLocalAttributes.FirstOrDefault(x => NormalizeLabel(x.Name) == NormalizeLabel(option.Label));
            if (localAttribute is null || !mappingByLocalId.TryGetValue(localAttribute.Id, out var optionMappings))
            {
                if (run.StopsVariant(Fail("OPTION_MAPPING_REQUIRED", $"'{option.Label}' seçeneği için güncel Trendyol özellik eşlemesi bulunamadı.").On(null, option.Label), variant.Sku) is { } refusal) return refusal;
                emittedRemoteAttributeIds.UnionWith(remoteAttributes.Where(x => NormalizeLabel(x.Name) == NormalizeLabel(option.Label) && long.TryParse(x.ExternalId, out _)).Select(x => long.Parse(x.ExternalId, CultureInfo.InvariantCulture)));
                continue;
            }
            var optionMapping = SelectMappingForLocal(optionMappings, remoteAttributes);
            if (!long.TryParse(optionMapping.ExternalId, NumberStyles.None, CultureInfo.InvariantCulture, out var optionRemoteId))
            {
                if (run.StopsVariant(Fail("MAPPING_IDENTIFIER_INVALID", "Trendyol seçenek kimlikleri sayısal olmalıdır."), variant.Sku) is { } refusal) return refusal;
                continue;
            }
            var optionRemote = remoteAttributes.SingleOrDefault(x => x.ExternalId == optionMapping.ExternalId);
            if (optionRemote is null)
            {
                if (run.StopsVariant(Fail("OPTION_MAPPING_REQUIRED", $"'{option.Label}' seçeneğinin eşlendiği alan kategorinin güncel alan listesinde bulunamadı.")
                    .On(optionMapping.ExternalId, option.Label), variant.Sku) is { } refusal) return refusal;
                emittedRemoteAttributeIds.Add(optionRemoteId);
                continue;
            }
            var match = SizeMarks.Option(mappedLocalValues, localAttribute.Id, option, state.OptionRows);
            // A value found by the inch mark alone, with no mapping of the variant's own size, says nothing: as without a value.
            var localValue = match is { InchOnly: true } && !await HasExternalValueAsync(tenantId, connectionId, $"{categoryMapping.ExternalId}/{optionMapping.ExternalId}", match, cancellationToken) ? null : match?.Value;
            var optionPayload = new Dictionary<string, object?> { ["attributeId"] = optionRemoteId };
            var hasCustomColorValue = TrendyolColorValuePolicy.TrySetCustomPanelColorValue(optionPayload, optionRemote.Name, option.ValueLabel);
            if (!hasCustomColorValue && localValue is not null)
            {
                var externalValue = await ExternalValueAsync(tenantId, connectionId, categoryMapping.ExternalId, optionMapping.ExternalId, localValue.Id, option.Label, option.ValueLabel, cancellationToken, match);
                var refused = externalValue.Error?.Code == SizeMarks.OptionRefusal
                    ? Fail(SizeMarks.OptionRefusal, PublicationValueRefusal.Option("Trendyol", option, match)).On(optionRemote, localValue.Id, option.ValueLabel)
                    : Relayed(externalValue);
                if (refused is { } unusable && run.StopsVariant(unusable, variant.Sku) is { } refusal) return refusal;
                optionPayload["attributeValueId"] = externalValue.Value;
            }
            else if (!hasCustomColorValue && optionRemote.AllowsCustomValue == true)
            {
                optionPayload["customAttributeValue"] = option.ValueLabel.Trim();
            }
            else if (!hasCustomColorValue)
            {
                {
                    if (run.StopsVariant(Fail("OPTION_VALUE_MAPPING_REQUIRED", PublicationValueRefusal.Option("Trendyol", option, match)).On(optionRemote, match?.Value.Id, option.ValueLabel), variant.Sku) is { } refusal) return refusal;
                    emittedRemoteAttributeIds.Add(optionRemoteId);
                    continue;
                }
            }
            if (emittedRemoteAttributeIds.Add(optionRemoteId)) payloadAttributes.Add(optionPayload);
            var webColorMapping = optionMappings.FirstOrDefault(item => IsWebColorOptionName(remoteAttributes.SingleOrDefault(remoteItem => remoteItem.ExternalId == item.ExternalId)?.Name));
            if (localValue is not null && webColorMapping is not null && webColorMapping.ExternalId != optionMapping.ExternalId && long.TryParse(webColorMapping.ExternalId, NumberStyles.None, CultureInfo.InvariantCulture, out var webColorRemoteId) && emittedRemoteAttributeIds.Add(webColorRemoteId))
            {
                var webColorValue = await ExternalValueAsync(tenantId, connectionId, categoryMapping.ExternalId, webColorMapping.ExternalId, localValue.Id, "Web Color", option.ValueLabel, cancellationToken);
                if (webColorValue.Error is not null && await OwnWebColorAsync(state, option.ValueLabel, cancellationToken) is { } own) webColorValue = ServiceResult<long>.Ok(own);
                if (Relayed(webColorValue) is { } unusable && run.StopsVariant(unusable, variant.Sku) is { } refusal) return refusal;
                payloadAttributes.Add(new Dictionary<string, object?> { ["attributeId"] = webColorRemoteId, ["attributeValueId"] = webColorValue.Value });
            }
        }
        return null;
    }

    // The colour the item carries, as it goes to Trendyol; null when it carries none.
    private static string? SentColour(TrendyolDraftState state, List<Dictionary<string, object?>> payloadAttributes) =>
        state.RemoteAttributes.Where(field => TrendyolColorValuePolicy.UsesCustomPanelColorValue(field.Name))
            .SelectMany(field => payloadAttributes.Where(attribute => Convert.ToString(attribute["attributeId"], CultureInfo.InvariantCulture) == field.ExternalId))
            .Select(attribute => attribute.GetValueOrDefault("customAttributeValue") as string).FirstOrDefault(colour => !string.IsNullOrWhiteSpace(colour));

    // The Web Color Trendyol itself shows for the colour (TrendyolOwnWebColors); null when that is not certain.
    private async Task<long?> OwnWebColorAsync(TrendyolDraftState state, string? colour, CancellationToken cancellationToken) =>
        TrendyolOwnWebColors.Of(state.OwnWebColors ??= await TrendyolOwnWebColors.ReadAsync(db, state.Profile, state.CategoryMapping.ExternalId, state.RemoteAttributes,
            (timeProvider ?? TimeProvider.System).GetUtcNow(), shared, cancellationToken), colour);

    // The match of the colour's own panel value in the Web Color field, where the colour is an attribute of the card (AddAssignedAttributesAsync
    // sends Renk alone; an option asks for its match itself). null when the panel holds no such colour or it has no usable match.
    private async Task<long?> MatchedWebColorAsync(TrendyolDraftState state, long webColorId, string colour, CancellationToken cancellationToken)
    {
        var colourFields = state.RemoteAttributes.Where(field => TrendyolColorValuePolicy.UsesCustomPanelColorValue(field.Name)).Select(field => field.ExternalId).ToHashSet(StringComparer.Ordinal);
        foreach (var value in state.MappedLocalValues.Where(value => TrendyolColorValuePolicy.FormatPanelColorValue(value.Value) == colour && state.MappingByLocalId[value.AttributeId].Any(mapping => colourFields.Contains(mapping.ExternalId))))
        {
            var matched = await ExternalValueAsync(state.TenantId, state.ConnectionId, state.CategoryMapping.ExternalId, webColorId.ToString(CultureInfo.InvariantCulture), value.Id, "Web Color", colour, cancellationToken);
            if (matched.Succeeded) return matched.Value;
        }
        return null;
    }

    // Nothing gave the item a Web Color yet: the match of its colour goes, and without one Trendyol's own. What neither gives is missing (NoteMissingWebColor).
    private async Task AddMissingWebColorAsync(TrendyolDraftState state, List<Dictionary<string, object?>> payloadAttributes, HashSet<long> emittedRemoteAttributeIds, CancellationToken cancellationToken)
    {
        if (MissingWebColor(state, emittedRemoteAttributeIds) is not { } webColorId || SentColour(state, payloadAttributes) is not { } colour) return;
        if ((await MatchedWebColorAsync(state, webColorId, colour, cancellationToken) ?? await OwnWebColorAsync(state, colour, cancellationToken)) is not { } webColor) return;
        payloadAttributes.Add(new Dictionary<string, object?> { ["attributeId"] = webColorId, ["attributeValueId"] = webColor });
        emittedRemoteAttributeIds.Add(webColorId);
    }

    // An item whose colour goes without the optional Web Color: a left-out value like any other, so a list that would delete the one
    // Trendyol may hold stops (PublicationLeftOutHistory) and a first send goes. A required one is refused above.
    private static void NoteMissingWebColor(TrendyolDraftState state, List<Dictionary<string, object?>> payloadAttributes, HashSet<long> emittedRemoteAttributeIds)
    {
        if (MissingWebColor(state, emittedRemoteAttributeIds) is null || SentColour(state, payloadAttributes) is not { } colour) return;
        if (TrendyolOwnWebColors.WebColorField(state.RemoteAttributes) is { IsRequired: not true } field) state.LeftOutWebColors.Add(new(field.ExternalId, field.Name, colour, Stale: false));
    }

    private static long? MissingWebColor(TrendyolDraftState state, HashSet<long> emittedRemoteAttributeIds) =>
        TrendyolOwnWebColors.WebColorField(state.RemoteAttributes) is { } field && long.TryParse(field.ExternalId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && !emittedRemoteAttributeIds.Contains(id) ? id : null;

    // The connection defaults and product fields that fill what the product left empty, then the required check.
    private static ServiceResult<ProductPublicationDraft>? AddFilledAttributes(TrendyolDraftState state, PublicationDryRun? run, CatalogVariant variant, List<Dictionary<string, object?>> payloadAttributes, HashSet<long> emittedRemoteAttributeIds)
    {
        var (requiredExternalIds, remoteAttributes, title) = (state.RequiredExternalIds, state.RemoteAttributes, state.Title);
        // Defaults only fill attributes the product and its variant options left empty.
        foreach (var (_, defaultAttribute) in state.AttributeDefaults.OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            if (emittedRemoteAttributeIds.Add((long)defaultAttribute["attributeId"]!)) payloadAttributes.Add(new Dictionary<string, object?>(defaultAttribute));
        }
        // Product fields (the variant's own model code, stock code, barcode or title) fill what the product left empty.
        foreach (var field in state.FieldDefaults)
        {
            if (!long.TryParse(field.ExternalAttributeId, NumberStyles.None, CultureInfo.InvariantCulture, out var fieldAttributeId) || emittedRemoteAttributeIds.Contains(fieldAttributeId)) continue;
            if (ProductFieldSources.Value(field.Field, variant, title) is not { } fieldValue)
            {
                if (run.StopsVariant(Fail("PRODUCT_FIELD_EMPTY", ProductFieldSources.MissingValueMessage(variant.Sku, field)).On(field.ExternalAttributeId, field.AttributeName), variant.Sku) is { } refusal) return refusal;
                emittedRemoteAttributeIds.Add(fieldAttributeId);
                continue;
            }
            emittedRemoteAttributeIds.Add(fieldAttributeId);
            payloadAttributes.Add(new Dictionary<string, object?> { ["attributeId"] = fieldAttributeId, ["customAttributeValue"] = fieldValue });
        }
        if (requiredExternalIds.Any(id => !long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var requiredRemoteId) || !emittedRemoteAttributeIds.Contains(requiredRemoteId)))
        {
            var missingRequired = requiredExternalIds.Where(id => !long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var requiredRemoteId) || !emittedRemoteAttributeIds.Contains(requiredRemoteId))
                .Select(id => remoteAttributes.First(item => item.ExternalId == id)).ToList();
            if (state.Gaps is { } gaps) { gaps.Empty(missingRequired.Select(item => item.Name).Distinct()); return null; }
            return Fail("REQUIRED_ATTRIBUTE_MISSING", $"'{variant.Sku}' için Trendyol'un zorunlu özellikleri eksik: {string.Join(", ", missingRequired.Select(item => item.Name).Distinct())}. Ürünün kategori özelliklerinde bu alanlara değer seçin ve değerlerini eşleyin.")
                .On(missingRequired);
        }
        return null;
    }

    private static (string? Code, string? Message) BarcodeOrSkuIssue(CatalogVariant variant) =>
        string.IsNullOrWhiteSpace(variant.Barcode) || variant.Barcode.Trim().Length > 40 || !IsValidBarcode(variant.Barcode.Trim())
            ? ("BARCODE_INVALID", "Barkod boş ya da geçersiz (en fazla 40 karakter; Türkçe karakter içermeyen harf, rakam, nokta, tire veya alt çizgi).")
            : string.IsNullOrWhiteSpace(variant.Sku) || variant.Sku.Trim().Length > 100
                ? ("SKU_INVALID", "Stok kodu boş ya da 100 karakterden uzun.")
                : (null, null);

    // Every variant of an adding send was left out: the send stops with the first reason, naming how many could not go.
    private static ServiceResult<ProductPublicationDraft> SkippedAll(TrendyolDraftState state)
    {
        var skipped = state.Skipped;
        state.Run?.NoVariantCanGo();
        return state.Run.Found<ProductPublicationDraft>() ?? Fail(skipped[0].Code, skipped.Count == 1 ? $"{skipped[0].Sku}: {skipped[0].Message}" : $"Gönderilecek {skipped.Count} varyantın hiçbiri gönderilemedi. {skipped[0].Sku}: {skipped[0].Message}");
    }

    private static ServiceResult<ProductPublicationDraft>? Relayed<T>(ServiceResult<T> read) =>
        read.Error is { } error ? ServiceResult<ProductPublicationDraft>.Fail(error.Code, error.Message, error.Status, error.FieldErrors) : null;

    // Connection defaults this category can use, as ready payload entries keyed by attribute id. A
    // list default counts only while its value is active in the category's current value snapshot;
    // a free-text default only where the attribute accepts free text.
    private async Task<Dictionary<string, Dictionary<string, object?>>> ResolveAttributeDefaultsAsync(Guid tenantId, Guid connectionId, string categoryExternalId, IReadOnlyList<ReferenceItem> remoteAttributes, CancellationToken cancellationToken)
    {
        var resolved = new Dictionary<string, Dictionary<string, object?>>(StringComparer.Ordinal);
        var defaults = await db.ConnectionAttributeDefaults.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId)
            .ToListAsync(shared, cancellationToken);
        foreach (var attributeDefault in defaults)
        {
            var remote = remoteAttributes.FirstOrDefault(x => x.ExternalId == attributeDefault.ExternalAttributeId);
            if (remote is null || !long.TryParse(attributeDefault.ExternalAttributeId, NumberStyles.None, CultureInfo.InvariantCulture, out var attributeId)) continue;
            if (!string.IsNullOrWhiteSpace(attributeDefault.ExternalValueId))
            {
                if (!long.TryParse(attributeDefault.ExternalValueId, NumberStyles.None, CultureInfo.InvariantCulture, out var valueId)) continue;
                var scope = $"{categoryExternalId}/{attributeDefault.ExternalAttributeId}";
                var offered = await db.ReferenceListEntriesOf(tenantId).AnyAsync(item => item.ConnectionId == connectionId && item.ResourceType == "ATTRIBUTE_VALUES" && item.SnapshotScopeExternalId == scope && item.SnapshotIsCurrent
                    && item.ExternalId == attributeDefault.ExternalValueId && item.IsActive, shared, cancellationToken);
                if (offered) resolved[attributeDefault.ExternalAttributeId] = new() { ["attributeId"] = attributeId, ["attributeValueId"] = valueId };
            }
            else if (!string.IsNullOrWhiteSpace(attributeDefault.CustomValue) && remote.AllowsCustomValue == true)
            {
                resolved[attributeDefault.ExternalAttributeId] = new() { ["attributeId"] = attributeId, ["customAttributeValue"] = attributeDefault.CustomValue.Trim() };
            }
        }
        return resolved;
    }

    private async Task<ServiceResult<long>> ExternalValueAsync(Guid tenantId, Guid connectionId, string categoryExternalId, string attributeExternalId, Guid localValueId, string attribute, string value, CancellationToken cancellationToken,
        SizeMarks.OptionMatch? match = null)
    {
        var scope = $"{categoryExternalId}/{attributeExternalId}";
        var mappings = await VerifiedValueMappingsAsync(tenantId, connectionId, scope, localValueId, cancellationToken);
        var listed = await SizeMarks.ListedAlikeAsync(db, tenantId, connectionId, scope, match, mappings.Named.Select(item => item.Name), shared, cancellationToken);
        return ChooseUsableExternalValue(match is null ? mappings.Usable : mappings.Taken(name => match.Takes(name, listed))) is { } usable
            ? ServiceResult<long>.Ok(usable)
            : ServiceResult<long>.Fail(listed ? SizeMarks.OptionRefusal : PublicationValueRefusal.Code, PublicationValueRefusal.For("Trendyol", attribute, value, stale: mappings.All.Count > 0 && mappings.Usable.Count == 0), 422)
                .On(attributeExternalId, attribute, localValueId, value);
    }

    private async Task<bool> HasExternalValueAsync(Guid tenantId, Guid connectionId, string scope, SizeMarks.OptionMatch match, CancellationToken cancellationToken) =>
        ChooseUsableExternalValue((await VerifiedValueMappingsAsync(tenantId, connectionId, scope, match.Value.Id, cancellationToken)).Taken(name => match.Takes(name))) is not null;

    // Only a mapping in the current value snapshot that points at an active Trendyol value may be sent,
    // the same rule the readiness check applies. An older mapping outside the snapshot is not a fallback:
    // Trendyol rejects a value id it no longer offers for the category.
    internal static long? ChooseUsableExternalValue(IReadOnlyList<AttributeValueMapping> usable) => ChooseExternalValue(usable);

    // A barcode (or stock code) another product's variant already uses on the same connection: the
    // marketplace keeps one listing per code in a store, so creating a second one would collide. Codes are
    // compared without regard to case (a marketplace treats "abc-1" and "ABC-1" as one code, as the card's own
    // check does), and both the panel's own publications and the links an import made (the barcode the
    // marketplace holds for another variant, MarketplaceVariantLink.ExternalBarcode) count. A link whose
    // marketplace barcode was never read says nothing and is not counted.
    internal static async Task<string?> ConnectionDuplicateAsync(AppDbContext db, Guid tenantId, Guid connectionId, IReadOnlyCollection<Guid> variantIds, IReadOnlyCollection<string> barcodes, IReadOnlyCollection<string> linkKeys, CancellationToken cancellationToken)
    {
        if (barcodes.Count > 0)
        {
            var upperBarcodes = UpperCodes(barcodes);
            var listed = await (from listing in db.ChannelListingVariants.AsNoTracking()
                                join profile in db.ChannelListingProfiles.AsNoTracking() on new { listing.TenantId, Id = listing.ProfileId } equals new { profile.TenantId, profile.Id }
                                where listing.TenantId == tenantId && profile.ConnectionId == connectionId
                                    && listing.ExternalBarcode != null && upperBarcodes.Contains(listing.ExternalBarcode.ToUpper()) && !variantIds.Contains(listing.VariantId)
                                orderby listing.ExternalBarcode
                                select listing.ExternalBarcode).FirstOrDefaultAsync(cancellationToken);
            if (listed is not null) return listed;
            var imported = await db.MarketplaceVariantLinks.AsNoTracking()
                .Where(link => link.TenantId == tenantId && link.ConnectionId == connectionId && link.ExternalBarcode != null
                    && upperBarcodes.Contains(link.ExternalBarcode.ToUpper()) && !variantIds.Contains(link.VariantId))
                .OrderBy(link => link.ExternalBarcode)
                .Select(link => link.ExternalBarcode)
                .FirstOrDefaultAsync(cancellationToken);
            if (imported is not null) return imported;
        }
        if (linkKeys.Count == 0) return null;
        var upperKeys = UpperCodes(linkKeys);
        return await db.MarketplaceVariantLinks.AsNoTracking()
            .Where(link => link.TenantId == tenantId && link.ConnectionId == connectionId && upperKeys.Contains(link.ExternalId.ToUpper()) && !variantIds.Contains(link.VariantId))
            .OrderBy(link => link.ExternalId)
            .Select(link => link.ExternalId)
            .FirstOrDefaultAsync(cancellationToken);
    }

    // Codes as the duplicate check compares them: trimmed and upper-cased (invariant; barcodes hold no Turkish letters).
    internal static string[] UpperCodes(IEnumerable<string> codes) =>
        [.. codes.Where(code => !string.IsNullOrWhiteSpace(code)).Select(code => code.Trim().ToUpperInvariant()).Distinct(StringComparer.Ordinal)];

    internal static string ConnectionDuplicateMessage(string code) =>
        $"'{code}' kodu bu bağlantıda başka bir ürünün varyantında kullanılıyor; aynı mağazada iki ürün aynı barkodu veya stok kodunu kullanamaz.";

    // Named: every usable mapping with the Trendyol value's name; Usable: those the panel value's own name chooses from (SizeMarks.OwnSize).
    // A variant's size chooses after this (Taken), so one read serves 34 and 34" of one panel value.
    private sealed record ValueMappingCandidates(IReadOnlyList<AttributeValueMapping> All, int InCurrentSnapshot, IReadOnlyList<(AttributeValueMapping Mapping, string Name)> Named, string? PanelValue)
    {
        public IReadOnlyList<AttributeValueMapping> Usable { get; } = Own(Named, PanelValue);
        public IReadOnlyList<AttributeValueMapping> Taken(Func<string, bool> takes) => Own([.. Named.Where(item => takes(item.Name))], PanelValue);
        private static IReadOnlyList<AttributeValueMapping> Own(IReadOnlyList<(AttributeValueMapping Mapping, string Name)> named, string? panelValue) =>
            SizeMarks.OwnSize([.. named.Select(item => item.Mapping)], mapping => named.First(item => ReferenceEquals(item.Mapping, mapping)).Name, panelValue);
    }

    // Verified mappings of one panel value in one scope, plus the ones that are in the current
    // value snapshot and point at an active Trendyol value.
    // Kept for one build (BuildAsync starts it empty; the send builds inside its snapshot): every size of a colour asks for the same values.
    private readonly Dictionary<(Guid TenantId, Guid ConnectionId, string Scope, Guid LocalValueId), ValueMappingCandidates> readValueMappings = [];

    private async Task<ValueMappingCandidates> VerifiedValueMappingsAsync(Guid tenantId, Guid connectionId, string scope, Guid localValueId, CancellationToken cancellationToken)
    {
        if (readValueMappings.TryGetValue((tenantId, connectionId, scope, localValueId), out var read)) return read;
        return readValueMappings[(tenantId, connectionId, scope, localValueId)] = await ReadValueMappingsAsync(tenantId, connectionId, scope, localValueId, cancellationToken);
    }

    private async Task<ValueMappingCandidates> ReadValueMappingsAsync(Guid tenantId, Guid connectionId, string scope, Guid localValueId, CancellationToken cancellationToken)
    {
        var all = await db.AttributeValueMappings.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.LocalId == localValueId && x.ScopeExternalId == scope && x.Status == "VERIFIED")
            .ToListAsync(shared, cancellationToken);
        if (all.Count == 0) return new(all, 0, [], null);
        var currentSnapshotIds = await db.ReferenceSnapshots.AsNoTracking()
            .Where(snapshot => snapshot.TenantId == tenantId && snapshot.ConnectionId == connectionId && snapshot.ResourceType == "ATTRIBUTE_VALUES" && snapshot.ScopeExternalId == scope && snapshot.IsCurrent)
            .Select(snapshot => snapshot.Id)
            .ToListAsync(shared, cancellationToken);
        var current = all.Where(mapping => currentSnapshotIds.Contains(mapping.SnapshotId)).ToList();
        if (current.Count == 0) return new(all, 0, [], null);
        var snapshotIds = current.Select(mapping => mapping.SnapshotId).Distinct().ToArray();
        var externalIds = current.Select(mapping => mapping.ExternalId).Distinct().ToArray();
        var active = (await db.ReferenceEntriesOf(tenantId)
                .Where(item => item.TenantId == tenantId && snapshotIds.Contains(item.SnapshotId) && item.ResourceType == "ATTRIBUTE_VALUES" && externalIds.Contains(item.ExternalId) && item.IsActive)
                .Select(item => new { item.SnapshotId, item.ExternalId, item.Name })
                .ToListAsync(shared, cancellationToken))
            .GroupBy(item => (item.SnapshotId, item.ExternalId))
            .ToDictionary(group => group.Key, group => group.First().Name);
        var named = current.Where(mapping => active.ContainsKey((mapping.SnapshotId, mapping.ExternalId))).Select(mapping => (mapping, active[(mapping.SnapshotId, mapping.ExternalId)])).ToList();
        var panelValue = named.Count < 2 ? null
            : await db.AttributeValues.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == localValueId).Select(x => x.Value).SingleOrDefaultAsync(shared, cancellationToken);
        return new(all, current.Count, named, panelValue);
    }

    // One panel value may be mapped to several Trendyol values in the same scope (for example a
    // value name Trendyol lists twice). Only one can be sent, so the most recently verified mapping
    // — the user's latest choice — wins (among 36 and 36" the panel value's own size, SizeMarks.OwnSize); ids are time-ordered (UUIDv7) and break ties. Before, the
    // single-row lookup threw and the publish job ended in manual review.
    internal static long? ChooseExternalValue(IEnumerable<AttributeValueMapping> mappings) => mappings
        .OrderByDescending(mapping => mapping.VerifiedAt ?? DateTimeOffset.MinValue)
        .ThenByDescending(mapping => mapping.Id)
        .Select(mapping => long.TryParse(mapping.ExternalId, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : (long?)null)
        .FirstOrDefault(value => value is not null);

    private static AttributeMapping SelectMappingForLocal(IReadOnlyList<AttributeMapping> mappings, IReadOnlyList<ReferenceItem> remoteAttributes) => mappings
        .OrderBy(mapping => IsWebColorOptionName(remoteAttributes.FirstOrDefault(item => item.ExternalId == mapping.ExternalId)?.Name) ? 1 : 0)
        .ThenBy(mapping => mapping.ExternalId, StringComparer.Ordinal)
        .First();

    private static bool IsWebColorOptionName(string? value)
    {
        var normalized = value?.Trim().ToUpperInvariant().Replace(" ", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal);
        return normalized is "WEBCOLOR" or "WEBCOLOUR" or "WEBRENK";
    }

    private static string? CustomValue(ProductAttributeAssignment value) => value.TextValue?.Trim()
        ?? value.NumberValue?.ToString(CultureInfo.InvariantCulture)
        ?? value.BooleanValue?.ToString().ToLowerInvariant();

    private static string NormalizeLabel(string value) => value.Trim().ToUpperInvariant();

    // Model Kaydı Faz 2b, the productMainId a Trendyol send carries (owner, 14 Nov 2026: "eşlenmiş olduğuna eklesin"). The
    // model link (the productMainId an import read from the model's Trendyol product, held by a variant link of the model:
    // MarketplaceModelLinks.ForCardAsync) is the code Trendyol keeps the model by (a model is its brand and its code, so a
    // code under several brands is several models, each with its own link). ProductMainIdFor decides between it and the
    // panel's model code.
    private static async Task<string> TrendyolProductMainIdAsync(AppDbContext db, Guid tenantId, Guid connectionId, CatalogCard product, Guid[] cardVariantIds, string panelCode, CancellationToken cancellationToken)
    {
        string? modelLinkCode = null;
        if (await MarketplaceModelLinks.ForCardAsync(db, tenantId, connectionId, product.FamilyId, cancellationToken, cardLinksAreModelLevel: false) is { ExternalId: { } linked } modelLink)
        {
            var modelKey = await db.ProductModels.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == modelLink.ModelId).Select(x => x.ModelCodeKey).SingleOrDefaultAsync(cancellationToken);
            if (modelKey is not null) modelLinkCode = linked;
        }
        var onMarketplace = await db.MarketplaceProductLinks.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ProductId == product.Id, cancellationToken)
            || await db.MarketplaceVariantLinks.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && cardVariantIds.Contains(x.VariantId), cancellationToken);
        var sentBefore = onMarketplace ? null : await SentProductMainIdAsync(db, tenantId, connectionId, product.Id, cancellationToken);
        return ProductMainIdFor(panelCode, onMarketplace, sentBefore, modelLinkCode);
    }

    // The productMainId the card's last Trendyol create carried, when that send reached Trendyol or is still to go
    // (a job cancelled, or dead before it was submitted, sent nothing). Null when there is none.
    private static async Task<string?> SentProductMainIdAsync(AppDbContext db, Guid tenantId, Guid connectionId, Guid productId, CancellationToken cancellationToken)
    {
        var prefix = $"product-create:{connectionId:N}:{productId:N}:";
        var jobs = await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.JobType == MarketplaceJobTypes.ProductCreate && x.JobDedupKey.StartsWith(prefix) && x.Status != JobStatus.Cancelled)
            .OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id)
            .Select(x => new { x.Status, x.PayloadJson })
            .Take(20)
            .ToListAsync(cancellationToken);
        foreach (var job in jobs)
        {
            try
            {
                if (JsonSerializer.Deserialize<ProductPublicationJobPayload>(job.PayloadJson) is not { } payload) continue;
                if (job.Status == JobStatus.Dead && payload.SubmittedAt is null && payload.ExternalOperationId is null) continue;
                using var draft = JsonDocument.Parse(payload.PayloadJson);
                if (draft.RootElement.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
                    foreach (var item in items.EnumerateArray())
                        if (item.TryGetProperty("productMainId", out var code) && code.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(code.GetString()))
                            return code.GetString()!.Trim();
            }
            catch (JsonException)
            {
            }
        }
        return null;
    }

    // panelCode: the card's model code. onMarketplace: the card has a product or variant link on the connection (some of
    // it is on Trendyol already). sentBefore: the productMainId of the card's last create that went or is to go.
    // modelLinkCode: the verified model link's productMainId (null for none, or for an ambiguous model).
    // - A card on Trendyol keeps today's rule, so no live variant moves: the panel code, or the model link's spelling of
    //   the same code (Trendyol compares case-sensitively; live 7 Nov 2026 "Ryp003t" / "RYP003T").
    // - A card sent before and not linked yet (waiting for approval) keeps the code it went with while that is still the
    //   panel code (any spelling) or the model link's; otherwise it goes by today's rule.
    // - A new colour card (nothing sent) takes the model link's productMainId, so Trendyol adds it as a new colour of
    //   the product the model is linked to, even when the panel's model code differs.
    internal static string ProductMainIdFor(string panelCode, bool onMarketplace, string? sentBefore, string? modelLinkCode)
    {
        static bool Usable(string? code) => !string.IsNullOrWhiteSpace(code) && code.Trim().Length <= 40;
        var panelKey = ProductFamilyKeyPolicy.ModelCodeKey(panelCode);
        var linked = Usable(modelLinkCode) ? modelLinkCode!.Trim() : null;
        var sameSpelling = linked is not null && ProductFamilyKeyPolicy.ModelCodeKey(linked) == panelKey ? linked : null;
        if (onMarketplace) return sameSpelling ?? panelCode;
        if (Usable(sentBefore))
        {
            var sent = sentBefore!.Trim();
            return ProductFamilyKeyPolicy.ModelCodeKey(sent) == panelKey || string.Equals(sent, linked, StringComparison.Ordinal) ? sent : sameSpelling ?? panelCode;
        }
        return linked ?? panelCode;
    }

    internal static bool HasDesi(decimal? desi) => desi is > 0;

    // The desi lives on the variants (ProductVariant.Desi); the editor's Desi field writes it to every variant of the card.
    internal static string DesiMissingMessage(string sku) =>
        $"'{sku.Trim()}' için desi girilmemiş; Trendyol kargo ücretini desiye göre hesapladığı için tahmini bir değer gönderilmez. Ürünü düzenleyip Desi alanına ürünün desisini girin, kaydedin ve tekrar deneyin.";

    internal static bool IsTrendyolVatRate(decimal rate) => rate is 0m or 1m or 10m or 20m;

    // The delivery days a marketplace gets: a listing's own override, else the product card's Teslimat Süresi; none of
    // them (a card that predates the field) sends no delivery time, as before.
    internal static int? DeliveryDays(int? listingDays, int? productDays) => listingDays is > 0 ? listingDays : productDays is > 0 ? productDays : null;

    private static bool IsValidBarcode(string value) => value.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_');

    public static bool IsPublicHttpsUrl(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || string.IsNullOrWhiteSpace(uri.Host) || !string.IsNullOrEmpty(uri.UserInfo) || uri.IsLoopback || !ProductMediaRules.IsPublicHost(uri.Host)) return false;
        return !IPAddress.TryParse(uri.Host, out var address) || PublicInternetAddress.Allows(address);
    }

    internal static string? BuildPublicProductMediaUrl(string? publicBaseUrl, Guid assetId)
    {
        if (!IsPublicHttpsUrl(publicBaseUrl ?? "") || !Uri.TryCreate(publicBaseUrl, UriKind.Absolute, out var baseUri)
            || baseUri.AbsolutePath != "/" || !string.IsNullOrEmpty(baseUri.Query) || !string.IsNullOrEmpty(baseUri.Fragment)) return null;
        var url = new Uri(baseUri, $"/api/v1/public/product-media/{assetId:D}/content").AbsoluteUri;
        return url.Length <= 512 ? url : null;
    }

    // Hepsiburada's address of a stored JPEG or PNG: .../content-1800.jpg, the same picture as a plain sRGB JPEG of at
    // most 1800 px without metadata, served with the bare address's check (live 13 Dec 2026: Hepsiburada refused the bare
    // .../content, then a 2400x3600 JPEG with an ICC profile under .../content.jpg). A type the endpoint does not serve
    // keeps the bare address. Only Hepsiburada uses it: the other marketplaces keep the bare address they already hold,
    // since a changed address reads as a new picture there.
    internal static string? BuildMarketplaceJpegPublicProductMediaUrl(string? publicBaseUrl, Guid assetId, string? mimeType)
    {
        var url = BuildPublicProductMediaUrl(publicBaseUrl, assetId);
        if (url is null || PublicProductMediaAddress.Extension(mimeType) is null) return url;
        var jpeg = $"{url[..^"content".Length]}{PublicProductMediaAddress.MarketplaceJpegName}";
        return jpeg.Length <= 512 ? jpeg : null;
    }

    // sizeChartUrl: the card's size chart, which goes last and stays the last picture sent even when the list is
    // longer than the marketplace takes. It is told by its url after the blanks and duplicates are gone (Ş2).
    internal static IReadOnlyList<string> SelectPublicationImageUrls(IEnumerable<string?> imageUrls, string? sizeChartUrl = null, int limit = MaximumPublicationImageCount) =>
        SizeCharts.SizeChartPlacement.TakeKeepingChart(imageUrls
            .Where(url => !string.IsNullOrWhiteSpace(url))
            .Select(url => url!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray(), limit, sizeChartUrl);

    private static ServiceResult<T> NotFound<T>() => ServiceResult<T>.Fail("RESOURCE_NOT_FOUND", "Kayıt bulunamadı.", 404);
    private static ServiceResult<ProductPublicationDraft> Fail(string code, string message, string? field = null, string? fieldMessage = null, int status = 422) => ServiceResult<ProductPublicationDraft>.Fail(code, message, status, field is null ? null : new Dictionary<string, string[]> { [field] = [fieldMessage ?? message] });
}
