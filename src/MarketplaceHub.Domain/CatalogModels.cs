using System.Linq.Expressions;

namespace MarketplaceHub.Domain;

public enum ProductStatus { Draft = 0, Archived = 1, Active = 2 }
public enum AttributeDataType { Text, Number, SingleSelect, MultiSelect, Boolean }

public sealed class Product : IConcurrencyVersioned
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public required string Title { get; set; }
    // The card's brand: its link to its model (a model is BRAND + MODEL CODE, ProductModelLinks), stored on the card.
    public Guid? BrandId { get; set; }
    public decimal? DefaultListPrice { get; set; }
    public decimal? DefaultSalePrice { get; set; }
    // KATALOG-14 D5 step C (owner, 29 Nov 2026: "Yeniden yaz, sil"): the description, category, warranty, delivery days and
    // VAT (rate, inclusion) are the model's (catalog.product_models) and the card stores none of them (no column is mapped).
    // Here they are only the values a NEW card is created with, its model's opening values when its save opens a model
    // (ProductModelLinkCapture.GiveNewCardsModels) or what it brings to an existing model (ModelMirror): they can be given in an
    // object initializer and are never read back from a card (private getters; OpeningOf is the one reader). A save gives
    // an existing card's model a value through AppDbContext.GiveModelFields; every reader reads EffectiveCatalog (CatalogCard).
    // Garanti Süresi: 0 = no warranty (a new card starts with it, as the editor's new form does); null = not filled.
    // Teslimat Süresi: a new card starts at 1.
    public string? Description { private get; init; }
    public Guid? CategoryId { private get; init; }
    public int? WarrantyMonths { private get; init; } = 0;
    public int? DeliveryDays { private get; init; } = 1;
    public decimal? VatRate { private get; init; }
    public string? VatInclusion { private get; init; }

    // The values this card was created with (see above); meaningful only for a card being added (a loaded card holds the
    // initializers' defaults, nothing is mapped).
    public static ProductModelOpening OpeningOf(Product card) =>
        new(card.Description, card.CategoryId, card.WarrantyMonths, card.DeliveryDays, card.VatRate, card.VatInclusion);

    // The panel colour value sent as Trendyol Web Color for every variant; null = each variant's own Renk (automatic).
    // Trendyol only: the other marketplaces never read it.
    public Guid? TrendyolWebColorValueId { get; set; }
    public ProductStatus Status { get; set; } = ProductStatus.Active;
    public long SourcePolicyVersion { get; set; } = 1;
    public DateTimeOffset? ArchivedAt { get; set; }
    // The model (ProductModel) this colour card belongs to: its brand's model of its code, or a model of its own ("#<card id>")
    // when it has no code. NOT NULL in the database (KATALOG-14 D5 step B1); null only on a new card until its save gives it
    // a model (ProductModelLinkCapture.GiveNewCardsModels). Kept by ProductModelLinks only: never set by hand, never part of Version.
    public Guid? FamilyId { get; set; }
    // KATALOG-14 phase D: this colour's own name / description where it really differs from its model's ("Bu renge
    // özel"); null = the colour takes the model's. Only the name and the description may differ per colour: brand,
    // category, VAT, warranty and delivery days are one value per model (owner, 14 Nov 2026: "her varyantında eşit
    // olmalı"), and prices, stock, codes and desi stay on the variant rows. Read only through EffectiveCatalog.
    public string? TitleOverride { get; set; }
    public string? DescriptionOverride { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public long Version { get; set; } = 1;
}

// The model values a new card is created with (Product.OpeningOf).
public sealed record ProductModelOpening(string? Description, Guid? CategoryId, int? WarrantyMonths, int? DeliveryDays, decimal? VatRate, string? VatInclusion);

// A colour card as every reader sees it (EffectiveCatalog, KATALOG-14 phase D): the card's own columns and its model's
// description, category, VAT (rate, inclusion), warranty and delivery days. Never tracked, never saved.
public sealed class CatalogCard : IConcurrencyVersioned
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public required string Title { get; set; }
    public required string Description { get; set; }
    public Guid? BrandId { get; set; }
    public Guid? CategoryId { get; set; }
    public decimal? DefaultListPrice { get; set; }
    public decimal? DefaultSalePrice { get; set; }
    public int? WarrantyMonths { get; set; }
    public int? DeliveryDays { get; set; }
    public Guid? TrendyolWebColorValueId { get; set; }
    public decimal? VatRate { get; set; }
    public string? VatInclusion { get; set; }
    public ProductStatus Status { get; set; } = ProductStatus.Active;
    public long SourcePolicyVersion { get; set; } = 1;
    public DateTimeOffset? ArchivedAt { get; set; }
    public Guid? FamilyId { get; set; }
    public string? TitleOverride { get; set; }
    public string? DescriptionOverride { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public long Version { get; set; } = 1;
}

