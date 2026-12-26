namespace MarketplaceHub.Application;

// Whether a card can go to a store, and if not, why: the publish build itself run in check-only mode (PublicationDryRun), so the
// publish window and Yayınla cannot disagree. Read only: nothing is queued or written and no marketplace is called.
// ProductIds: at most PublicationReadinessPolicy.MaxProducts cards (a model's colour cards, or a slice of a bulk selection).
// PricesFromCard: the editor and its publish popup write the card's prices and KDV to the store just before they send, so the
// check reads the prices they would write; without it (the bulk window) a price row already there is read as it is.
// Bulk: Toplu Yayınla asks. It leaves a card that is there as it is, where Yayınla of one card adds its new variants (BulkPublicationSkip).
// BrandId: the brand of a form not saved yet (a new product has no ProductIds); only what hangs on it is answered.
public sealed record PublicationReadinessRequest(IReadOnlyList<Guid>? ProductIds, IReadOnlyList<Guid>? ConnectionIds, bool PricesFromCard = false, Guid? BrandId = null, bool Bulk = false);

public sealed record PublicationReadinessView(IReadOnlyList<PublicationReadinessItem> Items);

// State: PublicationReadinessStates. ProductId is null in the answer for a form not saved yet.
public sealed record PublicationReadinessItem(Guid? ProductId, Guid ConnectionId, string State, IReadOnlyList<PublicationGap> Gaps);

public static class PublicationReadinessStates
{
    public const string Ready = "READY";
    public const string Blocked = "BLOCKED";
    // Already there, or a send or approval check of it still runs: Yayınla leaves the card as it is, it is not refused.
    public const string AlreadyThere = "ALREADY_THERE";
    public const string InProgress = "IN_PROGRESS";
}

// One reason a card cannot go (BLOCK) or goes without something (WARN). Title: what it is about, in two or three words; Message:
// the send's own sentence. Fix: where it is put right (PublicationGapFixes), with the card's brand and category for the window
// that maps them. Field: the product field or setting (publication-product-gaps.ts names), so a finding the form also has is one.
// ExternalAttributeId and AttributeName: the store category's field the gap is on (without an id the name is the panel's option: the
// store has no field for it yet); LocalValueId and ValueName: the panel value of it. The window keys its gaps by them.
// VariantSku and VariantId (WARN only): the variant Yayınla leaves out for this reason while the card's other variants go; the
// windows count them by the id, since a variant left out for its stock code may have none, or another variant's.
public sealed record PublicationGap(string Code, string Severity, string Scope, string Field, string Title, string Message, string Fix,
    Guid? BrandId = null, Guid? CategoryId = null, string? ExternalAttributeId = null, string? AttributeName = null, Guid? LocalValueId = null, string? ValueName = null, string? VariantSku = null, Guid? VariantId = null);

// The names a refusal carries what it is about under (ServiceError.FieldErrors): written by the composers (PublicationRefusalTarget),
// read by PublicationGapCatalog and, for the field, by the refusal toast's Düzelt (category-fields-fix.ts).
public static class PublicationRefusalFields
{
    public const string ExternalAttribute = "externalAttributeId";
    public const string AttributeName = "attributeName";
    public const string LocalValue = "localValueId";
    public const string ValueName = "valueName";
}

public static class PublicationGapSeverities
{
    public const string Block = "BLOCK";
    public const string Warn = "WARN";
}

public static class PublicationGapScopes
{
    public const string Product = "PRODUCT";
    public const string Variant = "VARIANT";
    public const string Mapping = "MAPPING";
    public const string Connection = "CONNECTION";
}

public static class PublicationGapFixes
{
    public const string BrandMapping = "BRAND_MAPPING";
    public const string CategoryMapping = "CATEGORY_MAPPING";
    public const string AttributeMapping = "ATTRIBUTE_MAPPING";
    public const string ValueMapping = "VALUE_MAPPING";
    public const string ProductField = "PRODUCT_FIELD";
    public const string VariantImage = "VARIANT_IMAGE";
    public const string ConnectionSetting = "CONNECTION_SETTING";
    public const string None = "NONE";
}

public static class PublicationReadinessPolicy
{
    public const int MaxProducts = 50;
    public const int MaxConnections = 20;
}

// The cards of a bulk check as the editor reads them (GET /products/{id}), up to MaxProducts at once and each model read once. A card
// comes with its own variants only: the card's full list is its FamilyProductIds' variants in that order, those of the model's cards not
// asked for under Siblings. Anything else is what GET /products/{id} answers for the card; a card that is not there is left out.
public sealed record ProductViewsRequest(IReadOnlyList<Guid>? ProductIds);
public sealed record ProductViewsAnswer(IReadOnlyList<ProductView> Items, IReadOnlyList<ProductSiblingVariants> Siblings);
public sealed record ProductSiblingVariants(Guid ProductId, IReadOnlyList<ProductVariantView> Variants);

