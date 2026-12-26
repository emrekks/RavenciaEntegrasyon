using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Files;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

internal sealed class HepsiburadaProductPublicationComposer(AppDbContext db, IConfiguration configuration, PublicationSharedReads? shared = null)
{
    // The marketplace copies and the originals in the folder the public address serves them from (ProductMediaRenditions
    // shares its render gate and per-picture locks across instances); each picture is checked once per build.
    private readonly ProductMediaRenditions _copies = new(PrivateFileStorage.RootFrom(configuration), db.GetService<ILoggerFactory>().CreateLogger<ProductMediaRenditions>());
    private readonly PrivateFileStorage _storage = new(PrivateFileStorage.RootFrom(configuration));
    private readonly Dictionary<Guid, RenditionOutcome> _copyReady = [];

    internal static readonly HashSet<string> ReservedAttributeKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "merchantSku", "VaryantGroupID", "Barcode", "UrunAdi", "UrunAciklamasi", "Marka",
        "GarantiSuresi", "kg", "tax_vat_rate", "price", "stock", "Video1", "Image1", "Image2", "Image3", "Image4", "Image5"
    };

    public async Task<ServiceResult<ProductPublicationDraft>> BuildAsync(Guid tenantId, Guid productId, Guid connectionId, CancellationToken cancellationToken, bool onlyUnsentVariants = false, PublicationDryRun? run = null,
        RequiredAttributeGaps? gaps = null, bool vatRequired = true)
    {
        var product = await EffectiveCatalog.Products(db).SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == productId, shared, cancellationToken);
        if (product is null) return NotFound();
        if (product.Status == ProductStatus.Archived) return Fail("PRODUCT_ARCHIVED", "Arşivlenmiş ürün yayınlanamaz.");
        if (product.Status == ProductStatus.Draft) return Fail(ProductDraftPolicy.SendBlockedCode, ProductDraftPolicy.SendBlockedMessage);

        var connection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == connectionId && x.PlatformCode == PlatformCodes.Hepsiburada, shared, cancellationToken);
        if (connection is null) return NotFound();
        var profile = run.ProfileOf(await db.ChannelListingProfiles.AsNoTracking()
            .SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ProductId == productId && x.ConnectionId == connectionId, cancellationToken), tenantId, productId, connectionId);
        if (profile is null) return Fail("LISTING_PROFILE_REQUIRED", ImportedListingProfiles.MissingPublicationMessage("Hepsiburada"));
        if (!profile.Enabled) return Fail("LISTING_PROFILE_DISABLED", "Bu mağazadaki yayın kaydı devre dışı; yayın işi oluşturulamaz.");

        // The stages below run in this order; each goes on to the next or stops the build with its refusal.
        var state = new HepsiburadaDraftState(tenantId, productId, connectionId, product, connection, profile, onlyUnsentVariants, run, vatRequired) { Gaps = gaps };
        if (await CheckMappingsAsync(state, cancellationToken) is { Stops: true } mappings) return mappings.Answer;
        if (await SelectVariantsAsync(state, cancellationToken) is { Stops: true } selection) return selection.Answer;
        if (await LoadSalesDataAsync(state, cancellationToken) is { Stops: true } salesData) return salesData.Answer;
        if (await LoadPicturesAndTextsAsync(state, cancellationToken) is { Stops: true } texts) return texts.Answer;
        return await ComposeItemsAsync(state, cancellationToken);
    }

    // Where a stage leaves the build (StageOutcome): StageOutcome.Continue() goes on to the next stage, Stop(refusal) ends it
    // with that refusal. Only a refusal stops a stage: a succeeded result here would end the build silently with no draft, so it throws.
    private static StageStop<ServiceResult<ProductPublicationDraft>> Stop(ServiceResult<ProductPublicationDraft> refusal) => StageOutcome.Stop(refusal.Succeeded
        ? throw new InvalidOperationException("A publication stage stops only with a refusal; it was given a succeeded result. Return StageOutcome.Continue() to go on.")
        : refusal);


    // What the stages share. Each stage reads what the stages before it set; ImportAttributes and EmittedKeys are the
    // item being built, started again for each variant.
    private sealed class HepsiburadaDraftState(Guid tenantId, Guid productId, Guid connectionId, CatalogCard product, PlatformConnection connection, ChannelListingProfile profile,
        bool onlyUnsentVariants, PublicationDryRun? run, bool vatRequired = true)
    {
        public Guid TenantId { get; } = tenantId;
        public Guid ProductId { get; } = productId;
        public Guid ConnectionId { get; } = connectionId;
        public CatalogCard Product { get; } = product;
        public PlatformConnection Connection { get; } = connection;
        public ChannelListingProfile Profile { get; } = profile;
        public bool OnlyUnsentVariants { get; } = onlyUnsentVariants;
        public PublicationDryRun? Run { get; } = run;
        // False: an update that sends the dispatch time alone; the package built here, KDV included, does not go.
        public bool VatRequired { get; } = vatRequired;
        // An update's: noted and built on (RequiredAttributeGaps); null refuses on the first.
        public RequiredAttributeGaps? Gaps { get; init; }
        public CategoryMapping CategoryMapping { get; set; } = null!;
        public int RemoteCategoryId { get; set; }
        public List<ReferenceItem> RemoteAttributes { get; set; } = [];
        public Dictionary<string, ReferenceItem> RemoteById { get; set; } = [];
        public Dictionary<Guid, IReadOnlyList<AttributeMapping>> MappingsByLocalId { get; set; } = [];
        public Dictionary<string, string> AttributeDefaults { get; set; } = [];
        public IReadOnlyList<ProductFieldSources.FieldDefault> FieldDefaults { get; set; } = [];
        public string BrandName { get; set; } = "";
        public List<ProductAttributeAssignment> Assignments { get; set; } = [];
        public List<CatalogVariant> CardVariants { get; set; } = [];
        public List<string?> ModelCodes { get; set; } = [];
        public List<CatalogVariant> Variants { get; set; } = [];
        public string?[] SellerSkus { get; set; } = [];
        public List<VariantOptionRow> OptionRows { get; set; } = [];
        public List<AttributeDefinition> LocalAttributes { get; set; } = [];
        public List<AttributeValue> LocalValues { get; set; } = [];
        public Dictionary<Guid, ChannelOffer> Offers { get; set; } = [];
        public Dictionary<Guid, InventoryItem> Inventories { get; set; } = [];
        public CardPictures Pictures { get; set; } = null!;
        public string Title { get; set; } = "";
        public string Description { get; set; } = "";
        public Dictionary<string, object?> ImportAttributes { get; set; } = [];
        public HashSet<string> EmittedKeys { get; set; } = [];
    }

    // The category mapping of the current snapshot, its attribute snapshot and mappings (each to a usable import key), the
    // required attributes mapped or filled by a default, and the connection's defaults.
    private async Task<StageOutcome<ServiceResult<ProductPublicationDraft>>> CheckMappingsAsync(HepsiburadaDraftState state, CancellationToken cancellationToken)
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
        if (categoryMapping is null)
        {
            var unmapped = await CategoryMappingRequirement.MessageAsync(db, tenantId, connectionId, product.CategoryId, "Hepsiburada", cancellationToken, shared);
            return run.Stops(Fail(CategoryMappingRequirement.Code, unmapped, "categoryId")) is { } refusal ? Stop(refusal) : StageOutcome.Continue();
        }
        if (!string.IsNullOrWhiteSpace(profile.ExternalCategoryId) && profile.ExternalCategoryId != categoryMapping.ExternalId)
            if (run.Stops(Fail("LISTING_MAPPING_CONFLICT", await ListingMappingConflict.CategoryAsync(db, categoryMapping, profile.ExternalCategoryId, "Hepsiburada", cancellationToken), status: 409)) is { } refusal) return Stop(refusal);
        if (!int.TryParse(categoryMapping.ExternalId, NumberStyles.None, CultureInfo.InvariantCulture, out var remoteCategoryId) || remoteCategoryId <= 0)
            if (run.Stops(Fail("CATEGORY_MAPPING_INVALID", "Hepsiburada kategori kimliği pozitif bir tam sayı olmalıdır.", "categoryId")) is { } refusal) return Stop(refusal);

        var categorySnapshot = await db.ReferenceSnapshots.AsNoTracking()
            .SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == "CATEGORY_ATTRIBUTES"
                && x.ScopeExternalId == categoryMapping.ExternalId && x.IsCurrent, shared, cancellationToken);
        if (categorySnapshot is null)
            return run.Stops(Fail("ATTRIBUTE_SNAPSHOT_REQUIRED",
                "Seçilen Hepsiburada kategorisinin güncel özellik listesi gerekir; Eşleştirmeler › Kategori Eşleme'de kategorinin özelliklerini Pazaryerinden Güncelle ile okuyun.")) is { } unread ? Stop(unread) : StageOutcome.Continue();
        var remoteAttributes = await db.ReferenceEntriesOf(tenantId).Where(x => x.TenantId == tenantId && x.SnapshotId == categorySnapshot.Id && x.ResourceType == "CATEGORY_ATTRIBUTES" && x.IsActive).ToListAsync(shared, cancellationToken);
        var attributeMappings = await db.AttributeMappings.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ScopeExternalId == categoryMapping.ExternalId
                && x.SnapshotId == categorySnapshot.Id && x.Status == "VERIFIED")
            .OrderBy(x => x.ExternalId).ThenBy(x => x.Id).ToListAsync(shared, cancellationToken);
        if (AttributeFieldConflict.Find(attributeMappings) is { } conflict)
            return run.Stops(await AttributeFieldConflict.RefusalAsync<ProductPublicationDraft>(db, tenantId, connectionId, "Hepsiburada", categoryMapping.ExternalId, conflict, remoteAttributes, cancellationToken)) is { } twice
                ? Stop(twice) : StageOutcome.Continue();
        var remoteById = remoteAttributes.ToDictionary(x => x.ExternalId, StringComparer.Ordinal);
        var mappingsByLocalId = AttributeFieldConflict.ByLocalId(attributeMappings);
        var staleNames = await AttributeFieldConflict.StaleNamesAsync(db, tenantId, attributeMappings, remoteById.ContainsKey, cancellationToken);
        foreach (var mapping in attributeMappings)
        {
            if (!remoteById.ContainsKey(mapping.ExternalId))
                if (run.Stops(Fail("ATTRIBUTE_MAPPING_STALE", AttributeFieldConflict.StaleMessage("Hepsiburada", staleNames[mapping.LocalId]), status: 409).On(mapping.ExternalId, staleNames[mapping.LocalId])) is { } refusal) return Stop(refusal);
            var propertyName = AttributeImportKey(mapping.ExternalId);
            if (propertyName is null || ReservedAttributeKeys.Contains(propertyName))
                if (run.Stops(Fail("ATTRIBUTE_IMPORT_KEY_INVALID", "Hepsiburada kategori özelliğinin aktarım alanı anahtarı geçersiz veya standart alanla çakışıyor.")
                    .On(mapping.ExternalId, remoteById.GetValueOrDefault(mapping.ExternalId)?.Name)) is { } refusal) return Stop(refusal);
        }
        var missingRequiredExternalIds = RequiredAttributeMappingPolicy.FindMissingExternalIds(
            categorySnapshot.Id,
            remoteAttributes.Where(x => x.IsRequired == true).Select(x => new RequiredAttributeMappingReference(categorySnapshot.Id, x.ExternalId)),
            attributeMappings.Select(x => new RequiredAttributeMappingReference(x.SnapshotId, x.ExternalId)));
        // Connection defaults (e.g. Menşei = Türkiye) fill the attributes a product leaves empty, so a
        // required attribute with a usable default needs no panel attribute mapping.
        var attributeDefaults = await ResolveAttributeDefaultsAsync(tenantId, connectionId, categoryMapping.ExternalId, remoteAttributes, cancellationToken);
        var fieldDefaults = await ProductFieldSources.LoadAsync(db, tenantId, connectionId, remoteAttributes, cancellationToken, shared);
        foreach (var required in remoteAttributes.Where(x => missingRequiredExternalIds.Contains(x.ExternalId) && !attributeDefaults.ContainsKey(x.ExternalId) && fieldDefaults.All(field => field.ExternalAttributeId != x.ExternalId)))
            if (state.Gaps is { } gaps) gaps.Unmapped(required.Name);
            else if (run.Stops(Fail("REQUIRED_ATTRIBUTE_MAPPING_REQUIRED", $"Zorunlu Hepsiburada özelliği '{required.Name}' eşlenmemiş.").On(required)) is { } refusal) return Stop(refusal);
        (state.CategoryMapping, state.RemoteCategoryId, state.RemoteAttributes, state.RemoteById) = (categoryMapping, remoteCategoryId, remoteAttributes, remoteById);
        (state.MappingsByLocalId, state.AttributeDefaults, state.FieldDefaults) = (mappingsByLocalId, attributeDefaults, fieldDefaults);
        return StageOutcome.Continue();
    }

    // The brand, the mapped attribute values, and the variants this send carries (an adding send only the ones not there
    // yet) with usable, unique barcodes and merchantSku values.
    private async Task<StageOutcome<ServiceResult<ProductPublicationDraft>>> SelectVariantsAsync(HepsiburadaDraftState state, CancellationToken cancellationToken)
    {
        var (tenantId, productId, connectionId, product, mappingsByLocalId, run) = (state.TenantId, state.ProductId, state.ConnectionId, state.Product, state.MappingsByLocalId, state.Run);
        var brand = product.BrandId is Guid brandId
            ? await db.Brands.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == brandId && x.IsActive, shared, cancellationToken)
            : null;
        if (brand is null || string.IsNullOrWhiteSpace(brand.Name))
            if (run.Stops(Fail("BRAND_REQUIRED", "Hepsiburada ürün aktarımı için etkin bir yerel marka seçilmelidir.", "brandId")) is { } refusal) return Stop(refusal);
        var brandName = brand?.Name?.Trim() ?? "";

        // A panel attribute the marketplace category has no field for (Cep on Hepsiburada Bluz) is not sent: only mapped
        // attributes travel. Required marketplace fields are still checked above and per variant.
        var assignments = (await db.ProductAttributeAssignments.AsNoTracking().Where(x => x.TenantId == tenantId && x.ProductId == productId).OrderBy(x => x.SortOrder).ThenBy(x => x.Id).ToListAsync(shared, cancellationToken))
            .Where(x => mappingsByLocalId.ContainsKey(x.AttributeId)).ToList();
        var cardVariants = await EffectiveCatalog.Variants(db).Where(x => x.TenantId == tenantId && x.ProductId == productId && x.Status != ProductStatus.Archived).OrderBy(x => x.Id).ToListAsync(shared, cancellationToken);
        if (cardVariants.Count == 0) return Stop(Fail("PRODUCT_VARIANT_REQUIRED", "Yayın için en az bir etkin varyant gerekir."));
        // VaryantGroupID is the whole card's model code, so the variants a matched card adds join its Hepsiburada group.
        // KATALOG-14 phase D5b: the model's code (EffectiveCatalog.CardModelCodesAsync).
        var modelCodes = await EffectiveCatalog.CardModelCodesAsync(db, tenantId, productId, cardVariants.Select(x => x.ModelCode), cancellationToken, shared: shared);
        if (modelCodes.Count != 1 || string.IsNullOrWhiteSpace(modelCodes[0]))
            if (run.Stops(Fail("MODEL_CODE_REQUIRED", "Varyant grubu tek bir ortak VaryantGroupID kullanmalıdır.")) is { } refusal) return Stop(refusal);
        var variants = cardVariants;
        if (state.OnlyUnsentVariants)
        {
            var present = await PublicationUnsentVariants.PresentAsync(db, tenantId, connectionId, [.. cardVariants.Select(x => x.Id)], cancellationToken);
            if (PublicationUnsentVariants.Unsent(cardVariants, x => x.Id, present) is not { } unsent) return Stop(Fail("PRODUCT_ALREADY_LIVE", PublicationUnsentVariants.AllPresentMessage("Hepsiburada"), status: 409));
            variants = [.. unsent];
        }
        if (variants.Count > 1000)
            if (run.Stops(Fail("PRODUCT_BATCH_LIMIT_EXCEEDED", "Tek Hepsiburada yayın isteğinde en fazla 1000 varyant gönderilebilir.")) is { } refusal) return Stop(refusal);
        (state.BrandName, state.CardVariants) = (brandName, cardVariants);
        // Hepsiburada keeps the seller's own barcode ("RYP004-01") as well as an EAN-13.
        if (variants.Any(x => !IsValidBarcode(x.Barcode))) return Stop(Fail("BARCODE_INVALID", "Hepsiburada ürün aktarımında tüm varyantların barkodu olmalı: en fazla 40 karakter; yalnız harf, rakam, nokta, tire, alt çizgi."));
        if (variants.Select(x => x.Barcode!.Trim()).Distinct(StringComparer.Ordinal).Count() != variants.Count)
            if (run.Stops(Fail("BARCODE_DUPLICATE", "Hepsiburada ürün aktarımındaki barkodlar benzersiz olmalıdır.")) is { } refusal) return Stop(refusal);
        if (await ProductPublicationComposer.ConnectionDuplicateAsync(db, tenantId, connectionId, variants.Select(x => x.Id).ToArray(), variants.Select(x => x.Barcode!.Trim()).ToArray(), [], cancellationToken) is { } takenBarcode)
            if (run.Stops(Fail("BARCODE_DUPLICATE", ProductPublicationComposer.ConnectionDuplicateMessage(takenBarcode), status: 409)) is { } taken) return Stop(taken);
        var sellerSkus = variants.Select(x => NormalizeMerchantSku(x.Sku)).ToArray();
        if (sellerSkus.Any(x => x is null))
            if (run.Stops(Fail("MERCHANT_SKU_INVALID", "Hepsiburada'ya giden stok kodu boş olamaz ve en çok 100 karakter olabilir.")) is { } refusal) return Stop(refusal);
        if (sellerSkus.Distinct(StringComparer.Ordinal).Count() != sellerSkus.Length)
            if (run.Stops(Fail("MERCHANT_SKU_DUPLICATE", "Stok kodları Hepsiburada'ya büyük harfle ve boşluk yerine tireyle gider; bu üründe iki varyantın kodu aynı kalıyor, birini değiştirin.")) is { } refusal) return Stop(refusal);
        (state.BrandName, state.Assignments, state.CardVariants, state.ModelCodes, state.Variants, state.SellerSkus) = (brandName, assignments, cardVariants, modelCodes, variants, sellerSkus);
        return StageOutcome.Continue();
    }

    // The variants' options, the mapped panel attributes and values, and every variant's Hepsiburada price and MAIN stock.
    private async Task<StageOutcome<ServiceResult<ProductPublicationDraft>>> LoadSalesDataAsync(HepsiburadaDraftState state, CancellationToken cancellationToken)
    {
        var (tenantId, productId, connectionId, mappingsByLocalId, variants, run) = (state.TenantId, state.ProductId, state.ConnectionId, state.MappingsByLocalId, state.Variants, state.Run);
        var variantIds = variants.Select(x => x.Id).ToArray();
        var optionRows = await VariantOptionRows.OfCardAsync(db, tenantId, productId, cancellationToken, shared);
        var localAttributes = await db.AttributeDefinitions.AsNoTracking().Where(x => x.TenantId == tenantId && mappingsByLocalId.Keys.Contains(x.Id)).ToListAsync(shared, cancellationToken);
        var localValues = await db.AttributeValues.AsNoTracking().Where(x => x.TenantId == tenantId && mappingsByLocalId.Keys.Contains(x.AttributeId) && x.IsActive).ToListAsync(shared, cancellationToken);
        var offers = await db.ChannelOffers.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && variantIds.Contains(x.VariantId) && x.Status == "ACTIVE").ToDictionaryAsync(x => x.VariantId, cancellationToken);
        var inventories = await db.InventoryItems.AsNoTracking().Where(x => x.TenantId == tenantId && variantIds.Contains(x.VariantId) && x.LocationCode == "MAIN").ToDictionaryAsync(x => x.VariantId, cancellationToken);
        run.OffersOf(offers, variantIds);
        OfferModelVat.Apply(offers, state.Product.VatRate);
        if (offers.Count != variants.Count)
            if (run.Stops(Fail("CHANNEL_OFFER_REQUIRED", await SaleStatusScope.OfferRequiredMessageAsync(db, tenantId, connectionId, variantIds, PlatformCodes.Hepsiburada, "'da", cancellationToken))) is { } refusal) return Stop(refusal);
        if (inventories.Count != variants.Count)
            if (run.Stops(Fail("INVENTORY_REQUIRED", "Her varyant için MAIN stok kaydı gerekir.")) is { } refusal) return Stop(refusal);
        (state.OptionRows, state.LocalAttributes, state.LocalValues, state.Offers, state.Inventories) = (optionRows, localAttributes, localValues, offers, inventories);
        return StageOutcome.Continue();
    }

    // The card's pictures, and the title (the brand in front) and description sent.
    private async Task<StageOutcome<ServiceResult<ProductPublicationDraft>>> LoadPicturesAndTextsAsync(HepsiburadaDraftState state, CancellationToken cancellationToken)
    {
        var (tenantId, productId, product, profile, brandName) = (state.TenantId, state.ProductId, state.Product, state.Profile, state.BrandName);
        var pictures = await LoadCardPicturesAsync(tenantId, productId, product, state.CardVariants, cancellationToken);
        var title = TitleWithBrand((profile.TitleOverride ?? product.Title).Trim(), brandName);
        var description = (profile.DescriptionOverride ?? product.Description).Trim();
        if (title.Length is < 1 or > 200)
            if (state.Run.Stops(Fail("PRODUCT_TITLE_INVALID", "Hepsiburada ürün başlığı 1-200 karakter olmalıdır.")) is { } refusal) return Stop(refusal);
        if (description.Length is < 1 or > 30000)
            if (state.Run.Stops(Fail("PRODUCT_DESCRIPTION_INVALID", "Hepsiburada ürün açıklaması 1-30000 karakter olmalıdır.")) is { } refusal) return Stop(refusal);
        (state.Pictures, state.Title, state.Description) = (pictures, title, description);
        return StageOutcome.Continue();
    }

    // One item per variant, in order: its standard fields and pictures, its assigned attributes, its options, then the
    // defaults and the required check; the first refusal stops the build. Then the draft.
    private async Task<ServiceResult<ProductPublicationDraft>> ComposeItemsAsync(HepsiburadaDraftState state, CancellationToken cancellationToken)
    {
        var (variants, sellerSkus, run) = (state.Variants, state.SellerSkus, state.Run);
        if (run.FoundBeforeItems<ProductPublicationDraft>() is { } unbuildable) return unbuildable;
        var itemPayloads = new List<Dictionary<string, object?>>(variants.Count);
        var draftVariants = new List<PublicationVariantDraft>(variants.Count);
        for (var variantIndex = 0; variantIndex < variants.Count; variantIndex++)
        {
            var variant = variants[variantIndex];
            if (await StartItemAsync(state, variant, variantIndex, cancellationToken) is { Stops: true } start) return start.Answer;
            if (await AddAttributesAsync(state, variant, cancellationToken) is { } unfilled && run.StopsVariant(unfilled, variant.Sku) is { } attributeRefusal) return attributeRefusal;

            itemPayloads.Add(new Dictionary<string, object?>
            {
                ["categoryId"] = state.RemoteCategoryId,
                ["merchant"] = state.Connection.ExternalStoreId,
                ["attributes"] = state.ImportAttributes
            });
            draftVariants.Add(new(variant.Id, sellerSkus[variantIndex]!, variant.Barcode!.Trim()));
        }

        if (run.Found<ProductPublicationDraft>() is { } found) return found;
        var payloadJson = JsonSerializer.Serialize(itemPayloads);
        var payloadHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payloadJson)));
        return ServiceResult<ProductPublicationDraft>.Ok(new(state.Profile.Id, state.CategoryMapping.ExternalId, state.BrandName, payloadHash, payloadJson, draftVariants));
    }

    // The variant's attributes in order (assigned, options, defaults); the first refusal, or null when all are there. A check notes every
    // field's own refusal and goes on (PublicationDryRun): the field counts as filled then, so it is not called missing as well.
    private async Task<ServiceResult<ProductPublicationDraft>?> AddAttributesAsync(HepsiburadaDraftState state, CatalogVariant variant, CancellationToken cancellationToken)
    {
        if (await AddAssignedAttributesAsync(state, variant, cancellationToken) is { Stops: true } assigned) return assigned.Answer;
        if (await AddOptionAttributesAsync(state, variant, cancellationToken) is { Stops: true } options) return options.Answer;
        return AddFilledAttributes(state, variant) is { Stops: true } filled ? filled.Answer : null;
    }

    // A variant's price and VAT checks, its pictures, and the item's standard fields: identity, texts, price, stock,
    // warranty, desi and picture addresses.
    private async Task<StageOutcome<ServiceResult<ProductPublicationDraft>>> StartItemAsync(HepsiburadaDraftState state, CatalogVariant variant, int variantIndex, CancellationToken cancellationToken)
    {
        var (tenantId, product, profile, pictures, offers, inventories) = (state.TenantId, state.Product, state.Profile, state.Pictures, state.Offers, state.Inventories);
        var (sellerSkus, modelCodes, title, description, brandName) = (state.SellerSkus, state.ModelCodes, state.Title, state.Description, state.BrandName);
        var offer = offers[variant.Id];
        var inventory = inventories[variant.Id];
        if (!string.Equals(offer.Currency, "TRY", StringComparison.OrdinalIgnoreCase) || offer.SalePrice <= 0 || offer.ListPrice < offer.SalePrice)
            if (state.Run.StopsVariant(Fail("CHANNEL_OFFER_INVALID", $"'{variant.Sku}' için TRY para birimi ve listPrice >= salePrice > 0 kuralı sağlanmalıdır."), variant.Sku) is { } refusal) return Stop(refusal);
        // The outbound price carries VAT for an offer kept without it and is rounded to the two
        // decimals Hepsiburada accepts, so a four-decimal panel price no longer blocks the import.
        var salePrice = PriceInventoryComposer.OutboundSalePrice(offer);
        if (state.VatRequired && offer.VatRate is null && state.Gaps is { } gaps) gaps.VatMissing();
        else if (state.VatRequired && offer.VatRate is null && state.Run.StopsVariant(Fail(OfferModelVat.RequiredCode, OfferModelVat.RequiredMessage(variant.Sku)), variant.Sku) is { } unrated) return Stop(unrated);
        var vatRate = offer.VatRate ?? 0m;
        if (state.VatRequired && (vatRate < 0 || vatRate > 100 || decimal.Truncate(vatRate) != vatRate))
            if (state.Run.StopsVariant(Fail("VAT_RATE_INVALID", $"'{variant.Sku}' için KDV oranı 0-100 arasında tam sayı olmalıdır."), variant.Sku) is { } refusal) return Stop(refusal);

        var picked = await VariantPicturesAsync(tenantId, pictures, variant.Id, variant.Sku, cancellationToken, makeCopies: state.Run is null);
        if (picked.Refusal is { } pictureRefusal && state.Run.StopsVariant(Fail(pictureRefusal.Code, pictureRefusal.Message), variant.Sku) is { } unpictured) return Stop(unpictured);
        var imageUrls = picked.Urls ?? [];

        var importAttributes = state.ImportAttributes = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["merchantSku"] = sellerSkus[variantIndex],
            ["VaryantGroupID"] = modelCodes.FirstOrDefault(),
            ["Barcode"] = variant.Barcode!.Trim(),
            ["UrunAdi"] = title,
            ["UrunAciklamasi"] = description,
            ["Marka"] = brandName,
            ["tax_vat_rate"] = ((int)vatRate).ToString(CultureInfo.InvariantCulture),
            ["price"] = salePrice.ToString("0.00", CultureInfo.GetCultureInfo("tr-TR")),
            ["stock"] = checked((int)Math.Min(int.MaxValue, Math.Floor(Math.Max(0, inventory.Available - offer.SafetyStock)))).ToString(CultureInfo.InvariantCulture)
        };
        if (!string.IsNullOrWhiteSpace(profile.Warranty))
        {
            if (!int.TryParse(profile.Warranty.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var warrantyMonths) || warrantyMonths < 0)
                if (state.Run.Stops(Fail("WARRANTY_INVALID", "Garanti süresi ay cinsinden tam sayı olmalıdır.")) is { } refusal) return Stop(refusal);
            importAttributes["GarantiSuresi"] = warrantyMonths;
        }
        // The product's own warranty (editor "Garanti Süresi") when the connection gives none of its own; 0 (no
        // warranty) is sent as 0. An empty one is a missing required field, never sent as 0 (owner, 15 Nov 2026).
        else if (product.WarrantyMonths is int cardWarranty) importAttributes["GarantiSuresi"] = cardWarranty;
        else if (state.Run.Stops(Fail(ProductWarranty.RequiredCode, ProductWarranty.RequiredMessage)) is { } unwarranted) return Stop(unwarranted);
        if (variant.Desi is > 0)
        {
            if (variant.Desi.Value != decimal.Round(variant.Desi.Value, 2))
                if (state.Run.StopsVariant(Fail("DESI_PRECISION_INVALID", $"'{variant.Sku}' desi değeri en fazla iki ondalık basamak içermelidir."), variant.Sku) is { } refusal) return Stop(refusal);
            importAttributes["kg"] = variant.Desi.Value.ToString("0.##", CultureInfo.InvariantCulture);
        }
        for (var imageIndex = 0; imageIndex < imageUrls.Length; imageIndex++) importAttributes[$"Image{imageIndex + 1}"] = imageUrls[imageIndex];
        return StageOutcome.Continue();
    }

    // The card's (or the variant's own) attribute values, each under its mapped field's import key. A panel attribute mapped
    // to several fields of the category (Kalıp → "Kalıp" and "Kesim Kalıbı") fills each of them through that field's own value
    // mapping, in field id order; one mapping builds exactly the item it always built.
    private async Task<StageOutcome<ServiceResult<ProductPublicationDraft>>> AddAssignedAttributesAsync(HepsiburadaDraftState state, CatalogVariant variant, CancellationToken cancellationToken)
    {
        var run = state.Run;
        var (tenantId, connectionId, categoryMapping, mappingsByLocalId) = (state.TenantId, state.ConnectionId, state.CategoryMapping, state.MappingsByLocalId);
        var (remoteById, localValues, importAttributes) = (state.RemoteById, state.LocalValues, state.ImportAttributes);
        var effectiveAssignments = VariantAttributeAssignments.ForVariant(state.Assignments, variant.Id);
        var emittedKeys = state.EmittedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in effectiveAssignments)
        {
            if (!mappingsByLocalId.TryGetValue(group.Key, out var mappings) || mappings.Count == 0)
            {
                if (run.StopsVariant(Fail("ATTRIBUTE_MAPPING_REQUIRED", "Üründe kullanılan özellik için doğrulanmış Hepsiburada eşlemesi bulunamadı."), variant.Sku) is { } refusal) return Stop(refusal);
                continue;
            }
            var values = group.ToList();
            foreach (var mapping in mappings)
            {
                var remote = remoteById[mapping.ExternalId];
                var importKey = AttributeImportKey(remote.ExternalId)!;
                if (values.Count > 1)
                {
                    if (run.StopsVariant(Fail("ATTRIBUTE_MULTIVALUE_UNSUPPORTED", $"'{remote.Name}' özelliğine birden fazla değer Hepsiburada'ya gönderilemiyor; tek değer seçin.")
                        .On(remote), variant.Sku) is { } refusal) return Stop(refusal);
                    emittedKeys.Add(importKey);
                    continue;
                }
                var value = await ResolveAttributeValueAsync(tenantId, connectionId, categoryMapping.ExternalId, mapping.ExternalId, values[0], remote, localValues, cancellationToken);
                if (!value.Succeeded)
                {
                    if (run.StopsVariant(AttributeFieldConflict.ForField<string, ProductPublicationDraft>(value, remote.Name, mappings.Count > 1).On(remote), variant.Sku) is { } refusal) return Stop(refusal);
                    emittedKeys.Add(importKey);
                    continue;
                }
                if (!emittedKeys.Add(importKey))
                {
                    if (run.StopsVariant(Fail("ATTRIBUTE_MAPPING_AMBIGUOUS", $"'{remote.Name}' aktarım alanına birden fazla değer eşlenmiş.", status: 409).On(remote), variant.Sku) is { } refusal) return Stop(refusal);
                    continue;
                }
                importAttributes[importKey] = value.Value;
            }
        }
        return StageOutcome.Continue();
    }

    // The variant's options (Renk, Beden), each under its mapped field (every field when the option feeds several); an
    // option replaces an assigned value of the field.
    private async Task<StageOutcome<ServiceResult<ProductPublicationDraft>>> AddOptionAttributesAsync(HepsiburadaDraftState state, CatalogVariant variant, CancellationToken cancellationToken)
    {
        var run = state.Run;
        var (tenantId, connectionId, categoryMapping, mappingsByLocalId) = (state.TenantId, state.ConnectionId, state.CategoryMapping, state.MappingsByLocalId);
        var (remoteById, localAttributes, localValues, importAttributes, emittedKeys) = (state.RemoteById, state.LocalAttributes, state.LocalValues, state.ImportAttributes, state.EmittedKeys);
        foreach (var option in state.OptionRows.Where(x => x.VariantId == variant.Id).OrderBy(x => x.Label, StringComparer.OrdinalIgnoreCase))
        {
            var localAttribute = localAttributes.FirstOrDefault(x => Normalize(option.Label) == Normalize(x.Name));
            if (localAttribute is null || !mappingsByLocalId.TryGetValue(localAttribute.Id, out var optionMappings))
            {
                if (run.StopsVariant(Fail("OPTION_MAPPING_REQUIRED", $"'{option.Label}' varyant seçeneği için Hepsiburada özellik eşlemesi gerekir.").On(null, option.Label), variant.Sku) is { } refusal) return Stop(refusal);
                emittedKeys.UnionWith(state.RemoteAttributes.Where(x => Normalize(x.Name) == Normalize(option.Label)).Select(x => AttributeImportKey(x.ExternalId)!));
                continue;
            }
            var several = optionMappings.Count > 1;
            foreach (var optionMapping in optionMappings)
            {
                if (!remoteById.TryGetValue(optionMapping.ExternalId, out var optionRemote))
                {
                    if (run.StopsVariant(Fail("OPTION_MAPPING_REQUIRED", $"'{option.Label}' seçeneğinin eşlendiği alan Hepsiburada kategorisinin güncel alan listesinde bulunamadı.")
                        .On(optionMapping.ExternalId, option.Label), variant.Sku) is { } refusal) return Stop(refusal);
                    continue;
                }
                var match = SizeMarks.Option(localValues, localAttribute.Id, option, state.OptionRows);
                var valueMapping = match is null ? null
                    : await ResolveMappedValueAsync(tenantId, connectionId, categoryMapping.ExternalId, optionMapping.ExternalId, optionRemote.Name, match.Value.Id, match.Name, cancellationToken, match);
                // A value found by the inch mark alone, with no mapping of the variant's own size, says nothing: as without a value.
                if (match is { InchOnly: true } && valueMapping!.Error?.Code == PublicationValueRefusal.Code) valueMapping = null;
                string optionValue;
                if (valueMapping is not null)
                {
                    if (!valueMapping.Succeeded)
                    {
                        var refused = valueMapping.Error!.Code == SizeMarks.OptionRefusal
                            ? Fail(SizeMarks.OptionRefusal, PublicationValueRefusal.Option("Hepsiburada", option, match, several ? optionRemote.Name : null)).On(optionRemote, match!.Value.Id, option.ValueLabel)
                            : AttributeFieldConflict.ForField<string, ProductPublicationDraft>(valueMapping, optionRemote.Name, several).On(optionRemote, match!.Value.Id, match.Name);
                        if (run.StopsVariant(refused, variant.Sku) is { } refusal) return Stop(refusal);
                        emittedKeys.Add(AttributeImportKey(optionRemote.ExternalId)!);
                        continue;
                    }
                    optionValue = valueMapping.Value!;
                }
                else if (optionRemote.AllowsCustomValue == true) optionValue = option.ValueLabel.Trim();
                else
                {
                    if (run.StopsVariant(Fail("OPTION_VALUE_MAPPING_REQUIRED", PublicationValueRefusal.Option("Hepsiburada", option, match, several ? optionRemote.Name : null))
                        .On(optionRemote, match?.Value.Id, option.ValueLabel), variant.Sku) is { } refusal) return Stop(refusal);
                    emittedKeys.Add(AttributeImportKey(optionRemote.ExternalId)!);
                    continue;
                }
                var optionImportKey = AttributeImportKey(optionRemote.ExternalId)!;
                // The variant option is the field's truth: an attribute assignment of the same field (Beden held on each
                // variant as well, live 27 Oct 2026) is replaced by it instead of stopping the publication.
                emittedKeys.Add(optionImportKey);
                importAttributes[optionImportKey] = optionValue;
            }
        }
        return StageOutcome.Continue();
    }

    // The connection defaults and product fields fill what the item left empty; then every required field must be there.
    private StageOutcome<ServiceResult<ProductPublicationDraft>> AddFilledAttributes(HepsiburadaDraftState state, CatalogVariant variant)
    {
        var run = state.Run;
        var (title, importAttributes, emittedKeys) = (state.Title, state.ImportAttributes, state.EmittedKeys);
        foreach (var (attributeId, defaultValue) in state.AttributeDefaults)
        {
            var defaultKey = AttributeImportKey(attributeId)!;
            if (emittedKeys.Add(defaultKey)) importAttributes[defaultKey] = defaultValue;
        }
        // Product fields (Kombin ID = the variant's own model code) fill what the product left empty, like a default.
        foreach (var field in state.FieldDefaults)
        {
            var fieldKey = AttributeImportKey(field.ExternalAttributeId);
            if (fieldKey is null || ReservedAttributeKeys.Contains(fieldKey) || emittedKeys.Contains(fieldKey)) continue;
            if (ProductFieldSources.Value(field.Field, variant, title) is not { } fieldValue)
            {
                if (run.StopsVariant(Fail("PRODUCT_FIELD_EMPTY", ProductFieldSources.MissingValueMessage(variant.Sku, field)).On(field.ExternalAttributeId, field.AttributeName), variant.Sku) is { } refusal) return Stop(refusal);
                emittedKeys.Add(fieldKey);
                continue;
            }
            emittedKeys.Add(fieldKey);
            importAttributes[fieldKey] = fieldValue;
        }

        foreach (var required in state.RemoteAttributes.Where(x => x.IsRequired == true && !emittedKeys.Contains(AttributeImportKey(x.ExternalId)!)))
            if (state.Gaps is { } gaps) gaps.Empty([required.Name]);
            else if (run.StopsVariant(Fail("REQUIRED_ATTRIBUTE_MISSING", $"'{variant.Sku}' için Hepsiburada zorunlu özelliği '{required.Name}' değeri eksik.").On(required), variant.Sku) is { } refusal) return Stop(refusal);
        return StageOutcome.Continue();
    }

    internal sealed record CardMedia(Guid? VariantId, int SortOrder, Guid Id, string Classification, string RelativePath, string MimeType);

    internal sealed record CardPictures(Guid? SizeChartAssetId, PublicationColours Colours, IReadOnlyList<CardMedia> Media, CardMedia? ChartRow);

    internal sealed record PictureRefusal(string Code, string Message);

    // The card's pictures as the publication reads them: its active media rows, the model's size chart (a chart another
    // colour card holds goes last all the same) and the colour rule (every size of a colour goes with the colour's pictures).
    private async Task<CardPictures> LoadCardPicturesAsync(Guid tenantId, Guid productId, CatalogCard product, IReadOnlyCollection<CatalogVariant> cardVariants, CancellationToken cancellationToken)
    {
        var sizeChartAssetId = await SizeCharts.SizeChartPlacement.ModelAssetIdAsync(db, tenantId, product, cardVariants, cancellationToken, shared: shared);
        var colours = await PublicationColours.LoadAsync(db, tenantId, product, cardVariants, cancellationToken, shared: shared);
        var media = await (from productMedia in db.ProductMedia.AsNoTracking()
                           join asset in db.FileAssets.AsNoTracking() on productMedia.FileAssetId equals asset.Id
                           where productMedia.TenantId == tenantId && productMedia.ProductId == productId && productMedia.Status == "ACTIVE"
                               && asset.TenantId == tenantId && asset.Status == "ACTIVE" && asset.ArchivedAt == null
                               && (asset.Classification == "PRODUCT_MEDIA_URL" || asset.Classification == "PRODUCT_MEDIA")
                           orderby productMedia.SortOrder, productMedia.Id
                           select new CardMedia(productMedia.VariantId, productMedia.SortOrder, asset.Id, asset.Classification, asset.RelativePath, asset.MimeType)).ToListAsync(shared, cancellationToken);
        var modelChart = await SizeCharts.SizeChartPlacement.MissingAssetAsync(db, tenantId, sizeChartAssetId, media.Select(x => x.Id), cancellationToken);
        var chartRow = modelChart is null ? null : new CardMedia(null, int.MaxValue, modelChart.Id, modelChart.Classification, modelChart.RelativePath, modelChart.MimeType);
        return new(sizeChartAssetId, colours, media, chartRow);
    }

    // One variant's picture URLs (at most five, the size chart last), or why none can go. Never an empty list: a variant
    // without a public picture is refused (PRODUCT_MEDIA_PUBLIC_URL_REQUIRED). A stored picture goes as its plain JPEG copy,
    // so the copy must exist: it is made here when missing (ProductMediaRenditions: the same render, gate and file the
    // public address serves), and a picture whose copy cannot be made stops the send (PRODUCT_MEDIA_COPY_FAILED) rather
    // than give Hepsiburada an address that answers 404. No fallback to the original, which Hepsiburada refused.
    private async Task<(string[]? Urls, PictureRefusal? Refusal)> VariantPicturesAsync(Guid tenantId, CardPictures pictures, Guid variantId, string sku, CancellationToken cancellationToken, bool makeCopies = true)
    {
        var (urls, refusal, copied) = VariantPictures(pictures, variantId, sku);
        // A check (PublicationDryRun) writes no file: whether a copy can be made is the one thing only the send finds out.
        if (urls is null || !makeCopies) return (urls, refusal);
        for (var index = 0; index < urls.Length; index++)
        {
            if (!copied.TryGetValue(urls[index], out var media)) continue;
            if (!_copyReady.TryGetValue(media.Id, out var ready))
                _copyReady[media.Id] = ready = await _copies.EnsureMarketplaceOutcomeAsync(tenantId, media.Id, token => ReadOriginalAsync(tenantId, media.RelativePath, token), cancellationToken);
            if (ready != RenditionOutcome.Ready) return (null, new("PRODUCT_MEDIA_COPY_FAILED", CopyFailedMessage(sku, index + 1, ready == RenditionOutcome.Transient)));
        }
        return (urls, null);
    }

    internal static string CopyFailedMessage(string sku, int position, bool transient = false) => transient
        ? $"'{sku}' için {position}. görselin Hepsiburada kopyası (1800 px JPEG) hazırlanamadı: görsel dosyası geçici olarak okunamadı, tekrar deneyin."
        : $"'{sku}' için {position}. görselin Hepsiburada kopyası (1800 px JPEG) hazırlanamadı: görsel dosyası okunamıyor ya da bozuk. "
        + "Açılmayan bir görsel bağlantısı gönderilmez; görseli ürün kartında yeniden yükleyip tekrar deneyin.";

    private async Task<byte[]> ReadOriginalAsync(Guid tenantId, string relativePath, CancellationToken cancellationToken)
    {
        await using var original = await _storage.OpenReadAsync(tenantId, relativePath, cancellationToken);
        using var buffer = new MemoryStream();
        await original.CopyToAsync(buffer, cancellationToken);
        return buffer.ToArray();
    }

    // copied: the stored pictures that go as their JPEG copy, by the address sent.
    private (string[]? Urls, PictureRefusal? Refusal, Dictionary<string, CardMedia> Copied) VariantPictures(CardPictures pictures, Guid variantId, string sku)
    {
        var relevantMedia = PublicationVariantMedia.For(pictures.Media, variantId, x => x.VariantId, x => x.Id, pictures.SizeChartAssetId, pictures.Colours, pictures.ChartRow);
        // Only uploaded files have a verified MIME type; a registered URL is stored as image/remote and
        // Hepsiburada fetches and checks it itself (K4).
        if (relevantMedia.Any(item => item.Classification == "PRODUCT_MEDIA"
            && !string.Equals(item.MimeType, "image/jpeg", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(item.MimeType, "image/png", StringComparison.OrdinalIgnoreCase)))
            return (null, new("PRODUCT_MEDIA_MIME_INVALID", $"'{sku}' ürün görselleri JPEG veya PNG olmalıdır."), []);
        var directUrls = relevantMedia.Where(x => x.Classification == "PRODUCT_MEDIA_URL").Select(x => x.RelativePath.Trim()).ToList();
        if (directUrls.Any(url => !ProductPublicationComposer.IsPublicHttpsUrl(url)))
            return (null, new("PRODUCT_MEDIA_PUBLIC_URL_INVALID", $"'{sku}' için görsel adresleri geçerli herkese açık HTTPS adresi olmalıdır."), []);
        var publicBaseUrl = configuration["Marketplace:PublicBaseUrl"];
        var pictureUrls = relevantMedia
            // A stored picture goes as its plain JPEG copy (.../content-1800.jpg): Hepsiburada refused the bare address and a
            // 2400x3600 JPEG with an ICC profile (13 Dec 2026).
            .Select(item => (item.Id, Url: item.Classification == "PRODUCT_MEDIA_URL"
                ? item.RelativePath.Trim()
                : ProductPublicationComposer.BuildMarketplaceJpegPublicProductMediaUrl(publicBaseUrl, item.Id, item.MimeType)))
            .ToList();
        var copied = new Dictionary<string, CardMedia>(StringComparer.OrdinalIgnoreCase);
        foreach (var (item, picture) in relevantMedia.Zip(pictureUrls))
            if (item.Classification == "PRODUCT_MEDIA" && picture.Url is { } url && PublicProductMediaAddress.Extension(item.MimeType) is not null) copied.TryAdd(url, item);
        string[] imageUrls = [.. ProductPublicationComposer.SelectPublicationImageUrls(pictureUrls.Select(item => item.Url), PublicationVariantMedia.SizeChartUrl(pictureUrls, pictures.SizeChartAssetId), limit: 5)];
        return imageUrls.Length == 0
            ? (null, new("PRODUCT_MEDIA_PUBLIC_URL_REQUIRED", $"'{sku}' için en az bir herkese açık HTTPS ürün görseli gerekir."), copied)
            : (imageUrls, null, copied);
    }

    // A narrow "Platformlarda Güncelle" pick (HepsiburadaNarrowContent): the rows of the card's variants with their merchantSku and
    // the picked ones of name, description and pictures, each read exactly as the publication reads it, so the update file can carry
    // the identity and these alone. It needs no category, attribute, price or stock: the ticket-api import takes only the fields to
    // change (offline hepsiburada-api-son.md:2817). The card's own checks still stop it (archived, draft, no or disabled record, no
    // variant, merchantSku or barcode unusable), and a picked field's: a name or description of a wrong length, a name without the
    // brand that goes in front of it, a variant without a public picture.
    public async Task<ServiceResult<ProductPublicationDraft>> BuildNarrowAsync(Guid tenantId, Guid productId, Guid connectionId, ProductContentParts parts, CancellationToken cancellationToken)
    {
        var product = await EffectiveCatalog.Products(db).SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == productId, shared, cancellationToken);
        if (product is null) return NotFound();
        if (product.Status == ProductStatus.Archived) return Fail("PRODUCT_ARCHIVED", "Arşivlenmiş ürün yayınlanamaz.");
        if (product.Status == ProductStatus.Draft) return Fail(ProductDraftPolicy.SendBlockedCode, ProductDraftPolicy.SendBlockedMessage);
        if (!await db.PlatformConnections.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.Id == connectionId && x.PlatformCode == PlatformCodes.Hepsiburada, shared, cancellationToken)) return NotFound();
        var profile = await db.ChannelListingProfiles.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ProductId == productId && x.ConnectionId == connectionId, cancellationToken);
        if (profile is null) return Fail("LISTING_PROFILE_REQUIRED", ImportedListingProfiles.MissingPublicationMessage("Hepsiburada"));
        if (!profile.Enabled) return Fail("LISTING_PROFILE_DISABLED", "Bu mağazadaki yayın kaydı devre dışı; yayın işi oluşturulamaz.");
        var cardVariants = await EffectiveCatalog.Variants(db).Where(x => x.TenantId == tenantId && x.ProductId == productId && x.Status != ProductStatus.Archived).OrderBy(x => x.Id).ToListAsync(shared, cancellationToken);
        if (cardVariants.Count == 0) return Fail("PRODUCT_VARIANT_REQUIRED", "Yayın için en az bir etkin varyant gerekir.");
        if (cardVariants.Any(x => !IsValidBarcode(x.Barcode))) return Fail("BARCODE_INVALID", "Hepsiburada ürün aktarımında tüm varyantların barkodu olmalı: en fazla 40 karakter; yalnız harf, rakam, nokta, tire, alt çizgi.");
        var sellerSkus = cardVariants.Select(x => NormalizeMerchantSku(x.Sku)).ToArray();
        if (sellerSkus.Any(x => x is null)) return Fail("MERCHANT_SKU_INVALID", "Hepsiburada'ya giden stok kodu boş olamaz ve en çok 100 karakter olabilir.");
        if (sellerSkus.Distinct(StringComparer.Ordinal).Count() != sellerSkus.Length) return Fail("MERCHANT_SKU_DUPLICATE",
            "Stok kodları Hepsiburada'ya büyük harfle ve boşluk yerine tireyle gider; bu üründe iki varyantın kodu aynı kalıyor, birini değiştirin.");
        var texts = await NarrowTextsAsync(tenantId, product, profile, parts, cancellationToken);
        if (!texts.Succeeded) return ServiceResult<ProductPublicationDraft>.Fail(texts.Error!.Code, texts.Error.Message, texts.Error.Status, texts.Error.FieldErrors);
        var pictures = parts.Images ? await LoadCardPicturesAsync(tenantId, productId, product, cardVariants, cancellationToken) : null;
        var rows = new List<Dictionary<string, object?>>(cardVariants.Count);
        var draftVariants = new List<PublicationVariantDraft>(cardVariants.Count);
        for (var variantIndex = 0; variantIndex < cardVariants.Count; variantIndex++)
        {
            var variant = cardVariants[variantIndex];
            var attributes = new Dictionary<string, object?>(StringComparer.Ordinal) { ["merchantSku"] = sellerSkus[variantIndex] };
            foreach (var (key, text) in texts.Value!) attributes[key] = text;
            if (pictures is not null)
            {
                var picked = await VariantPicturesAsync(tenantId, pictures, variant.Id, variant.Sku, cancellationToken);
                if (picked.Refusal is { } refusal) return Fail(refusal.Code, refusal.Message);
                for (var imageIndex = 0; imageIndex < picked.Urls!.Length; imageIndex++) attributes[$"Image{imageIndex + 1}"] = picked.Urls[imageIndex];
            }
            rows.Add(new Dictionary<string, object?> { ["attributes"] = attributes });
            draftVariants.Add(new(variant.Id, sellerSkus[variantIndex]!, variant.Barcode!.Trim()));
        }
        var payloadJson = JsonSerializer.Serialize(rows);
        var payloadHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payloadJson)));
        return ServiceResult<ProductPublicationDraft>.Ok(new(profile.Id, "", "", payloadHash, payloadJson, draftVariants));
    }

    // The picked name and description by their import keys, as LoadPicturesAndTextsAsync builds them.
    private async Task<ServiceResult<Dictionary<string, string>>> NarrowTextsAsync(Guid tenantId, CatalogCard product, ChannelListingProfile profile, ProductContentParts parts, CancellationToken cancellationToken)
    {
        var texts = new Dictionary<string, string>(StringComparer.Ordinal);
        if (parts.Title)
        {
            var brandName = await db.Brands.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == product.BrandId && x.IsActive).Select(x => x.Name).SingleOrDefaultAsync(cancellationToken);
            if (string.IsNullOrWhiteSpace(brandName))
                return ServiceResult<Dictionary<string, string>>.Fail("BRAND_REQUIRED", "Hepsiburada ürün adı markayla başlar; ürüne etkin bir yerel marka seçilmelidir.", 422);
            var title = TitleWithBrand((profile.TitleOverride ?? product.Title).Trim(), brandName.Trim());
            if (title.Length is < 1 or > 200) return ServiceResult<Dictionary<string, string>>.Fail("PRODUCT_TITLE_INVALID", "Hepsiburada ürün başlığı 1-200 karakter olmalıdır.", 422);
            texts["UrunAdi"] = title;
        }
        if (parts.Description)
        {
            var description = (profile.DescriptionOverride ?? product.Description).Trim();
            if (description.Length is < 1 or > 30000) return ServiceResult<Dictionary<string, string>>.Fail("PRODUCT_DESCRIPTION_INVALID", "Hepsiburada ürün açıklaması 1-30000 karakter olmalıdır.", 422);
            texts["UrunAciklamasi"] = description;
        }
        return ServiceResult<Dictionary<string, string>>.Ok(texts);
    }

    // Connection defaults this category can use, as the import values keyed by attribute id, in one order: the payload is written in
    // it, and its hash tells a request already queued from a new one. A list
    // default counts only while its value is active in the category's current value snapshot, and is
    // sent by the name that snapshot holds; a free-text default only where the attribute accepts it.
    private async Task<Dictionary<string, string>> ResolveAttributeDefaultsAsync(Guid tenantId, Guid connectionId, string categoryExternalId, IReadOnlyList<ReferenceItem> remoteAttributes, CancellationToken cancellationToken)
    {
        var resolved = new Dictionary<string, string>(StringComparer.Ordinal);
        var defaults = await db.ConnectionAttributeDefaults.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId)
            .OrderBy(x => x.ExternalAttributeId).ToListAsync(shared, cancellationToken);
        foreach (var attributeDefault in defaults)
        {
            var remote = remoteAttributes.FirstOrDefault(x => x.ExternalId == attributeDefault.ExternalAttributeId);
            var importKey = AttributeImportKey(attributeDefault.ExternalAttributeId);
            if (remote is null || importKey is null || ReservedAttributeKeys.Contains(importKey)) continue;
            if (!string.IsNullOrWhiteSpace(attributeDefault.ExternalValueId))
            {
                var scope = $"{categoryExternalId}/{attributeDefault.ExternalAttributeId}";
                var offeredName = await db.ReferenceListEntriesOf(tenantId)
                    .Where(item => item.ConnectionId == connectionId && item.ResourceType == "ATTRIBUTE_VALUES" && item.SnapshotScopeExternalId == scope && item.SnapshotIsCurrent
                        && item.ExternalId == attributeDefault.ExternalValueId && item.IsActive)
                    .OrderByDescending(item => item.SnapshotFetchedAt)
                    .Select(item => item.Name).FirstOrDefaultAsync(shared, cancellationToken);
                if (!string.IsNullOrWhiteSpace(offeredName)) resolved[attributeDefault.ExternalAttributeId] = offeredName.Trim();
            }
            else if (!string.IsNullOrWhiteSpace(attributeDefault.CustomValue) && remote.AllowsCustomValue == true)
            {
                resolved[attributeDefault.ExternalAttributeId] = attributeDefault.CustomValue.Trim();
            }
        }
        return resolved;
    }

    internal async Task<ServiceResult<string>> ResolveAttributeValueAsync(Guid tenantId, Guid connectionId, string categoryId, string attributeId,
        ProductAttributeAssignment assignment, ReferenceItem remote, IReadOnlyList<AttributeValue> localValues, CancellationToken cancellationToken)
    {
        if (assignment.ValueId is Guid valueId)
        {
            if (!localValues.Any(value => value.AttributeId == assignment.AttributeId && value.Id == valueId)) return ServiceResult<string>.Fail("ATTRIBUTE_VALUE_INVALID", $"'{remote.Name}' için seçilen yerel değer bulunamadı.", 422).On(remote);
            var localValue = localValues.First(value => value.AttributeId == assignment.AttributeId && value.Id == valueId);
            return await ResolveMappedValueAsync(tenantId, connectionId, categoryId, attributeId, remote.Name, valueId, localValue.Value, cancellationToken);
        }
        var custom = assignment.TextValue?.Trim()
            ?? assignment.NumberValue?.ToString(CultureInfo.InvariantCulture)
            ?? assignment.BooleanValue?.ToString().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(custom) || remote.AllowsCustomValue != true)
            return ServiceResult<string>.Fail(PublicationValueRefusal.Code, PublicationValueRefusal.FreeValue(remote.Name, custom), 422).On(remote, value: custom);
        return ServiceResult<string>.Ok(custom);
    }

    // An optional field's value is refused like a required one's (PublicationValueRefusal): Hepsiburada's import takes only
    // the values it lists, and the publish check blocks the same values. attributeName names the field in the refusal.
    // match: of the mapped values, only those the variant's own size may go as (SizeMarks.OptionMatch).
    private async Task<ServiceResult<string>> ResolveMappedValueAsync(Guid tenantId, Guid connectionId, string categoryId, string attributeId, string attributeName, Guid localValueId, string localValue, CancellationToken cancellationToken,
        SizeMarks.OptionMatch? match = null)
    {
        var scope = $"{categoryId}/{attributeId}";
        var snapshotId = await db.ReferenceSnapshots.AsNoTracking()
            .Where(snapshot => snapshot.TenantId == tenantId && snapshot.ConnectionId == connectionId && snapshot.ResourceType == "ATTRIBUTE_VALUES" && snapshot.ScopeExternalId == scope && snapshot.IsCurrent)
            .OrderByDescending(snapshot => snapshot.FetchedAt)
            .Select(snapshot => (Guid?)snapshot.Id)
            .FirstOrDefaultAsync(shared, cancellationToken);
        if (snapshotId is null)
            return ServiceResult<string>.Fail(PublicationValueRefusal.Code, PublicationValueRefusal.Unmapped("Hepsiburada", attributeName, localValue), 422).On(attributeId, attributeName, localValueId, localValue);
        var mappings = await db.AttributeValueMappings.AsNoTracking()
            .Where(mapping => mapping.TenantId == tenantId && mapping.ConnectionId == connectionId && mapping.LocalId == localValueId && mapping.ScopeExternalId == scope && mapping.SnapshotId == snapshotId && mapping.Status == "VERIFIED")
            .ToListAsync(shared, cancellationToken);
        if (mappings.Count == 0)
            return ServiceResult<string>.Fail(PublicationValueRefusal.Code, PublicationValueRefusal.Unmapped("Hepsiburada", attributeName, localValue), 422).On(attributeId, attributeName, localValueId, localValue);
        var externalIds = mappings.Select(mapping => mapping.ExternalId).ToArray();
        var remoteValues = await db.ReferenceEntriesOf(tenantId)
            .Where(item => item.TenantId == tenantId && item.SnapshotId == snapshotId && item.ResourceType == "ATTRIBUTE_VALUES" && item.IsActive && externalIds.Contains(item.ExternalId))
            .ToListAsync(shared, cancellationToken);
        if (remoteValues.Count == 0)
            return ServiceResult<string>.Fail(PublicationValueRefusal.Code, PublicationValueRefusal.Stale("Hepsiburada", attributeName, localValue), 422).On(attributeId, attributeName, localValueId, localValue);
        var listed = await SizeMarks.ListedAlikeAsync(db, tenantId, connectionId, scope, match, remoteValues.Select(item => item.Name), shared, cancellationToken);
        if (match is not null) remoteValues = [.. remoteValues.Where(item => match.Takes(item.Name, listed))];
        if (remoteValues.Count == 0)
            return ServiceResult<string>.Fail(listed ? SizeMarks.OptionRefusal : PublicationValueRefusal.Code, PublicationValueRefusal.Unmapped("Hepsiburada", attributeName, localValue), 422).On(attributeId, attributeName, localValueId, localValue);
        var selectedValueName = SelectOutboundEnumValue(localValue, remoteValues.Select(item => item.Name).ToArray());
        return selectedValueName is null
            ? ServiceResult<string>.Fail("ATTRIBUTE_VALUE_MAPPING_AMBIGUOUS", PublicationValueRefusal.Ambiguous("Hepsiburada", attributeName, localValue), 422).On(attributeId, attributeName, localValueId, localValue)
            : ServiceResult<string>.Ok(selectedValueName);
    }

    internal static string? SelectOutboundEnumValue(string localValue, IReadOnlyList<string> candidates)
    {
        if (candidates.Count == 0) return null;
        var exactMatches = candidates.Where(candidate => Normalize(candidate) == Normalize(localValue)).ToArray();
        if (exactMatches.Length == 1) return exactMatches[0];
        return exactMatches.Length == 0 && candidates.Count == 1 ? candidates[0] : null;
    }

    internal static string? NormalizeMerchantSku(string sku)
    {
        if (string.IsNullOrWhiteSpace(sku)) return null;
        var normalized = string.Join('-', sku.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();
        return normalized.Length <= 100 ? normalized : null;
    }

    internal static string? AttributeImportKey(string attributeId)
    {
        if (string.IsNullOrWhiteSpace(attributeId) || attributeId.Length > 64 || attributeId.Any(character => !(char.IsAsciiLetterOrDigit(character) || character is '-' or '_'))) return null;
        // The import file names a category attribute by its own id (renk_variant_property, 00000Z9). With an
        // "attribute-" prefix Hepsiburada read none of them: products arrived with Renk and Beden empty (live 27 Oct 2026).
        return attributeId;
    }

    internal static bool IsValidBarcode(string? value)
    {
        var barcode = value?.Trim();
        return !string.IsNullOrEmpty(barcode) && barcode.Length <= 40 && barcode.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_');
    }

    private static string Normalize(string value) => value.Trim().ToUpperInvariant();

    // The title must open with the brand as a whole word. Compared on the shared catalog key, so case,
    // Turkish İ/ı/i and accents do not matter ("İpek Şal" starts with brand "ipek").
    // Hepsiburada wants the product name to start with the brand. The panel title stays as it is (Trendyol and the
    // others take it unchanged); only the name sent to Hepsiburada gets the brand in front when it lacks it.
    internal static string TitleWithBrand(string title, string brandName) =>
        StartsWithBrand(title, brandName) ? title : $"{brandName.Trim()} {title}".Trim();

    internal static bool StartsWithBrand(string title, string brandName)
    {
        var titleKey = CatalogKeyNormalizer.Key(title, 1024);
        var brandKey = CatalogKeyNormalizer.Key(brandName, 1024);
        return brandKey.Length > 0 && (titleKey == brandKey || titleKey.StartsWith(brandKey + "-", StringComparison.Ordinal));
    }

    private static ServiceResult<ProductPublicationDraft> NotFound() => ServiceResult<ProductPublicationDraft>.Fail("RESOURCE_NOT_FOUND", "Kayıt bulunamadı.", 404);
    private static ServiceResult<ProductPublicationDraft> Fail(string code, string message, string? field = null, int status = 422) =>
        ServiceResult<ProductPublicationDraft>
            .Fail(code, message, status, field is null ? null : new Dictionary<string, string[]> { [field] = [message] });
}