// A model (MODEL-KAYDI-PLANI Faz 1): one brand's model code, whose colour cards (Product.FamilyId) share the model-row
// fields. In Faz 1 the cards stay what the screens, jobs and reports read; the editor writes the fields here and to every
// card. FieldsSavedAt is null until the editor first saves the model (until then the fields are the cards' majority).
public sealed class ProductModel : IConcurrencyVersioned
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid? BrandId { get; set; }
    public required string ModelCode { get; set; }
    public required string ModelCodeKey { get; set; }
    public required string Title { get; set; }
    public string? TitleColor { get; set; }
    public required string Description { get; set; }
    public Guid? CategoryId { get; set; }
    public decimal? VatRate { get; set; }
    public string? VatInclusion { get; set; }
    public int? WarrantyMonths { get; set; }
    public int? DeliveryDays { get; set; }
    public DateTimeOffset? FieldsSavedAt { get; set; }
    // When the editor last wrote the model's category attributes (product_model_attributes); null: they are the cards'
    // majority set (ProductModelSavedValues.RecomputeUnsavedAttributesAsync), not yet saved from the editor.
    public DateTimeOffset? AttributesSavedAt { get; set; }
    // KATALOG-14 (expand): the model's desi (owner, 11 Nov 2026: "desi marka ortak"), the value most of its variants hold
    // (on a tie the oldest card's, KATALOG-14 phase D5b); null while no variant holds one. Written through by ProductModelValues
    // after every save that changes a variant's desi; the variants keep their own (every reader still reads them).
    public decimal? Desi { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public long Version { get; set; } = 1;
}

// KATALOG-13 (expand): the model's size-chart measurements, the set most of its colour cards hold (on a tie the oldest
// card's). A colour card without measurements of its own reads these in the editor; the per-card charts
// (product_size_charts) stay as they are and remain what the marketplaces' chart pictures come from.
public sealed class ProductModelSizeChart
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ModelId { get; set; }
    public string? MeasurementsJson { get; set; }
    // KATALOG-13 / KATALOG-14 phase D4: the model's size-chart picture, the one every colour without a chart of its own
    // sends (SizeChartPlacement.ModelAssetIdAsync); null until the deploy backfill or a chart write sets it.
    public Guid? FileAssetId { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

// The model's shared category attributes (Model Kaydı Faz 2): the card-level set every colour card holds, less the colour
// attributes (Renk, Web Color), which stay on each card. Written through from the editor save that writes them to every
// card; the cards keep their own rows (every reader still reads them).
public sealed class ProductModelAttribute
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ModelId { get; set; }
    public Guid AttributeId { get; set; }
    public Guid? ValueId { get; set; }
    public string? TextValue { get; set; }
    public decimal? NumberValue { get; set; }
    public bool? BooleanValue { get; set; }
    public int SortOrder { get; set; }
}

public sealed class Category : IConcurrencyVersioned
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid? ParentId { get; set; }
    public required string Name { get; set; }
    public required string NormalizedName { get; set; }
    public required string Path { get; set; }
    public int Depth { get; set; }
    public bool IsLeaf { get; set; } = true;
    public bool IsActive { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public long Version { get; set; } = 1;
}

public sealed class Brand : IConcurrencyVersioned
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public required string Name { get; set; }
    public required string NormalizedName { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public long Version { get; set; } = 1;
}

public sealed class AttributeDefinition : IConcurrencyVersioned
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public required string Code { get; set; }
    public required string Name { get; set; }
    public AttributeDataType DataType { get; set; }
    public string? SelectionMode { get; set; }
    public string? Unit { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public long Version { get; set; } = 1;
}

public sealed class AttributeValue : IConcurrencyVersioned
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid AttributeId { get; set; }
    public required string Value { get; set; }
    public required string NormalizedValue { get; set; }
    public int SortOrder { get; set; }
    public bool IsActive { get; set; } = true;
    public long Version { get; set; } = 1;
}

public sealed class CategoryAttributeRequirement : IConcurrencyVersioned
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid CategoryId { get; set; }
    public Guid AttributeId { get; set; }
    public bool IsRequired { get; set; }
    public bool AllowsCustomValue { get; set; }
    public bool IsPanelScoped { get; set; }
    public string Role { get; set; } = "ATTRIBUTE";
    public int DisplayOrder { get; set; }
    public long Version { get; set; } = 1;
}

public sealed class ProductAttributeAssignment : IConcurrencyVersioned
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ProductId { get; set; }
    public Guid? VariantId { get; set; }
    public Guid AttributeId { get; set; }
    public Guid? ValueId { get; set; }
    public string? TextValue { get; set; }
    public decimal? NumberValue { get; set; }
    public bool? BooleanValue { get; set; }
    public int SortOrder { get; set; }
    public long Version { get; set; } = 1;
}