public interface IProductViewsReader
{
    Task<ServiceResult<ProductViewsAnswer>> ReadManyAsync(Guid tenantId, ProductViewsRequest request, CancellationToken cancellationToken);
}

public interface IPublicationReadinessService
{
    Task<ServiceResult<PublicationReadinessView>> ReadAsync(Guid tenantId, PublicationReadinessRequest request, CancellationToken cancellationToken);
    // The gap of a refusal the send gave, as the read shows it; null for a card that is there or on its way (nothing to fix).
    Task<PublicationGap?> GapOfAsync(Guid tenantId, Guid productId, ServiceError refusal, CancellationToken cancellationToken);
}

// Every refusal code of the publish path as the window shows it. PublicationGapCatalogTests reads the codes out of the
// composers and the publish gate and fails when one is missing here, so a rule added to the send always has its reason, title and
// fix in the window; a code nobody listed still blocks at run time, with the send's own sentence (Of).
public static class PublicationGapCatalog
{
    private sealed record Entry(string Scope, string Field, string Title, string Fix);

    // Codes that say the card is there or on its way: Yayınla skips it.
    public static readonly IReadOnlyDictionary<string, string> StateCodes = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["PRODUCT_ALREADY_LIVE"] = PublicationReadinessStates.AlreadyThere,
        ["PUBLICATION_WRITE_IN_PROGRESS"] = PublicationReadinessStates.InProgress
    };

    // Refusals only the send itself can find, each with why the check cannot.
    public static readonly IReadOnlyDictionary<string, string> SendOnlyCodes = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["PRODUCT_MEDIA_COPY_FAILED"] = "Hepsiburada's JPEG copy of a stored picture is made by the send; a read never writes files."
    };

    private static readonly Dictionary<string, Entry> Entries = Build();

    public static bool Knows(string code) => Entries.ContainsKey(code) || StateCodes.ContainsKey(code) || SendOnlyCodes.ContainsKey(code);
    public static IReadOnlyCollection<string> Codes => Entries.Keys;

    public static PublicationGap Of(ServiceError refusal, Guid? brandId, Guid? categoryId) => Of(refusal, brandId, categoryId, 0);

    // `index`: which of the fields, or values, the refusal names.
    private static PublicationGap Of(ServiceError refusal, Guid? brandId, Guid? categoryId, int index)
    {
        var entry = Entries.GetValueOrDefault(refusal.Code) ?? new Entry(PublicationGapScopes.Product, "", "Yayın Kontrolü", PublicationGapFixes.None);
        // Without a brand or a category there is nothing to map: the product's own field is what is missing.
        if (entry.Fix == PublicationGapFixes.BrandMapping && brandId is null) entry = Entries["BRAND_REQUIRED"];
        if (entry.Fix == PublicationGapFixes.CategoryMapping && categoryId is null) entry = new(PublicationGapScopes.Product, "category", "Kategori", PublicationGapFixes.ProductField);
        // A field that takes only listed values, holding a typed one: no panel value to map, the product's own form chooses one.
        if (entry.Fix == PublicationGapFixes.ValueMapping && Said(refusal, PublicationRefusalFields.ExternalAttribute, index) is not null && LocalValueOf(refusal, index) is null)
            entry = Entries["ATTRIBUTE_VALUE_INVALID"];
        // A size the panel holds under its other spelling (34 as 34"): the value is there and mapped, so the field's own window adds the size to it.
        if (refusal.Code == "OPTION_VALUE_MAPPING_REQUIRED" && LocalValueOf(refusal, index) is not null)
            entry = Entries["ATTRIBUTE_VALUE_MAPPING_REQUIRED"] with { Fix = PublicationGapFixes.AttributeMapping };
        return new(refusal.Code, PublicationGapSeverities.Block, entry.Scope, entry.Field, entry.Title, refusal.Message, entry.Fix, brandId, categoryId,
            Said(refusal, PublicationRefusalFields.ExternalAttribute, index), Said(refusal, PublicationRefusalFields.AttributeName, index), LocalValueOf(refusal, index), Said(refusal, PublicationRefusalFields.ValueName, index));
    }

    // A refusal over several fields (every required one the card leaves empty) or values is a gap each: each opens on its own.
    public static IEnumerable<PublicationGap> AllOf(ServiceError refusal, Guid? brandId, Guid? categoryId)
    {
        var about = refusal.FieldErrors?.GetValueOrDefault(PublicationRefusalFields.ExternalAttribute)?.Length ?? 0;
        return Enumerable.Range(0, Math.Max(1, about)).Select(index => Of(refusal, brandId, categoryId, index));
    }

    private static string? Said(ServiceError refusal, string name, int index) => refusal.FieldErrors?.GetValueOrDefault(name)?.ElementAtOrDefault(index);
    private static Guid? LocalValueOf(ServiceError refusal, int index) => Guid.TryParse(Said(refusal, PublicationRefusalFields.LocalValue, index), out var id) ? id : null;

    private static Dictionary<string, Entry> Build()
    {
        var entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
        void Add(string scope, string field, string title, string fix, params string[] codes)
        {
            foreach (var code in codes) entries.Add(code, new(scope, field, title, fix));
        }
        const string product = PublicationGapScopes.Product, variant = PublicationGapScopes.Variant, mapping = PublicationGapScopes.Mapping, connection = PublicationGapScopes.Connection;
        const string inForm = PublicationGapFixes.ProductField, setting = PublicationGapFixes.ConnectionSetting, none = PublicationGapFixes.None;

        Add(connection, "connection", "Bağlantı", setting, "ACTIVE_CONNECTION_REQUIRED", "ENVIRONMENT_INVALID");
        Add(connection, "externalWrites", "Dış Yazma", setting, "EXTERNAL_WRITES_DISABLED", PttAvmManualWritePolicy.DisabledCode);
        Add(connection, "shopifyScopes", "Shopify API İzinleri", setting, "SHOPIFY_PUBLICATION_SCOPES_REQUIRED");
        Add(connection, "hepsiburadaWrite", "Hepsiburada Yazma İzni", setting, "HEPSIBURADA_AUTHENTICATION_UNVERIFIED", "HEPSIBURADA_WRITE_CAPABILITY_EVIDENCE_REQUIRED");
        Add(connection, "shipmentTemplate", "Kargo Şablonu", setting, "N11_SHIPMENT_TEMPLATE_REQUIRED");
        // The card's own record or match on the store, not the store's setting: the window names the models it stops.
        Add(product, "listingProfile", "Yayın Kaydı", none, "LISTING_PROFILE_REQUIRED", "LISTING_PROFILE_DISABLED", "SHOPIFY_PRODUCT_NOT_PANEL_OWNED", "PRODUCT_APPROVAL_CONTENT_SPLIT");

        Add(mapping, "brandMapping", "Marka Eşlemesi", PublicationGapFixes.BrandMapping, "BRAND_MAPPING_REQUIRED");
        Add(mapping, "categoryMapping", "Kategori Eşlemesi", PublicationGapFixes.CategoryMapping, "CATEGORY_MAPPING_REQUIRED", "CATEGORY_MAPPING_INVALID", "CATEGORY_LEAF_REQUIRED");
        Add(mapping, "listingMapping", "Yayın Kaydı Eşlemesi", none, "LISTING_MAPPING_CONFLICT", "MAPPING_IDENTIFIER_INVALID");
        Add(mapping, "attributes", "Özellik Eşlemesi", PublicationGapFixes.AttributeMapping, "ATTRIBUTE_SNAPSHOT_REQUIRED", "ATTRIBUTE_MAPPING_REQUIRED", "ATTRIBUTE_MAPPING_STALE",
            "ATTRIBUTE_MAPPING_AMBIGUOUS", "ATTRIBUTE_IMPORT_KEY_INVALID", "REQUIRED_ATTRIBUTE_MAPPING_REQUIRED", "OPTION_MAPPING_REQUIRED", "WEB_COLOR_MAPPING_REQUIRED");
        Add(mapping, "attributeValues", "Değer Eşlemesi", PublicationGapFixes.ValueMapping, "ATTRIBUTE_VALUE_MAPPING_REQUIRED", "ATTRIBUTE_VALUE_MAPPING_AMBIGUOUS");

        Add(product, "attributes", "Kategori Özellikleri", inForm, "REQUIRED_ATTRIBUTE_MISSING", "ATTRIBUTE_VALUE_INVALID", "ATTRIBUTE_CUSTOM_VALUE_REQUIRED",
            "ATTRIBUTE_ASSIGNMENT_AMBIGUOUS", "ATTRIBUTE_MULTIVALUE_UNSUPPORTED", "PRODUCT_FIELD_EMPTY");
        Add(product, "status", "Ürün Durumu", none, "PRODUCT_ARCHIVED", ProductDraftPolicy.SendBlockedCode, "PRODUCT_NOT_FOUND", "RESOURCE_NOT_FOUND");
        Add(product, "brandId", "Marka", inForm, "BRAND_REQUIRED");
        Add(product, "title", "Ürün Adı", inForm, "PRODUCT_TITLE_INVALID");
        Add(product, "description", "Açıklama", inForm, "PRODUCT_DESCRIPTION_INVALID");
        Add(product, "modelCode", "Model Kodu", inForm, "SHOPIFY_PRODUCT_ADDRESS_CHANGED", "MODEL_CODE_REQUIRED", "PTTAVM_MODEL_CODE_REQUIRED", "PTTAVM_MODEL_CODE_MISMATCH", "PTTAVM_PARENT_BARCODE_MISMATCH");
        Add(product, "category", "Kategori", inForm, "PTTAVM_FAMILY_CATEGORY_MISMATCH");
        Add(product, "origin", "Menşei", none, "ORIGIN_INVALID");
        Add(product, "deliveryDays", "Teslimat Süresi", inForm, "N11_PREPARING_DAY_INVALID");
        Add(product, "warrantyMonths", "Garanti Süresi", inForm, "WARRANTY_REQUIRED", "WARRANTY_INVALID");
        Add(product, "vatRate", "KDV Oranı", inForm, "VAT_RATE_REQUIRED", "VAT_RATE_INVALID", "PTTAVM_VARIANT_VAT_DIFFERS");
        Add(product, "images", "Ürün Görseli", inForm, "PRODUCT_MEDIA_PUBLIC_URL_REQUIRED", "PRODUCT_MEDIA_PUBLIC_URL_INVALID", "PRODUCT_MEDIA_URL_TOO_LONG", "PRODUCT_MEDIA_MIME_INVALID");
        Add(product, "payload", "Yayın İçeriği", none, "PRODUCT_PAYLOAD_INVALID", "PRODUCT_UPDATE_FIELDS_REQUIRED", "PRODUCT_UPDATE_FIELDS_UNSUPPORTED", "PRODUCT_UPDATE_NOTHING_TO_SEND", "PRODUCT_UPDATE_PAYLOAD_INVALID");

        Add(variant, "variants", "Varyantlar", inForm, "PRODUCT_VARIANT_REQUIRED", "PRODUCT_BATCH_LIMIT_EXCEEDED", "PRODUCT_VARIANT_LIMIT_EXCEEDED", "PTTAVM_VARIANT_LIMIT_EXCEEDED",
            "PTTAVM_VARIANT_DELETION_RISK", "PTTAVM_VARIANT_OPTIONS_REQUIRED", "PTTAVM_VARIANT_OPTIONS_INVALID", "PTTAVM_VARIANT_OPTIONS_DUPLICATE",
            "SHOPIFY_OPTION_LIMIT_EXCEEDED", "SHOPIFY_VARIANT_OPTIONS_REQUIRED", "SHOPIFY_VARIANT_OPTIONS_DUPLICATE");
        // An option value the panel's list does not hold (PublicationValueRefusal.OptionOutsideList); one that is in the list and has no store value is a value mapping.
        Add(variant, "variants", "Varyant Seçenekleri", inForm, "OPTION_VALUE_MAPPING_REQUIRED");
        Add(variant, "variantImages", "Varyant Görselleri", PublicationGapFixes.VariantImage, "NEW_COLOUR_PICTURES_REQUIRED");
        Add(variant, "barcode", "Barkod", inForm, "BARCODE_REQUIRED", "BARCODE_INVALID", "BARCODE_DUPLICATE", "PTTAVM_VARIANT_BARCODE_IS_PARENT");
        Add(variant, "sku", "Stok Kodu", inForm, "STOCK_CODE_INVALID", "STOCK_CODE_DUPLICATE", "SKU_INVALID", "SKU_DUPLICATE", "MERCHANT_SKU_INVALID", "MERCHANT_SKU_DUPLICATE");
        Add(variant, "salePrice", "Satış Fiyatı", inForm, "CHANNEL_OFFER_REQUIRED", "CHANNEL_OFFER_INVALID");
        Add(variant, "stock", "Stok", inForm, "INVENTORY_REQUIRED", "INVENTORY_QUANTITY_INVALID", "PTTAVM_STOCK_TOTAL_TOO_HIGH");
        Add(variant, "desi", "Desi", inForm, "DESI_REQUIRED", "DESI_PRECISION_INVALID");
        return entries;
    }
}
