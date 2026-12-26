using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Pazarama;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

internal sealed record PazaramaAttributeDraft(string AttributeId, string ValueId);
internal sealed record PazaramaProductDraft(
    string Name, string DisplayName, string Description, string BrandId, string CategoryId, string GroupCode, string Code, string StockCode,
    int Desi, int StockCount, int VatRate, decimal ListPrice, decimal SalePrice, IReadOnlyList<string> Images, IReadOnlyList<PazaramaAttributeDraft> Attributes);

// Pazarama product create body (isortagim.pazarama.com "Ürün Ekleme"). Every variant is one product keyed
// by its barcode (code); variants of one model share a groupCode. The category must be a leaf, the brand
// comes from the verified brand mapping, and every attribute goes by value id: Pazarama has no free text,
// so a panel value without a verified value mapping stops the publication with a clear message.
internal sealed class PazaramaProductPublicationComposer(AppDbContext db, IConfiguration configuration, PublicationSharedReads? shared = null)
{
    internal const int MaxNameLength = 100;
    internal const int MaxGroupCodeLength = 10;
    private static readonly IReadOnlySet<int> VatRates = new HashSet<int> { 0, 1, 10, 20 };

    public async Task<ServiceResult<ProductPublicationDraft>> BuildAsync(Guid tenantId, Guid productId, Guid connectionId, CancellationToken cancellationToken, bool onlyUnsentVariants = false, PublicationDryRun? run = null)
    {
        var product = await EffectiveCatalog.Products(db).SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == productId, shared, cancellationToken);
        if (product is null) return NotFound();
        if (product.Status == ProductStatus.Archived) return Fail("PRODUCT_ARCHIVED", "Arşivlenmiş ürün yayınlanamaz.");
        if (product.Status == ProductStatus.Draft) return Fail(ProductDraftPolicy.SendBlockedCode, ProductDraftPolicy.SendBlockedMessage);
        var connection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == connectionId && x.PlatformCode == PlatformCodes.Pazarama, shared, cancellationToken);
        if (connection is null) return NotFound();
        var profile = run.ProfileOf(await db.ChannelListingProfiles.AsNoTracking()
            .SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ProductId == productId && x.ConnectionId == connectionId, cancellationToken), tenantId, productId, connectionId);
        if (profile is null) return Fail("LISTING_PROFILE_REQUIRED", ImportedListingProfiles.MissingPublicationMessage("Pazarama"));
        if (!profile.Enabled) return Fail("LISTING_PROFILE_DISABLED", "Bu mağazadaki yayın kaydı devre dışı; yayın işi oluşturulamaz.");

        // The stages below run in this order; each goes on to the next or stops the build with its refusal.
        var state = new PazaramaDraftState(tenantId, productId, connectionId, product, profile, onlyUnsentVariants, run);
        if (await CheckMappingsAsync(state, cancellationToken) is { Stops: true } mappings) return mappings.Answer;
        if (await SelectVariantsAsync(state, cancellationToken) is { Stops: true } selection) return selection.Answer;
        if (await LoadSalesDataAsync(state, cancellationToken) is { Stops: true } salesData) return salesData.Answer;
        if (await LoadMediaAndTextsAsync(state, cancellationToken) is { Stops: true } texts) return texts.Answer;
        return await ComposeProductsAsync(state, cancellationToken);
    }

    // Where a stage leaves the build (StageOutcome): StageOutcome.Continue() goes on to the next stage, Stop(refusal) ends it
    // with that refusal. Only a refusal stops a stage: a succeeded result here would end the build silently with no draft, so it throws.
    private static StageStop<ServiceResult<ProductPublicationDraft>> Stop(ServiceResult<ProductPublicationDraft> refusal) => StageOutcome.Stop(refusal.Succeeded
        ? throw new InvalidOperationException("A publication stage stops only with a refusal; it was given a succeeded result. Return StageOutcome.Continue() to go on.")
        : refusal);

    private sealed record OptionRow(Guid VariantId, string Label, string ValueLabel);
    private sealed record MediaRow(Guid? VariantId, Guid Id, string Classification, string RelativePath);

    // What the stages share. Each stage reads what the stages before it set; Attributes and EmittedIds are the product
    // being built, started again for each variant.
    private sealed class PazaramaDraftState(Guid tenantId, Guid productId, Guid connectionId, CatalogCard product, ChannelListingProfile profile, bool onlyUnsentVariants, PublicationDryRun? run)
    {
        public Guid TenantId { get; } = tenantId;
        public Guid ProductId { get; } = productId;
        public Guid ConnectionId { get; } = connectionId;
        public CatalogCard Product { get; } = product;
        public ChannelListingProfile Profile { get; } = profile;
        public bool OnlyUnsentVariants { get; } = onlyUnsentVariants;
        public PublicationDryRun? Run { get; } = run;
        public CategoryMapping CategoryMapping { get; set; } = null!;
        public BrandMapping BrandMapping { get; set; } = null!;
        public Guid RemoteCategoryId { get; set; }
        public Guid RemoteBrandId { get; set; }
        public List<ReferenceItem> RemoteAttributes { get; set; } = [];
        public Dictionary<string, ReferenceItem> RemoteById { get; set; } = [];
        public Dictionary<Guid, IReadOnlyList<AttributeMapping>> MappingsByLocalId { get; set; } = [];
        public Dictionary<string, PazaramaAttributeDraft> AttributeDefaults { get; set; } = [];
        public List<ProductAttributeAssignment> Assignments { get; set; } = [];
        public List<CatalogVariant> CardVariants { get; set; } = [];
        public string GroupCode { get; set; } = "";
        public List<CatalogVariant> Variants { get; set; } = [];
        public List<OptionRow> OptionRows { get; set; } = [];
        public List<AttributeDefinition> LocalAttributes { get; set; } = [];
        public List<AttributeValue> LocalValues { get; set; } = [];
        public Dictionary<Guid, ChannelOffer> Offers { get; set; } = [];
        public Dictionary<Guid, InventoryItem> Inventories { get; set; } = [];
        public Guid? SizeChartAssetId { get; set; }
        public PublicationColours Colours { get; set; } = null!;
        public List<MediaRow> Media { get; set; } = [];
        public MediaRow? ChartRow { get; set; }
        public string Title { get; set; } = "";
        public string Description { get; set; } = "";
        public List<PazaramaAttributeDraft> Attributes { get; set; } = [];
        public HashSet<string> EmittedIds { get; set; } = [];
    }

    // The category (a leaf) and brand mappings of the current snapshots, the attribute snapshot and mappings (GUID ids),
    // the required attributes mapped or filled by a default, and the connection's defaults.
    private async Task<StageOutcome<ServiceResult<ProductPublicationDraft>>> CheckMappingsAsync(PazaramaDraftState state, CancellationToken cancellationToken)
    {
        var (tenantId, connectionId, product, profile, run) = (state.TenantId, state.ConnectionId, state.Product, state.Profile, state.Run);
        var categoryMapping = product.CategoryId is Guid categoryId
            ? await db.CategoryMappings.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.LocalId == categoryId && x.Status == "VERIFIED")
                .Join(db.ReferenceSnapshots.AsNoTracking()
                    .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == "CATEGORIES" && x.IsCurrent),
                    mapping => mapping.SnapshotId, snapshot => snapshot.Id, (mapping, _) => mapping)
                .SingleOrDefaultAsync(shared, cancellationToken)
            : null;
        var remoteCategoryId = Guid.Empty;
        if (categoryMapping is null)
        {
            var unmapped = await CategoryMappingRequirement.MessageAsync(db, tenantId, connectionId, product.CategoryId, "Pazarama", cancellationToken, shared);
            if (run.Stops(Fail(CategoryMappingRequirement.Code, unmapped, "categoryId")) is { } refusal) return Stop(refusal);
        }
        else if (!Guid.TryParse(categoryMapping.ExternalId, out remoteCategoryId) || remoteCategoryId == Guid.Empty)
        {
            if (run.Stops(Fail("CATEGORY_MAPPING_INVALID", "Pazarama kategori kimliği bir GUID olmalıdır.", "categoryId")) is { } refusal) return Stop(refusal);
        }
        else if (!string.IsNullOrWhiteSpace(profile.ExternalCategoryId) && profile.ExternalCategoryId != categoryMapping.ExternalId)
        {
            if (run.Stops(Fail("LISTING_MAPPING_CONFLICT", await ListingMappingConflict.CategoryAsync(db, categoryMapping, profile.ExternalCategoryId, "Pazarama", cancellationToken), status: 409)) is { } refusal) return Stop(refusal);
        }
        else if (!await db.ReferenceEntriesOf(tenantId)
            .AnyAsync(x => x.TenantId == tenantId && x.SnapshotId == categoryMapping.SnapshotId && x.ResourceType == "CATEGORIES"
                && x.ExternalId == categoryMapping.ExternalId && x.IsActive && x.IsLeaf, shared, cancellationToken))
        {
            if (run.Stops(Fail("CATEGORY_LEAF_REQUIRED", "Pazarama'da ürün yalnız en alt kategoriye açılabilir; kategori eşlemesini bir alt kategoriye güncelleyin.", "categoryId")) is { } refusal) return Stop(refusal);
        }

        var remoteBrandId = Guid.Empty;
        var (brandMapping, brandRefusal) = await BrandMappingRequirement.ReadAsync(db, tenantId, connectionId, product.BrandId, "Pazarama", cancellationToken, shared);
        if (brandMapping is null)
        {
            if (run.Stops(Fail(BrandMappingRequirement.Code, brandRefusal!, "brandId")) is { } refusal) return Stop(refusal);
        }
        else if (!Guid.TryParse(brandMapping.ExternalId, out remoteBrandId) || remoteBrandId == Guid.Empty)
        {
            if (run.Stops(Fail("MAPPING_IDENTIFIER_INVALID", "Pazarama marka kimliği bir GUID olmalıdır.", "brandId")) is { } refusal) return Stop(refusal);
        }
        else if (!string.IsNullOrWhiteSpace(profile.ExternalBrandId) && profile.ExternalBrandId != brandMapping.ExternalId)
        {
            if (run.Stops(Fail("LISTING_MAPPING_CONFLICT", await ListingMappingConflict.BrandAsync(db, brandMapping, profile.ExternalBrandId, "Pazarama", cancellationToken), status: 409)) is { } refusal) return Stop(refusal);
        }
        if (categoryMapping is null) return StageOutcome.Continue();

        var categorySnapshot = await db.ReferenceSnapshots.AsNoTracking()
            .SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == "CATEGORY_ATTRIBUTES"
                && x.ScopeExternalId == categoryMapping.ExternalId && x.IsCurrent, shared, cancellationToken);
        if (categorySnapshot is null)
            return run.Stops(Fail("ATTRIBUTE_SNAPSHOT_REQUIRED",
                "Seçilen Pazarama kategorisinin güncel özellik listesi gerekir; Eşleştirmeler › Kategori Eşleme'de kategorinin özelliklerini Pazaryerinden Güncelle ile okuyun.")) is { } unread ? Stop(unread) : StageOutcome.Continue();
        var remoteAttributes = await db.ReferenceEntriesOf(tenantId).Where(x => x.TenantId == tenantId && x.SnapshotId == categorySnapshot.Id && x.ResourceType == "CATEGORY_ATTRIBUTES" && x.IsActive).ToListAsync(shared, cancellationToken);
        var attributeMappings = await db.AttributeMappings.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ScopeExternalId == categoryMapping.ExternalId
                && x.SnapshotId == categorySnapshot.Id && x.Status == "VERIFIED")
            .ToListAsync(shared, cancellationToken);
        if (AttributeFieldConflict.Find(attributeMappings) is { } conflict)
            return run.Stops(await AttributeFieldConflict.RefusalAsync<ProductPublicationDraft>(db, tenantId, connectionId, "Pazarama", categoryMapping.ExternalId, conflict, remoteAttributes, cancellationToken)) is { } twice
                ? Stop(twice) : StageOutcome.Continue();
        var remoteById = remoteAttributes.ToDictionary(x => x.ExternalId, StringComparer.OrdinalIgnoreCase);
        var mappingsByLocalId = AttributeFieldConflict.ByLocalId(attributeMappings);
        var staleNames = await AttributeFieldConflict.StaleNamesAsync(db, tenantId, attributeMappings, remoteById.ContainsKey, cancellationToken);
        foreach (var mapping in attributeMappings)
        {
            if (!remoteById.ContainsKey(mapping.ExternalId))
                if (run.Stops(Fail("ATTRIBUTE_MAPPING_STALE", AttributeFieldConflict.StaleMessage("Pazarama", staleNames[mapping.LocalId]), status: 409).On(mapping.ExternalId, staleNames[mapping.LocalId])) is { } refusal) return Stop(refusal);
            if (!Guid.TryParse(mapping.ExternalId, out _))
                if (run.Stops(Fail("MAPPING_IDENTIFIER_INVALID", "Pazarama özellik kimlikleri GUID olmalıdır.")) is { } refusal) return Stop(refusal);
        }
        var missingRequiredExternalIds = RequiredAttributeMappingPolicy.FindMissingExternalIds(
            categorySnapshot.Id,
            remoteAttributes.Where(x => x.IsRequired == true).Select(x => new RequiredAttributeMappingReference(categorySnapshot.Id, x.ExternalId)),
            attributeMappings.Select(x => new RequiredAttributeMappingReference(x.SnapshotId, x.ExternalId)));
        var attributeDefaults = await ResolveAttributeDefaultsAsync(tenantId, connectionId, categoryMapping.ExternalId, remoteAttributes, cancellationToken);
        foreach (var required in remoteAttributes.Where(x => missingRequiredExternalIds.Contains(x.ExternalId) && !attributeDefaults.ContainsKey(x.ExternalId)))
            if (run.Stops(Fail("REQUIRED_ATTRIBUTE_MAPPING_REQUIRED", $"Zorunlu Pazarama özelliği '{required.Name}' eşlenmemiş.").On(required)) is { } refusal) return Stop(refusal);
        (state.CategoryMapping, state.BrandMapping, state.RemoteCategoryId, state.RemoteBrandId) = (categoryMapping, brandMapping!, remoteCategoryId, remoteBrandId);
        (state.RemoteAttributes, state.RemoteById, state.MappingsByLocalId, state.AttributeDefaults) = (remoteAttributes, remoteById, mappingsByLocalId, attributeDefaults);
        return StageOutcome.Continue();
    }

    // The mapped attribute values, the group code, and the variants this send carries (an adding send only the ones not
    // there yet) with usable, unique barcodes and stock codes.
    private async Task<StageOutcome<ServiceResult<ProductPublicationDraft>>> SelectVariantsAsync(PazaramaDraftState state, CancellationToken cancellationToken)
    {
        var (tenantId, productId, connectionId, product, mappingsByLocalId, run) = (state.TenantId, state.ProductId, state.ConnectionId, state.Product, state.MappingsByLocalId, state.Run);
        // A panel attribute the marketplace category has no field for (Cep on Hepsiburada Bluz) is not sent: only mapped
        // attributes travel. Required marketplace fields are still checked above and per variant.
        var assignments = (await db.ProductAttributeAssignments.AsNoTracking().Where(x => x.TenantId == tenantId && x.ProductId == productId).OrderBy(x => x.SortOrder).ThenBy(x => x.Id).ToListAsync(shared, cancellationToken))
            .Where(x => mappingsByLocalId.ContainsKey(x.AttributeId)).ToList();
        var cardVariants = await EffectiveCatalog.Variants(db).Where(x => x.TenantId == tenantId && x.ProductId == productId && x.Status != ProductStatus.Archived).OrderBy(x => x.Id).ToListAsync(shared, cancellationToken);
        if (cardVariants.Count == 0) return Stop(Fail("PRODUCT_VARIANT_REQUIRED", "Yayın için en az bir etkin varyant gerekir."));
        // groupCode comes from the whole card, so the variants a matched card adds join its Pazarama group: the group the
        // card's product link records ("group:<code>", read from Pazarama), else the one the panel derives from the model code.
        // KATALOG-14 phase D5b: the model's code (EffectiveCatalog.CardModelCodesAsync).
        var modelCodes = await EffectiveCatalog.CardModelCodesAsync(db, tenantId, productId, cardVariants.Select(x => x.ModelCode), cancellationToken, shared: shared);
        if (modelCodes.Count != 1 || string.IsNullOrWhiteSpace(modelCodes[0]))
            if (run.Stops(Fail("MODEL_CODE_REQUIRED", "Pazarama varyant grubu tek bir ortak model kodu kullanmalıdır.")) is { } refusal) return Stop(refusal);
        var groupCode = GroupCode(modelCodes.FirstOrDefault() ?? "");
        var variants = cardVariants;
        if (state.OnlyUnsentVariants)
        {
            var present = await PublicationUnsentVariants.PresentAsync(db, tenantId, connectionId, [.. cardVariants.Select(x => x.Id)], cancellationToken);
            if (PublicationUnsentVariants.Unsent(cardVariants, x => x.Id, present) is not { } unsent) return Stop(Fail("PRODUCT_ALREADY_LIVE", PublicationUnsentVariants.AllPresentMessage("Pazarama"), status: 409));
            variants = [.. unsent];
            if (present.Count > 0 && ExistingGroupCode(await db.MarketplaceProductLinks.AsNoTracking()
                    .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ProductId == productId)
                    .Select(x => x.ExternalId).ToListAsync(cancellationToken)) is { } existingGroup)
                groupCode = existingGroup;
        }
        // Model Kaydı Faz 2: a colour card with no Pazarama product of its own joins the group its model already has there
        // (the model link an import recorded, still held by a variant link of the model); without one, the derived code.
        if (!await db.MarketplaceProductLinks.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ProductId == productId, cancellationToken)
            && await MarketplaceModelLinks.ForCardAsync(db, tenantId, connectionId, product.FamilyId, cancellationToken) is { } modelLink
            && ExistingGroupCode([modelLink.ExternalId]) is { } modelGroup)
            groupCode = modelGroup;
        if (variants.Count > PazaramaProductPayloadRules.MaxProductsPerRequest)
            if (run.Stops(Fail("PRODUCT_BATCH_LIMIT_EXCEEDED", $"Tek Pazarama ürün açma isteğinde en fazla {PazaramaProductPayloadRules.MaxProductsPerRequest} varyant gönderilebilir.")) is { } refusal) return Stop(refusal);
        state.CardVariants = cardVariants;
        if (variants.Any(x => string.IsNullOrWhiteSpace(x.Barcode) || x.Barcode.Trim().Length > 500)) return Stop(Fail("BARCODE_REQUIRED", "Pazarama ürün açma için her varyantın barkodu (en fazla 500 karakter) olmalıdır."));
        if (variants.Any(x => string.IsNullOrWhiteSpace(x.Sku) || x.Sku.Trim().Length > 100))
            if (run.Stops(Fail("STOCK_CODE_INVALID", "Pazarama stok kodu olarak kullanılan SKU boş olmamalı ve en fazla 100 karakter olmalıdır.")) is { } refusal) return Stop(refusal);
        if (variants.Select(x => x.Barcode!.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() != variants.Count)
            if (run.Stops(Fail("BARCODE_DUPLICATE", "Pazarama ürün açma isteğindeki barkodlar benzersiz olmalıdır.")) is { } refusal) return Stop(refusal);
        // Pazarama keys a listing by its barcode (the variant link carries it).
        var publishedBarcodes = variants.Select(x => x.Barcode!.Trim()).ToArray();
        if (await ProductPublicationComposer.ConnectionDuplicateAsync(db, tenantId, connectionId, variants.Select(x => x.Id).ToArray(), publishedBarcodes, publishedBarcodes, cancellationToken) is { } takenBarcode)
            if (run.Stops(Fail("BARCODE_DUPLICATE", ProductPublicationComposer.ConnectionDuplicateMessage(takenBarcode), status: 409)) is { } taken) return Stop(taken);
        (state.Assignments, state.CardVariants, state.GroupCode, state.Variants) = (assignments, cardVariants, groupCode, variants);
        return StageOutcome.Continue();
    }

    // The variants' options, the mapped panel attributes and values, and every variant's Pazarama price and MAIN stock.
    private async Task<StageOutcome<ServiceResult<ProductPublicationDraft>>> LoadSalesDataAsync(PazaramaDraftState state, CancellationToken cancellationToken)
    {
        var (tenantId, productId, connectionId, mappingsByLocalId, variants, run) = (state.TenantId, state.ProductId, state.ConnectionId, state.MappingsByLocalId, state.Variants, state.Run);
        var variantIds = variants.Select(x => x.Id).ToArray();
        var optionRows = await (from option in db.ProductOptions.AsNoTracking()
                                join optionValue in db.ProductOptionValues.AsNoTracking() on new { option.TenantId, OptionId = option.Id } equals new { optionValue.TenantId, OptionId = optionValue.OptionId }
                                join variantOption in db.VariantOptionValues.AsNoTracking() on new { optionValue.TenantId, OptionValueId = optionValue.Id } equals new { variantOption.TenantId, OptionValueId = variantOption.OptionValueId }
                                where option.TenantId == tenantId && option.ProductId == productId && variantIds.Contains(variantOption.VariantId)
                                select new OptionRow(variantOption.VariantId, option.Label, optionValue.Label)).ToListAsync(shared, cancellationToken);
        var localAttributes = await db.AttributeDefinitions.AsNoTracking().Where(x => x.TenantId == tenantId && mappingsByLocalId.Keys.Contains(x.Id)).ToListAsync(shared, cancellationToken);
        var localValues = await db.AttributeValues.AsNoTracking().Where(x => x.TenantId == tenantId && mappingsByLocalId.Keys.Contains(x.AttributeId) && x.IsActive).ToListAsync(shared, cancellationToken);
        var offers = await db.ChannelOffers.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && variantIds.Contains(x.VariantId) && x.Status == "ACTIVE").ToDictionaryAsync(x => x.VariantId, cancellationToken);
        var inventories = await db.InventoryItems.AsNoTracking().Where(x => x.TenantId == tenantId && variantIds.Contains(x.VariantId) && x.LocationCode == "MAIN").ToDictionaryAsync(x => x.VariantId, cancellationToken);
        run.OffersOf(offers, variantIds);
        OfferModelVat.Apply(offers, state.Product.VatRate);
        if (offers.Count != variants.Count)
            if (run.Stops(Fail("CHANNEL_OFFER_REQUIRED", "Her varyant için etkin Pazarama fiyat teklifi gerekir.")) is { } refusal) return Stop(refusal);
        if (inventories.Count != variants.Count)
            if (run.Stops(Fail("INVENTORY_REQUIRED", "Her varyant için MAIN stok kaydı gerekir.")) is { } refusal) return Stop(refusal);
        (state.OptionRows, state.LocalAttributes, state.LocalValues, state.Offers, state.Inventories) = (optionRows, localAttributes, localValues, offers, inventories);
        return StageOutcome.Continue();
    }

    // The card's pictures (the model's size chart, the colour rule), and the title and description sent.
    private async Task<StageOutcome<ServiceResult<ProductPublicationDraft>>> LoadMediaAndTextsAsync(PazaramaDraftState state, CancellationToken cancellationToken)
    {
        var (tenantId, productId, product, profile, cardVariants) = (state.TenantId, state.ProductId, state.Product, state.Profile, state.CardVariants);
        var sizeChartAssetId = await SizeCharts.SizeChartPlacement.ModelAssetIdAsync(db, tenantId, product, cardVariants, cancellationToken, shared: shared);
        // Every size of a colour goes with the colour's pictures (PublicationVariantMedia, colour rule).
        var colours = await PublicationColours.LoadAsync(db, tenantId, product, cardVariants, cancellationToken, shared: shared);
        var media = await (from productMedia in db.ProductMedia.AsNoTracking()
                           join asset in db.FileAssets.AsNoTracking() on productMedia.FileAssetId equals asset.Id
                           where productMedia.TenantId == tenantId && productMedia.ProductId == productId && productMedia.Status == "ACTIVE" && asset.TenantId == tenantId && asset.Status == "ACTIVE" && asset.ArchivedAt == null
                           orderby productMedia.SortOrder, productMedia.Id
                           select new MediaRow(productMedia.VariantId, asset.Id, asset.Classification, asset.RelativePath)).ToListAsync(shared, cancellationToken);
        // The model's size chart for a card whose own rows lack it (another colour card holds it): it goes last all the same.
        var modelChart = await SizeCharts.SizeChartPlacement.MissingAssetAsync(db, tenantId, sizeChartAssetId, media.Select(x => x.Id), cancellationToken);
        var chartRow = modelChart is null ? null : new MediaRow(null, modelChart.Id, modelChart.Classification, modelChart.RelativePath);
        var title = (profile.TitleOverride ?? product.Title).Trim();
        var description = (profile.DescriptionOverride ?? product.Description).Trim();
        if (title.Length is < 1 or > MaxNameLength)
            if (state.Run.Stops(Fail("PRODUCT_TITLE_INVALID", $"Pazarama ürün adı 1-{MaxNameLength} karakter olmalıdır; ürün adını kısaltın.", "title")) is { } refusal) return Stop(refusal);
        if (description.Length == 0)
            if (state.Run.Stops(Fail("PRODUCT_DESCRIPTION_INVALID", "Pazarama ürün açıklaması boş olamaz.")) is { } refusal) return Stop(refusal);
        (state.SizeChartAssetId, state.Colours, state.Media, state.ChartRow, state.Title, state.Description) = (sizeChartAssetId, colours, media, chartRow, title, description);
        return StageOutcome.Continue();
    }

    // One product per variant, in order: its price, VAT, desi and pictures, its assigned attributes, its options, then the
    // defaults and the required check; the first refusal stops the build. Then the checked body.
    private async Task<ServiceResult<ProductPublicationDraft>> ComposeProductsAsync(PazaramaDraftState state, CancellationToken cancellationToken)
    {
        var (variants, offers, inventories, sizeChartAssetId, title, description) = (state.Variants, state.Offers, state.Inventories, state.SizeChartAssetId, state.Title, state.Description);
        var (remoteBrandId, remoteCategoryId, groupCode, run) = (state.RemoteBrandId, state.RemoteCategoryId, state.GroupCode, state.Run);
        if (run.FoundBeforeItems<ProductPublicationDraft>() is { } unbuildable) return unbuildable;
        var drafts = new List<PazaramaProductDraft>(variants.Count);
        var draftVariants = new List<PublicationVariantDraft>(variants.Count);
        foreach (var variant in variants)
        {
            var barcode = variant.Barcode!.Trim();
            var offer = offers[variant.Id];
            // Before the price: without the rate a price kept without VAT is unknown, not wrong.
            if (offer.VatRate is null && run.StopsVariant(Fail(OfferModelVat.RequiredCode, OfferModelVat.RequiredMessage(variant.Sku)), variant.Sku) is { } unrated) return unrated;
            var salePrice = PazaramaPriceInventoryRules.Price(PriceInventoryComposer.OutboundSalePrice(offer));
            var listPrice = PazaramaPriceInventoryRules.Price(PriceInventoryComposer.OutboundListPrice(offer));
            if (!OfferModelVat.PriceUnknown(offer, offer.VatRate) && (!string.Equals(offer.Currency, "TRY", StringComparison.OrdinalIgnoreCase) || salePrice <= 0 || listPrice < salePrice))
                if (run.StopsVariant(Fail("CHANNEL_OFFER_INVALID", $"'{variant.Sku}' için TRY para birimi ve listPrice >= salePrice > 0 kuralı sağlanmalıdır."), variant.Sku) is { } refusal) return refusal;
            var vatRate = offer.VatRate ?? 0m;
            if (vatRate != decimal.Truncate(vatRate) || !VatRates.Contains((int)vatRate))
                if (run.StopsVariant(Fail("VAT_RATE_INVALID", $"'{variant.Sku}' için KDV oranı {vatRate.ToString("0.##", CultureInfo.InvariantCulture)}; Pazarama için 0, 1, 10 veya 20 olmalıdır."), variant.Sku) is { } refusal) return refusal;
            if (variant.Desi is not > 0)
                if (run.StopsVariant(Fail("DESI_REQUIRED", $"'{variant.Sku}' için Pazarama'nın zorunlu desi değeri girilmemiş."), variant.Sku) is { } refusal) return refusal;
            var desi = (int)Math.Ceiling(variant.Desi ?? 0);

            var relevantMedia = PublicationVariantMedia.For(state.Media, variant.Id, x => x.VariantId, x => x.Id, sizeChartAssetId, state.Colours, state.ChartRow);
            if (relevantMedia.Where(x => x.Classification == "PRODUCT_MEDIA_URL").Any(x => !ProductPublicationComposer.IsPublicHttpsUrl(x.RelativePath.Trim())))
                if (run.StopsVariant(Fail("PRODUCT_MEDIA_PUBLIC_URL_INVALID", $"'{variant.Sku}' için görsel adresleri geçerli herkese açık HTTPS adresi olmalıdır."), variant.Sku) is { } refusal) return refusal;
            var pictureUrls = relevantMedia
                .Select(item => (item.Id, Url: item.Classification == "PRODUCT_MEDIA_URL" ? item.RelativePath.Trim() : ProductPublicationComposer.BuildPublicProductMediaUrl(configuration["Marketplace:PublicBaseUrl"], item.Id)))
                .ToList();
            var imageUrls = ProductPublicationComposer.SelectPublicationImageUrls(pictureUrls.Select(item => item.Url), PublicationVariantMedia.SizeChartUrl(pictureUrls, sizeChartAssetId));
            if (imageUrls.Count == 0)
                if (run.StopsVariant(Fail("PRODUCT_MEDIA_PUBLIC_URL_REQUIRED", $"'{variant.Sku}' için en az bir herkese açık HTTPS ürün görseli gerekir."), variant.Sku) is { } refusal) return refusal;
            if (imageUrls.Any(url => url.Length > 500))
                if (run.StopsVariant(Fail("PRODUCT_MEDIA_URL_TOO_LONG", $"'{variant.Sku}' için görsel adresleri en fazla 500 karakter olabilir."), variant.Sku) is { } refusal) return refusal;

            if (await AddAttributesAsync(state, variant, cancellationToken) is { } unfilled && run.StopsVariant(unfilled, variant.Sku) is { } attributeRefusal) return attributeRefusal;

            var quantity = PazaramaPriceInventoryRules.Quantity(inventories[variant.Id].Available - offer.SafetyStock);
            drafts.Add(new(title, title, description, remoteBrandId.ToString(), remoteCategoryId.ToString(), groupCode, barcode, variant.Sku.Trim(), desi, quantity, (int)vatRate, listPrice, salePrice, imageUrls, state.Attributes));
            draftVariants.Add(new(variant.Id, variant.Sku.Trim(), barcode));
        }

        if (run.Found<ProductPublicationDraft>() is { } found) return found;
        var payloadJson = Payload(drafts);
        if (PazaramaProductPayloadRules.Validate(payloadJson, out var invalid) is null) return Fail("PRODUCT_PAYLOAD_INVALID", invalid ?? "Pazarama ürün açma içeriği geçersiz.");
        var payloadHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payloadJson)));
        return ServiceResult<ProductPublicationDraft>.Ok(new(state.Profile.Id, state.CategoryMapping.ExternalId, state.BrandMapping.ExternalId, payloadHash, payloadJson, draftVariants));
    }

    // The variant's attributes in order (assigned, options, defaults); the first refusal, or null when all are there. A check notes every
    // field's own refusal and goes on (PublicationDryRun): the field counts as filled then, so it is not called missing as well.
    private async Task<ServiceResult<ProductPublicationDraft>?> AddAttributesAsync(PazaramaDraftState state, CatalogVariant variant, CancellationToken cancellationToken)
    {
        if (await AddAssignedAttributesAsync(state, variant, cancellationToken) is { Stops: true } assigned) return assigned.Answer;
        if (await AddOptionAttributesAsync(state, variant, cancellationToken) is { Stops: true } options) return options.Answer;
        return AddFilledAttributes(state, variant) is { Stops: true } filled ? filled.Answer : null;
    }

    // The card's (or the variant's own) attribute values, each by its mapped Pazarama value id.
    private async Task<StageOutcome<ServiceResult<ProductPublicationDraft>>> AddAssignedAttributesAsync(PazaramaDraftState state, CatalogVariant variant, CancellationToken cancellationToken)
    {
        var run = state.Run;
        var (tenantId, connectionId, categoryMapping, mappingsByLocalId, remoteById, localValues) = (state.TenantId, state.ConnectionId, state.CategoryMapping, state.MappingsByLocalId, state.RemoteById, state.LocalValues);
        var attributes = state.Attributes = new List<PazaramaAttributeDraft>();
        var emittedIds = state.EmittedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in VariantAttributeAssignments.ForVariant(state.Assignments, variant.Id))
        {
            if (!mappingsByLocalId.TryGetValue(group.Key, out var mappings) || mappings.Count == 0)
            {
                if (run.StopsVariant(Fail("ATTRIBUTE_MAPPING_REQUIRED", "Üründe kullanılan özellik için doğrulanmış Pazarama eşlemesi bulunamadı."), variant.Sku) is { } refusal) return Stop(refusal);
                continue;
            }
            // A panel attribute mapped to several fields of the category fills each through that field's own value mapping.
            var values = group.ToList();
            foreach (var mapping in mappings)
            {
                var remote = remoteById[mapping.ExternalId];
                if (values.Count > 1)
                {
                    if (run.StopsVariant(Fail("ATTRIBUTE_MULTIVALUE_UNSUPPORTED", $"Pazarama '{remote.Name}' özelliği için tek değer kabul eder.").On(remote), variant.Sku) is { } refusal) return Stop(refusal);
                    emittedIds.Add(mapping.ExternalId);
                    continue;
                }
                if (values[0].ValueId is not Guid valueId)
                {
                    if (run.StopsVariant(Fail("ATTRIBUTE_VALUE_MAPPING_REQUIRED", $"Pazarama '{remote.Name}' serbest değer kabul etmiyor; listeden bir değer seçilmeli ve doğrulanmış değer eşlemesi olmalı.")
                        .On(remote), variant.Sku) is { } refusal) return Stop(refusal);
                    emittedIds.Add(mapping.ExternalId);
                    continue;
                }
                var localValue = localValues.FirstOrDefault(value => value.AttributeId == values[0].AttributeId && value.Id == valueId);
                if (localValue is null)
                {
                    if (run.StopsVariant(Fail("ATTRIBUTE_VALUE_INVALID", $"'{remote.Name}' için seçilen yerel değer bulunamadı.").On(remote), variant.Sku) is { } refusal) return Stop(refusal);
                    emittedIds.Add(mapping.ExternalId);
                    continue;
                }
                var mapped = await ResolveMappedValueIdAsync(tenantId, connectionId, categoryMapping.ExternalId, remote, valueId, localValue.Value, cancellationToken);
                if (!mapped.Succeeded)
                {
                    if (run.StopsVariant(AttributeFieldConflict.ForField<string, ProductPublicationDraft>(mapped, remote.Name, mappings.Count > 1).On(remote), variant.Sku) is { } refusal) return Stop(refusal);
                    emittedIds.Add(mapping.ExternalId);
                    continue;
                }
                if (!emittedIds.Add(mapping.ExternalId))
                {
                    if (run.StopsVariant(Fail("ATTRIBUTE_MAPPING_AMBIGUOUS", $"'{remote.Name}' özelliğine birden fazla değer eşlenmiş.", status: 409).On(remote), variant.Sku) is { } refusal) return Stop(refusal);
                    continue;
                }
                attributes.Add(new(mapping.ExternalId, mapped.Value!));
            }
        }
        return StageOutcome.Continue();
    }

    // The variant's options (Renk, Beden), each by its mapped value id; an option replaces an assigned value of the field.
    private async Task<StageOutcome<ServiceResult<ProductPublicationDraft>>> AddOptionAttributesAsync(PazaramaDraftState state, CatalogVariant variant, CancellationToken cancellationToken)
    {
        var run = state.Run;
        var (tenantId, connectionId, categoryMapping, mappingsByLocalId) = (state.TenantId, state.ConnectionId, state.CategoryMapping, state.MappingsByLocalId);
        var (remoteById, localAttributes, localValues, attributes, emittedIds) = (state.RemoteById, state.LocalAttributes, state.LocalValues, state.Attributes, state.EmittedIds);
        foreach (var option in state.OptionRows.Where(x => x.VariantId == variant.Id).OrderBy(x => x.Label, StringComparer.OrdinalIgnoreCase))
        {
            var localAttribute = localAttributes.FirstOrDefault(x => Normalize(option.Label) == Normalize(x.Name));
            if (localAttribute is null || !mappingsByLocalId.TryGetValue(localAttribute.Id, out var optionMappings))
            {
                if (run.StopsVariant(Fail("OPTION_MAPPING_REQUIRED", $"'{option.Label}' varyant seçeneği için Pazarama özellik eşlemesi gerekir.").On(null, option.Label), variant.Sku) is { } refusal) return Stop(refusal);
                emittedIds.UnionWith(state.RemoteAttributes.Where(x => Normalize(x.Name) == Normalize(option.Label)).Select(x => x.ExternalId));
                continue;
            }
            var several = optionMappings.Count > 1;
            foreach (var optionMapping in optionMappings)
            {
                if (!remoteById.TryGetValue(optionMapping.ExternalId, out var optionRemote))
                {
                    if (run.StopsVariant(Fail("OPTION_MAPPING_REQUIRED", $"'{option.Label}' eşlemesi Pazarama kategorisinin güncel özellikleri arasında bulunamadı; eşlemeyi yenileyin.")
                        .On(optionMapping.ExternalId, option.Label), variant.Sku) is { } refusal) return Stop(refusal);
                    continue;
                }
                var localValue = localValues.FirstOrDefault(x => x.AttributeId == localAttribute.Id && Normalize(x.Value) == Normalize(option.ValueLabel));
                if (localValue is null)
                {
                    if (run.StopsVariant(Fail("OPTION_VALUE_MAPPING_REQUIRED", PublicationValueRefusal.OptionOutsideList(option.Label, option.ValueLabel, several ? optionRemote.Name : null))
                        .On(optionRemote, value: option.ValueLabel), variant.Sku) is { } refusal) return Stop(refusal);
                    emittedIds.Add(optionMapping.ExternalId);
                    continue;
                }
                var mapped = await ResolveMappedValueIdAsync(tenantId, connectionId, categoryMapping.ExternalId, optionRemote, localValue.Id, localValue.Value, cancellationToken);
                if (!mapped.Succeeded)
                {
                    if (run.StopsVariant(AttributeFieldConflict.ForField<string, ProductPublicationDraft>(mapped, optionRemote.Name, several).On(optionRemote), variant.Sku) is { } refusal) return Stop(refusal);
                    emittedIds.Add(optionMapping.ExternalId);
                    continue;
                }
                // The variant option is the field's truth: an attribute assignment of the same field (Beden held on each
                // variant as well, live 27 Oct 2026) is replaced by it instead of stopping the publication.
                if (!emittedIds.Add(optionMapping.ExternalId)) attributes.RemoveAll(attribute => string.Equals(attribute.AttributeId, optionMapping.ExternalId, StringComparison.OrdinalIgnoreCase));
                attributes.Add(new(optionMapping.ExternalId, mapped.Value!));
            }
        }
        return StageOutcome.Continue();
    }

    // The connection defaults fill what the product left empty; then every required attribute must be there.
    private static StageOutcome<ServiceResult<ProductPublicationDraft>> AddFilledAttributes(PazaramaDraftState state, CatalogVariant variant)
    {
        var (attributes, emittedIds) = (state.Attributes, state.EmittedIds);
        foreach (var (attributeId, defaultAttribute) in state.AttributeDefaults.OrderBy(entry => entry.Key, StringComparer.Ordinal))
            if (emittedIds.Add(attributeId)) attributes.Add(defaultAttribute);

        var missingRequired = state.RemoteAttributes.Where(x => x.IsRequired == true && !emittedIds.Contains(x.ExternalId)).ToList();
        if (missingRequired.Count > 0) return Stop(Fail("REQUIRED_ATTRIBUTE_MISSING",
            $"'{variant.Sku}' için Pazarama'nın zorunlu özellikleri eksik: {string.Join(", ", missingRequired.Select(x => x.Name))}. Ürünün kategori özelliklerinde bu alanlara değer seçin ve değer eşlemelerini doğrulayın.").On(missingRequired));
        return StageOutcome.Continue();
    }

    // The Pazarama body: {"products":[...]}; prices carry two decimals and the currency is TRY.
    internal static string Payload(IReadOnlyList<PazaramaProductDraft> products)
    {
        var items = new JsonArray();
        foreach (var product in products)
        {
            items.Add(new JsonObject
            {
                ["name"] = product.Name,
                ["displayName"] = product.DisplayName,
                ["description"] = product.Description,
                ["brandId"] = product.BrandId,
                ["desi"] = product.Desi,
                ["code"] = product.Code,
                ["groupCode"] = product.GroupCode,
                ["stockCount"] = product.StockCount,
                ["stockCode"] = product.StockCode,
                ["vatRate"] = product.VatRate,
                ["listPrice"] = product.ListPrice,
                ["salePrice"] = product.SalePrice,
                ["currencyType"] = "TRY",
                ["categoryId"] = product.CategoryId,
                ["images"] = new JsonArray(product.Images.Select(url => (JsonNode)new JsonObject { ["imageurl"] = url }).ToArray()),
                ["attributes"] = new JsonArray(product.Attributes.Select(attribute => (JsonNode)new JsonObject { ["attributeId"] = attribute.AttributeId, ["attributeValueId"] = attribute.ValueId }).ToArray()),
                ["deliveries"] = new JsonArray()
            });
        }
        return new JsonObject { ["products"] = items }.ToJsonString();
    }

    // groupCode is documented as at most 10 characters: a short model code is used as it is, a longer
    // one becomes a stable 10-character code of the model code.
    // The groupCode of the Pazarama product the card is linked to: its one "group:<code>" product link (PazaramaProducts
    // keys a grouped listing so); null when there is none or more than one.
    internal static string? ExistingGroupCode(IEnumerable<string?> productLinkExternalIds)
    {
        var groups = productLinkExternalIds
            .Where(id => id is not null && id.StartsWith("group:", StringComparison.Ordinal))
            .Select(id => id![6..].Trim())
            .Where(code => code.Length is > 0 and <= MaxGroupCodeLength)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return groups.Count == 1 ? groups[0] : null;
    }

    internal static string GroupCode(string modelCode)
    {
        var code = modelCode.Trim();
        if (code.Length <= MaxGroupCodeLength) return code;
        return "RV" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(code)))[..8];
    }

    // One Pazarama value id for a panel value: the only mapped value, or the one whose name equals the
    // panel value when several are mapped. Null when the choice is ambiguous.
    internal static string? SelectValueId(string localValue, IReadOnlyList<(string ExternalId, string Name)> candidates)
    {
        var usable = candidates.Where(candidate => Guid.TryParse(candidate.ExternalId, out _)).ToList();
        var exact = usable.Where(candidate => Normalize(candidate.Name) == Normalize(localValue)).ToList();
        return exact.Count == 1 ? exact[0].ExternalId : exact.Count == 0 && usable.Count == 1 ? usable[0].ExternalId : null;
    }

    private async Task<ServiceResult<string>> ResolveMappedValueIdAsync(Guid tenantId, Guid connectionId, string categoryId, ReferenceItem remote, Guid localValueId, string localValue, CancellationToken cancellationToken)
    {
        ServiceResult<string> Refused(string message, string code = PublicationValueRefusal.Code) => ServiceResult<string>.Fail(code, message, 422).On(remote, localValueId, localValue);
        var scope = $"{categoryId}/{remote.ExternalId}";
        var snapshotId = await db.ReferenceSnapshots.AsNoTracking()
            .Where(snapshot => snapshot.TenantId == tenantId && snapshot.ConnectionId == connectionId && snapshot.ResourceType == "ATTRIBUTE_VALUES" && snapshot.ScopeExternalId == scope && snapshot.IsCurrent)
            .OrderByDescending(snapshot => snapshot.FetchedAt)
            .Select(snapshot => (Guid?)snapshot.Id)
            .FirstOrDefaultAsync(shared, cancellationToken);
        if (snapshotId is null)
            return Refused(PublicationValueRefusal.Unmapped("Pazarama", remote.Name, localValue));
        var externalIds = await db.AttributeValueMappings.AsNoTracking()
            .Where(mapping => mapping.TenantId == tenantId && mapping.ConnectionId == connectionId && mapping.LocalId == localValueId && mapping.ScopeExternalId == scope && mapping.SnapshotId == snapshotId && mapping.Status == "VERIFIED")
            .Select(mapping => mapping.ExternalId)
            .ToListAsync(shared, cancellationToken);
        if (externalIds.Count == 0)
            return Refused(PublicationValueRefusal.Unmapped("Pazarama", remote.Name, localValue));
        var remoteValues = await db.ReferenceEntriesOf(tenantId)
            .Where(item => item.TenantId == tenantId && item.SnapshotId == snapshotId && item.ResourceType == "ATTRIBUTE_VALUES" && item.IsActive && externalIds.Contains(item.ExternalId))
            .Select(item => new { item.ExternalId, item.Name })
            .ToListAsync(shared, cancellationToken);
        if (remoteValues.Count == 0)
            return Refused(PublicationValueRefusal.Stale("Pazarama", remote.Name, localValue));
        return SelectValueId(localValue, remoteValues.Select(item => (item.ExternalId, item.Name)).ToList()) is { } selected
            ? ServiceResult<string>.Ok(selected)
            : Refused(PublicationValueRefusal.Ambiguous("Pazarama", remote.Name, localValue), "ATTRIBUTE_VALUE_MAPPING_AMBIGUOUS");
    }

    // Connection defaults this category can use, keyed by attribute id; a default counts only while its
    // value is active in the category's current value snapshot (Pazarama takes no free text).
    private async Task<Dictionary<string, PazaramaAttributeDraft>> ResolveAttributeDefaultsAsync(Guid tenantId, Guid connectionId, string categoryExternalId, IReadOnlyList<ReferenceItem> remoteAttributes, CancellationToken cancellationToken)
    {
        var resolved = new Dictionary<string, PazaramaAttributeDraft>(StringComparer.OrdinalIgnoreCase);
        var defaults = await db.ConnectionAttributeDefaults.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId).ToListAsync(shared, cancellationToken);
        foreach (var attributeDefault in defaults)
        {
            if (remoteAttributes.All(x => !string.Equals(x.ExternalId, attributeDefault.ExternalAttributeId, StringComparison.OrdinalIgnoreCase)) || string.IsNullOrWhiteSpace(attributeDefault.ExternalValueId)) continue;
            if (!Guid.TryParse(attributeDefault.ExternalAttributeId, out _) || !Guid.TryParse(attributeDefault.ExternalValueId, out _)) continue;
            var scope = $"{categoryExternalId}/{attributeDefault.ExternalAttributeId}";
            var offered = await db.ReferenceListEntriesOf(tenantId).AnyAsync(item => item.ConnectionId == connectionId && item.ResourceType == "ATTRIBUTE_VALUES" && item.SnapshotScopeExternalId == scope && item.SnapshotIsCurrent
                && item.ExternalId == attributeDefault.ExternalValueId && item.IsActive, shared, cancellationToken);
            if (offered) resolved[attributeDefault.ExternalAttributeId] = new(attributeDefault.ExternalAttributeId, attributeDefault.ExternalValueId);
        }
        return resolved;
    }

    private static string Normalize(string value) => value.Trim().ToUpperInvariant();
    private static ServiceResult<ProductPublicationDraft> NotFound() => ServiceResult<ProductPublicationDraft>.Fail("RESOURCE_NOT_FOUND", "Kayıt bulunamadı.", 404);
    private static ServiceResult<ProductPublicationDraft> Fail(string code, string message, string? field = null, int status = 422) =>
        ServiceResult<ProductPublicationDraft>
            .Fail(code, message, status, field is null ? null : new Dictionary<string, string[]> { [field] = [message] });
}