public sealed class ProductVariant : IConcurrencyVersioned
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ProductId { get; set; }
    public int SortOrder { get; set; }
    public required string Sku { get; set; }
    public required string SkuNormalized { get; set; }
    public string? Barcode { get; set; }
    public string? BarcodeNormalized { get; set; }
    public string? ModelCode { get; set; }
    public required string OptionSignature { get; set; }
    public ProductStatus Status { get; set; } = ProductStatus.Active;
    public decimal? Weight { get; set; }
    public decimal? Width { get; set; }
    public decimal? Height { get; set; }
    public decimal? Length { get; set; }
    // KATALOG-14 D5 step C: the desi is the model's (catalog.product_models.Desi). This is only the desi a new variant is
    // created with (what it brings to its model, ModelMirror); it is not mapped (a loaded variant holds none). Never read
    // directly (private getter; DesiOf is the one reader). A save gives a variant's model a desi through
    // AppDbContext.GiveModelDesi; every reader reads EffectiveCatalog (CatalogVariant).
    public decimal? Desi { private get; init; }

    public static decimal? DesiOf(ProductVariant variant) => variant.Desi;

    public decimal? CostPrice { get; set; }
    public decimal? DefaultListPrice { get; set; }
    public decimal? DefaultSalePrice { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public long Version { get; set; } = 1;
}

// A variant as every reader sees it (EffectiveCatalog): its own columns and its model's desi. Never tracked, never saved.
public sealed class CatalogVariant : IConcurrencyVersioned
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ProductId { get; set; }
    public int SortOrder { get; set; }
    public required string Sku { get; set; }
    public required string SkuNormalized { get; set; }
    public string? Barcode { get; set; }
    public string? BarcodeNormalized { get; set; }
    public string? ModelCode { get; set; }
    public required string OptionSignature { get; set; }
    public ProductStatus Status { get; set; } = ProductStatus.Active;
    public decimal? Weight { get; set; }
    public decimal? Width { get; set; }
    public decimal? Height { get; set; }
    public decimal? Length { get; set; }
    public decimal? Desi { get; set; }
    public decimal? CostPrice { get; set; }
    public decimal? DefaultListPrice { get; set; }
    public decimal? DefaultSalePrice { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public long Version { get; set; } = 1;
}

public sealed class ProductOption
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ProductId { get; set; }
    public required string Label { get; set; }
    public required string NormalizedKey { get; set; }
    public int SortOrder { get; set; }
}

public sealed class ProductOptionValue
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid OptionId { get; set; }
    public required string Label { get; set; }
    public required string NormalizedKey { get; set; }
    public int SortOrder { get; set; }
}

public sealed class VariantOptionValue
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid VariantId { get; set; }
    public Guid OptionId { get; set; }
    public Guid OptionValueId { get; set; }
}

public sealed class ProductMedia
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ProductId { get; set; }
    // The model the picture belongs to (Model Kaydı Faz 2): its card's model, kept equal to products.FamilyId by
    // ProductModelLinks (after each save and reconcile); null for a card without a model. ProductId stays the card the
    // picture was uploaded on (read compatibility); the colour assignment stays VariantId.
    public Guid? FamilyId { get; set; }
    public Guid? VariantId { get; set; }
    public Guid FileAssetId { get; set; }
    public required string MediaRole { get; set; }
    public int SortOrder { get; set; }
    public string? AltText { get; set; }
    public required string Status { get; set; }
}

public sealed class PlatformConnection : IConcurrencyVersioned
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid PublicId { get; set; }
    public required string PlatformCode { get; set; }
    public required string Environment { get; set; }
    public required string DisplayName { get; set; }
    public required string ExternalStoreId { get; set; }
    public required string Status { get; set; }
    public required string ApiVersion { get; set; }
    public string SettingsJson { get; set; } = "{}";
    public DateTimeOffset? LastTestedAt { get; set; }
    public DateTimeOffset? LastSuccessAt { get; set; }
    public string? LastErrorCode { get; set; }
    // The adapter's error class of LastErrorCode (AdapterErrorClass name: RateLimit, Remote5xx, Authentication, ...), so
    // the automatic retest decides by the kind of failure, not by the code's spelling. Null for an older row or a code
    // the panel set itself.
    public string? LastErrorClass { get; set; }
    // When the connection was last disabled (or hidden); re-enabling it needs
    // a successful connection test newer than this.
    public DateTimeOffset? DisabledAt { get; set; }
    // The status this connection had when its tenant was closed and it went passive with it (TenantLifecycleService); null for any other.
    public string? StatusBeforeTenantClose { get; set; }
    // Where the reopening of its tenant stands for this connection (ReopenStates); null once it is over, and for any other connection.
    public string? ReopenState { get; set; }
    // When the store first opened here (until then: when it was added); null for a store connected before 31 Dec 2026. An order placed before it and already shipped then takes
    // nothing from the panel's stock (NewStoreOrderPolicy).
    public DateTimeOffset? ConnectedAt { get; set; }
    // The connection opens by itself with its next passed test (ConnectionOpeningStates); null: it is open, or only its owner opens it.
    public string? OpeningState { get; set; }
    // A new store's automatic price and stock sending comes on, and what its first send waits for (FirstSendStates); null: nothing waits.
    public string? FirstSendState { get; set; }
    // When the first send starts, once it waits for nothing but its owner's look (FirstSendStates.Scheduled); null there: its owner starts it.
    public DateTimeOffset? FirstSendAt { get; set; }
    public long Version { get; set; } = 1;
}

public sealed class ReferenceSnapshot
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ConnectionId { get; set; }
    public required string ResourceType { get; set; }
    public string ScopeExternalId { get; set; } = "";
    public required string SourceVersion { get; set; }
    public required string ContentHash { get; set; }
    public Guid? AssetId { get; set; }
    public DateTimeOffset FetchedAt { get; set; }
    public bool IsCurrent { get; set; }
    public int ItemCount { get; set; }
}

public sealed class ReferenceItem
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ConnectionId { get; set; }
    public Guid SnapshotId { get; set; }
    public required string ResourceType { get; set; }
    public required string ExternalId { get; set; }
    public string? ParentExternalId { get; set; }
    public required string Name { get; set; }
    public required string NormalizedName { get; set; }
    public required string Path { get; set; }
    public int Depth { get; set; }
    public bool IsLeaf { get; set; }
    public bool IsActive { get; set; }
    public bool? IsRequired { get; set; }
    public bool? AllowsCustomValue { get; set; }
    public bool? AllowsMultipleValues { get; set; }
    public required string PayloadHash { get; set; }
    public int? SortOrder { get; set; }
}

// ARC-010 phase 4 (D4): one entry of a connection's reference list as the readers see it, read only. A connection snapshot whose
// marketplace list the shared reference store holds (same key, ContentHash and count) is read from the shared list; any other
// list (Shopify's own types, a kept RETIRED- list, a list the store does not hold) from the connection's own rows. The columns are
// ReferenceItem's; an entry read from the shared list carries its connection's ids and a stable Id of its own
// (ReferenceEntries.cs).
public sealed class ReferenceListEntry
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ConnectionId { get; set; }
    public Guid SnapshotId { get; set; }
    public required string ResourceType { get; set; }
    public required string ExternalId { get; set; }
    public string? ParentExternalId { get; set; }
    public required string Name { get; set; }
    public required string NormalizedName { get; set; }
    public required string Path { get; set; }
    public int Depth { get; set; }
    public bool IsLeaf { get; set; }
    public bool IsActive { get; set; }
    public bool? IsRequired { get; set; }
    public bool? AllowsCustomValue { get; set; }
    public bool? AllowsMultipleValues { get; set; }
    public required string PayloadHash { get; set; }
    public int? SortOrder { get; set; }
    // The entry's snapshot as a reader filters it (its scope, whether it is current, when it was read): a filter on these narrows the
    // snapshots before any entry is read (the composers' offered-value check).
    public string SnapshotScopeExternalId { get; set; } = "";
    public bool SnapshotIsCurrent { get; set; }
    public DateTimeOffset SnapshotFetchedAt { get; set; }
}

public abstract class CatalogMapping : IConcurrencyVersioned
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ConnectionId { get; set; }
    public Guid SnapshotId { get; set; }
    public Guid LocalId { get; set; }
    public string ScopeExternalId { get; set; } = "";
    public required string ExternalId { get; set; }
    public required string Status { get; set; }
    public DateTimeOffset? VerifiedAt { get; set; }
    public long Version { get; set; } = 1;
}

public sealed class CategoryMapping : CatalogMapping;
public sealed class BrandMapping : CatalogMapping
{
    // MANUAL: saved by a user (mapping page or brand backup); IMPORT: written by a product import that met the brand
    // (owner decision 12 Nov 2026, MarketplaceJobProcessor.ImportBrandId).
    public string Source { get; set; } = MappingSources.Manual;
}
public sealed class AttributeMapping : CatalogMapping
{
    // MANUAL: saved by a user (and every import-made mapping written before 17 Dec 2026); TEMPLATE: filled from the
    // connection-wide template; IMPORT: opened by a catalog import (CatalogAttributeService.EnsureAttributeMappingAsync).
    public string Source { get; set; } = MappingSources.Manual;
}

public sealed class AttributeValueMapping : CatalogMapping
{
    public string Source { get; set; } = MappingSources.Manual;
}

public static class MappingSources
{
    public const string Manual = "MANUAL";
    public const string Template = "TEMPLATE";
    public const string Import = "IMPORT";
}

// Connection-wide decision behind the category-scoped attribute mappings: marketplace attribute
// ExternalAttributeId (e.g. Trendyol "Renk" 47) is panel attribute LocalAttributeId. Trendyol keeps
// attribute ids stable across categories, so one decision serves every category that lists it.
public sealed class AttributeMappingTemplate : IConcurrencyVersioned
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ConnectionId { get; set; }
    public required string ExternalAttributeId { get; set; }
    public Guid LocalAttributeId { get; set; }
    public string Role { get; set; } = "ATTRIBUTE";
    public DateTimeOffset UpdatedAt { get; set; }
    public long Version { get; set; } = 1;
}

// A fixed value a connection sends for a marketplace attribute whenever the product has none, e.g.
// Trendyol "Menşei" = TR or "Yaş Grubu" = Yetişkin. ExternalValueId for list attributes,
// CustomValue for free-text ones. Product values always win over the default.
public sealed class ConnectionAttributeDefault : IConcurrencyVersioned
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ConnectionId { get; set; }
    public required string ExternalAttributeId { get; set; }
    public required string AttributeName { get; set; }
    public string? ExternalValueId { get; set; }
    public string? ValueName { get; set; }
    public string? CustomValue { get; set; }
    // Instead of a fixed value, a field of the product itself (ProductFieldSources: MODEL_CODE, SKU, BARCODE, TITLE).
    public string? SourceField { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public long Version { get; set; } = 1;
}

// A mapping the user removed from one category: the template fill must not bring it back there.
// Kind is ATTRIBUTE (scope = category, LocalId = panel attribute) or VALUE (scope =
// "{category}/{attribute}", LocalId = panel value). Saving that mapping again clears it.
public sealed class MappingTemplateDismissal
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ConnectionId { get; set; }
    public required string Kind { get; set; }
    public required string ScopeExternalId { get; set; }
    public Guid LocalId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

// Connection-wide value decision: in marketplace attribute ExternalAttributeId, panel value
// LocalValueId is marketplace value ExternalValueId (e.g. Renk 47 / Siyah -> 1001).
public sealed class AttributeValueMappingTemplate : IConcurrencyVersioned
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ConnectionId { get; set; }
    public required string ExternalAttributeId { get; set; }
    public Guid LocalValueId { get; set; }
    public required string ExternalValueId { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public long Version { get; set; } = 1;
}

public sealed class MarketplaceProductLink : IConcurrencyVersioned
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ConnectionId { get; set; }
    public Guid ProductId { get; set; }
    public required string ExternalId { get; set; }
    // The code the marketplace keeps the product by when ExternalId is its numeric id: PTT AVM's product barcode
    // (the model code of a product with variants, the product's own code otherwise), which price and stock go by.
    public string? ExternalCode { get; set; }
    public string? LastImportedPayloadHash { get; set; }
    public long LastImportedProductVersion { get; set; }
    public long LastPublishedProductVersion { get; set; }
    public DateTimeOffset? LastImportedAt { get; set; }
    public DateTimeOffset? LastPublishedAt { get; set; }
    public string SyncStatus { get; set; } = "SYNCED";
    public string? DirtyFieldsJson { get; set; }
    public string? LastError { get; set; }
    public long Version { get; set; } = 1;
}

// A model's own listing on one marketplace connection (MODEL-KAYDI-PLANI Faz 2): Shopify keeps a model with every colour
// as one product, which no colour card's product link can hold. Written from what an import or match read (never sent
// to the marketplace); the card and variant links stay as they are.
public sealed class MarketplaceModelLink : IConcurrencyVersioned
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ConnectionId { get; set; }
    public Guid ModelId { get; set; }
    public required string ExternalId { get; set; }
    // The code the marketplace keeps the listing by beside its id: PTT AVM the product barcode (often, not always, the
    // model code), Pazarama the groupCode. Null where the id is the code.
    public string? ExternalCode { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? LastSeenAt { get; set; }
    public long Version { get; set; } = 1;
}

// The marketplace values of one listed variant the panel last knew (catalog.marketplace_known_listing_values), for the
// "Platformlarda Güncelle" summary: per field the value, where it came from (IMPORT: a product read of the marketplace
// carried it; SENT: the marketplace accepted an update carrying it) and when (the read, or the acceptance). A null value
// is not known: never read, the read did not carry it, or a send left it unclear. Data, not a setting: it goes with the
// variant, the connection data and every reset that removes listing links.
public sealed class MarketplaceKnownListingValue : IConcurrencyVersioned
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ConnectionId { get; set; }
    public Guid VariantId { get; set; }
    public string? Title { get; set; }
    public string? TitleSource { get; set; }
    public DateTimeOffset? TitleReadAt { get; set; }
    public string? Description { get; set; }
    public string? DescriptionSource { get; set; }
    public DateTimeOffset? DescriptionReadAt { get; set; }
    public decimal? Desi { get; set; }
    public string? DesiSource { get; set; }
    public DateTimeOffset? DesiReadAt { get; set; }
    public long Version { get; set; } = 1;
}

public sealed class MarketplaceVariantLink : IConcurrencyVersioned
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ConnectionId { get; set; }
    public Guid VariantId { get; set; }
    public required string ExternalId { get; set; }
    // The barcode and stock code the marketplace holds for the variant, as its last import read them. They may
    // differ from the panel's: writes address the marketplace by its own codes.
    public string? ExternalBarcode { get; set; }
    public string? ExternalSku { get; set; }
    // PttAVM's own colour and size of a variant linked by its barcode, where they differ from the panel's ("Renk: Lacivert |
    // Beden: XL"): PttAVM names a variant only by them, so its sends carry these. Null: the panel's names are used.
    public string? ExternalOptionSignature { get; set; }
    // Whether the code still holds at the marketplace, from signals the panel already gets: the last product import
    // that saw it, a full scan that no longer did (NOT_FOUND) or a price/stock push refused for an unknown code
    // (REJECTED). Null status is healthy; a link never seen is unverified (see MarketplaceVariantLinkHealth).
    public DateTimeOffset? LastSeenAt { get; set; }
    public string? HealthStatus { get; set; }
    public string? HealthReason { get; set; }
    public DateTimeOffset? HealthChangedAt { get; set; }
    // The last single-variant lookup at the marketplace (after a refused price/stock line or a verification scan that
    // missed the code) and what it answered (MarketplaceListingLookupOutcome); one lookup per variant every few hours.
    public DateTimeOffset? LastLookupAt { get; set; }
    public string? LastLookupOutcome { get; set; }
    // The marketplace keeps and ships the stock itself (n11depom: sender N11; Hepsiburada: isFulfilledByHB), so the
    // panel may send the price only. Null until an import read the field: an absent field says nothing.
    public bool? FulfilledByMarketplace { get; set; }
    // Whether the marketplace sells the listing now (ListingSaleState), beside its publication/approval state and
    // separate from it: price/stock eligibility never reads it. Written only by a catalog read that saw the code (the
    // nightly verification, a product import); null is unknown (never read, or the answer did not say).
    public string? SaleState { get; set; }
    public string? SaleStateReason { get; set; }
    public DateTimeOffset? SaleStateReadAt { get; set; }
    // What the owner last asked for this listing from the panel ("Satışa Aç / Kapat" on one marketplace: ON_SALE, OFF_SALE) and
    // when the marketplace took it. Never the shown state (SaleState is the marketplace's word alone): it keeps a listing the
    // owner closed from being opened by an update, and says that a request is still being checked (PanelSaleRequests).
    public string? PanelSaleRequest { get; set; }
    public DateTimeOffset? PanelSaleRequestedAt { get; set; }
    public long Version { get; set; } = 1;
}

public static class MarketplaceVariantLinkHealth
{
    public const string NotFound = "NOT_FOUND";
    public const string Rejected = "REJECTED";
    // One signal is never enough to call a link broken: the first full scan that misses it or the first refusal for
    // an unknown code only makes it SUSPECT (still shown as linked); the same signal again breaks it.
    public const string Suspect = "SUSPECT";
    // A code typed by hand that no import has read yet. Links an import made are never unverified.
    public const string Unverified = "UNVERIFIED";
    public const string NotFoundReason = "Art arda iki tam ürün taramasında pazaryerinde bulunamadı.";

    // KATALOG-10: written once as an expression; the products filter runs it in the database, the views compile it.
    public static readonly Expression<Func<string?, bool>> IsBrokenRule = healthStatus => healthStatus == NotFound || healthStatus == Rejected;
    private static readonly Func<string?, bool> IsBrokenCompiled = IsBrokenRule.Compile();
    public static bool IsBroken(string? healthStatus) => IsBrokenCompiled(healthStatus);

    public const string NotFoundByLookupReason = "Pazaryeri tekil sorguda bu kodu bulamadı.";
    public const string MissedByScanReason = "Son tam ürün taramasında görülmedi.";
    public const string FirstLookupMissReason = "Pazaryeri tekil sorguda bu kodu bulamadı; ertesi gece yeniden sorulacak.";

    // Whether a price/stock send leaves the link out. A code the marketplace no longer knows (NOT_FOUND) gets nothing,
    // in a bulk send or one for the variant alone, so a deleted listing does not fail every stock change; it is sent
    // again once a scan or lookup sees it. A twice-refused code (REJECTED) stays out of bulk sends only.
    public static bool SkipsPush(string? healthStatus, bool variantScoped) =>
        healthStatus is NotFound or ListingPending or Unlinked || !variantScoped && healthStatus == Rejected;

    // The owner removed the link ("Eşleştirmeyi Kaldır", 3 Dec 2026). The row stays, so no send falls back to the listing's
    // barcode, but no path writes to the variant on this marketplace (SkipsPush, a variant-scoped send included) and no
    // read, scan, lookup or refusal changes it (MarkSeen keeps it). Only the owner's own action opens it again:
    // "Eşleştirmeyi Geri Al" (the previous state comes back) or the code saved again in the product editor. Yayınla does not: it counts
    // the variant as there already (PublicationUnsentVariants) and sends nothing for it.
    public const string Unlinked = "UNLINKED";
    public const string UnlinkedReasonPrefix = "Eşleştirme sahibin isteğiyle kaldırıldı; bu varyanta otomatik gönderim yapılmaz. Önceki durum: ";

    // Cut by "Eşleştirmeyi Dene" because the marketplace answered that it does not hold the code (owner, 25 Dec 2026), not by the owner's
    // "Bağlantıyı Kopar". It gets no sends either, but it stays a lost link: the press asks about it again, the night's run too, and a read
    // that sees the code there heals it (MarkSeen), as it heals NOT_FOUND. What the owner cut himself is left alone by all of them.
    public const string UnlinkedByLookupReasonPrefix = "Eşleştirme denemesinde pazaryerinde bulunamadı, bağlantı koparıldı; bu varyanta otomatik gönderim yapılmaz. Önceki durum: ";
    public static readonly Expression<Func<MarketplaceVariantLink, bool>> CutByLookupRule = link =>
        link.HealthStatus == Unlinked && link.HealthReason != null && link.HealthReason.StartsWith(UnlinkedByLookupReasonPrefix);
    public static bool IsCutByLookup(string? healthStatus, string? reason) =>
        healthStatus == Unlinked && reason?.StartsWith(UnlinkedByLookupReasonPrefix, StringComparison.Ordinal) == true;

    // The state "Eşleştirmeyi Geri Al" brings back (kept at the end of either reason); NOT_FOUND when it cannot be read.
    public static string UnlinkedPrevious(string? reason) =>
        reason is UnlinkedReasonPrefix + Rejected or UnlinkedByLookupReasonPrefix + Rejected ? Rejected : NotFound;

    // A Hepsiburada product the approval check took as matched (its import line MATCHED, or the documented "Can not update
    // product in matched or in catalog progress status") whose listing the listing service has not shown yet: the code
    // exists, the listing to sell on does not yet (live 1 Dec 2026: RYP003T04/11/12 refused as ListingNotFound four minutes
    // after the check). No price or stock goes until a listing read sees it (MarkSeen clears it); never broken, never
    // judged by a scan or a refusal meanwhile.
    public const string ListingPending = "LISTING_PENDING";
    public const string ListingPendingReason = "Hepsiburada onay bekliyor: ürün eşleşti, satış listesinde henüz görülmedi.";

    // A listing whose publication is still on its way (queued, sent, waiting for approval, being updated, archived or
    // unarchived, or waiting for a person) may not be on the marketplace's lists yet: no scan marks its code missing.
    public static readonly string[] PublicationInFlightStatuses =
    [
        "QUEUED", "UPDATE_QUEUED", "BATCH_SUBMITTED", "BATCH_IN_PROGRESS", "IMPORT_SUBMITTED", "IMPORT_IN_PROGRESS",
        "UPDATE_SUBMITTED", "UPDATE_UNAPPROVED_SUBMITTED", "UPDATE_CONTENT_SUBMITTED", "UPDATE_VARIANTS_SUBMITTED", "UPDATE_DELIVERY_SUBMITTED",
        "UPDATE_IN_PROGRESS", "SHOPIFY_SUBMITTED", "APPROVAL_PENDING", "APPROVAL_PARTIAL_PENDING",
        "MANUAL_REVIEW", "ARCHIVE_QUEUED", "ARCHIVE_BATCH_SUBMITTED", "ARCHIVE_RECONCILING", "UNARCHIVE_QUEUED",
        "UNARCHIVE_BATCH_SUBMITTED", "UNARCHIVE_RECONCILING",
        // L01-6: half way: the marketplace took the archive (or its undo) and is read back, some sizes of the card first; a
        // Shopify publication between its steps; a create whose answer is not known yet. IMPORT_ACCEPTED and CREATE_ACCEPTED are
        // left out on purpose: the listing read is what ends them (ApprovalCheckQueue).
        "ARCHIVE_ACCEPTED", "UNARCHIVE_ACCEPTED", "ARCHIVE_PARTIAL_PENDING", "SHOPIFY_IN_PROGRESS", "CREATE_RESULT_UNKNOWN"
    ];

    // A link written for a panel publication whose marketplace variant id is not known yet (Shopify answers the id
    // only when the publication is checked): it carries the listing's own codes and is never sent as a variant id.
    public const string ListingPlaceholderPrefix = "listing:";
    public static bool IsListingPlaceholder(string? externalId) => externalId?.StartsWith(ListingPlaceholderPrefix, StringComparison.Ordinal) == true;
    public static string? RemoteVariantId(string? externalId) => IsListingPlaceholder(externalId) ? null : externalId;

    // A link the marketplace's product listing showed again is healthy, whatever it was before; one the owner removed
    // (UNLINKED) stays removed unless the owner's own publication answered it (revive); one a lookup cut is healed like NOT_FOUND.
    public static void MarkSeen(MarketplaceVariantLink link, DateTimeOffset seenAt, bool revive = false)
    {
        link.LastSeenAt = seenAt;
        if (link.HealthStatus is null || link.HealthStatus == Unlinked && !revive && !IsCutByLookup(link.HealthStatus, link.HealthReason)) return;
        link.HealthStatus = null;
        link.HealthReason = null;
        link.HealthChangedAt = seenAt;
    }

    // A full scan that saw too few of the connection's healthy links is more likely a short or failed listing than
    // that many removed products: nothing is marked then.
    public static bool FullScanCanMarkMissing(int seenInScan, int healthyLinks) =>
        seenInScan > 0 && (healthyLinks == 0 || seenInScan * 2 >= healthyLinks);

    // Whether a refused price/stock line says the marketplace does not know the code at all. Only an unambiguous
    // "listing / SKU / barcode / product / variant not found" or "invalid SKU" counts: a refused price or stock value,
    // a rate limit, an attribute, category, brand, cargo or order problem never breaks a link.
    public static bool MeansUnknownCode(string? errorCode, string? message)
    {
        var text = Fold($"{errorCode} {message}");
        if (text.Length == 0) return false;
        if (UnrelatedSubjects.Any(subject => text.Contains(subject, StringComparison.Ordinal))) return false;
        return UnknownCodeMarkers.Any(marker => text.Contains(marker, StringComparison.Ordinal));
    }

    private static readonly string[] UnrelatedSubjects = ["ATTRIBUTE", "OZELLIK", "KATEGORI", "CATEGORY", "MARKA", "BRAND", "KARGO", "CARGO", "SIPARIS", "ORDER", "PAKET", "PACKAGE", "FIYAT", "PRICE", "STOK ADEDI", "QUANTITY"];
    private static readonly string[] UnknownCodeMarkers =
    [
        "LISTING NOT FOUND", "LISTING BULUNAMADI", "LISTING_NOT_FOUND", "LISTINGNOTFOUND",
        "SKU NOT FOUND", "SKU BULUNAMADI", "SKU_NOT_FOUND", "INVALID SKU", "INVALID_SKU", "GECERSIZ SKU",
        "MERCHANTSKU BULUNAMADI", "MERCHANT SKU BULUNAMADI", "MERCHANT SKU NOT FOUND", "HBSKU BULUNAMADI", "HEPSIBURADASKU BULUNAMADI",
        "BARCODE NOT FOUND", "BARKOD BULUNAMADI", "BARCODE_NOT_FOUND", "BARKODLU URUN BULUNAMADI",
        "PRODUCT NOT FOUND", "URUN BULUNAMADI", "PRODUCT_NOT_FOUND", "PRODUCTNOTFOUND", "MISMATCHINGSKUSSPECIFIED", "VARIANT NOT FOUND", "VARYANT BULUNAMADI", "VARIANT_NOT_FOUND",
        "URUN SISTEMDE BULUNAMADI", "TANIMLI URUN BULUNAMADI"
    ];

    private static string Fold(string value) => string.Join(' ', value.Trim().ToUpperInvariant()
        .Replace('İ', 'I').Replace('ı', 'I').Replace('Ş', 'S').Replace('ş', 'S').Replace('Ğ', 'G').Replace('ğ', 'G')
        .Replace('Ü', 'U').Replace('ü', 'U').Replace('Ö', 'O').Replace('ö', 'O').Replace('Ç', 'C').Replace('ç', 'C')
        .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}

// What a single-variant lookup at the marketplace answered. Only a well-formed successful answer that does not hold the
// variant is NOT_FOUND; an error, a timeout, an answer the filter may have ignored or a platform that cannot be asked
// is UNKNOWN and changes nothing.
public static class MarketplaceListingLookupOutcome
{
    public const string Found = "FOUND";
    public const string NotFound = "NOT_FOUND";
    public const string Unknown = "UNKNOWN";
    public const string Unsupported = "UNSUPPORTED";

    // A lookup that could not tell (UNKNOWN or UNSUPPORTED) leaves the two-scan rule to decide.
    public static bool Undecided(string? outcome) => outcome is Unknown or Unsupported;
}

public sealed class MarketplaceListingState : IConcurrencyVersioned
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ConnectionId { get; set; }
    public Guid VariantId { get; set; }
    public required string DesiredStatus { get; set; }
    public required string ActualStatus { get; set; }
    public string? LastRejectionCode { get; set; }
    public string? PayloadHash { get; set; }
    public long Version { get; set; } = 1;
}

public sealed class ChannelListingProfile : IConcurrencyVersioned
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ConnectionId { get; set; }
    public Guid ProductId { get; set; }
    public string? TitleOverride { get; set; }
    public string? DescriptionOverride { get; set; }
    public string? ExternalCategoryId { get; set; }
    public string? ExternalBrandId { get; set; }
    public int? DeliveryTimeDays { get; set; }
    // CargoProfile and PackageContent are unused: nothing reads or writes them; the columns stay.
    public string? CargoProfile { get; set; }
    public string? Origin { get; set; }
    public string? Warranty { get; set; }
    public string? PackageContent { get; set; }
    public decimal? VatOverride { get; set; }
    public bool Enabled { get; set; }
    public required string DesiredStatus { get; set; }
    public required string ActualStatus { get; set; }
    public string? LastRejectionCode { get; set; }
    // Who made the profile: null is the panel (Yayınla, the listing profile form); MARKETPLACE_IMPORT is a product the
    // panel matched to a listing read from the marketplace (ImportedListingProfiles). Such a profile carries no override:
    // the card and its verified mappings stay the source of every update.
    public string? Source { get; set; }
    // The fields the marketplace's own catalog list last showed on this card (CardAttributeReads; Trendyol's approved list),
    // as [{"id","valueId"}] (valueId null for a free-text value), and when it was read. Null: never read. Written by the reads
    // alone (an ExecuteUpdate that leaves Version as it is), never by the panel: an unchanged list moves only the read time.
    public string? RemoteAttributesJson { get; set; }
    public DateTimeOffset? RemoteAttributesReadAt { get; set; }
    public long Version { get; set; } = 1;
}

public static class ChannelListingProfileSource
{
    public const string MarketplaceImport = "MARKETPLACE_IMPORT";
}

public sealed class ChannelListingVariant
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ProfileId { get; set; }
    public Guid VariantId { get; set; }
    public string? ExternalSku { get; set; }
    public string? ExternalBarcode { get; set; }
    public required string DesiredStatus { get; set; }
    public required string ActualStatus { get; set; }
    public string? RejectionCode { get; set; }
}
