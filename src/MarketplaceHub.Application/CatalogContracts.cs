namespace MarketplaceHub.Application;

public sealed record ServiceError(string Code, string Message, int Status, IReadOnlyDictionary<string, string[]>? FieldErrors = null);
public sealed record ServiceResult<T>(T? Value, ServiceError? Error)
{
    public bool Succeeded => Error is null;
    public static ServiceResult<T> Ok(T value) => new(value, null);
    public static ServiceResult<T> Fail(string code, string message, int status, IReadOnlyDictionary<string, string[]>? fields = null) => new(default, new(code, message, status, fields));
}

// SupportedFilters names the optional filters the endpoint applies itself, so a client can stop filtering locally.
public sealed record PageResult<T>(IReadOnlyList<T> Items, string? NextCursor, bool HasMore, int? TotalCount = null, IReadOnlyList<string>? SupportedFilters = null);
public sealed record CategoryView(Guid Id, Guid? ParentId, string Name, string Path, int Depth, bool IsLeaf, bool IsActive, long Version);
public sealed record BrandView(Guid Id, string Name, bool IsActive, long Version);
public sealed record AttributeValueView(Guid Id, string Value, int SortOrder, bool IsActive);
public sealed record AttributeView(Guid Id, string Code, string Name, string DataType, string? SelectionMode, string? Unit, bool IsActive, long Version, IReadOnlyList<AttributeValueView> Values, IReadOnlyList<string>? Roles = null);
public sealed record ProductVariantView(
    Guid Id,
    string Sku,
    string? Barcode,
    string? ModelCode,
    string OptionSignature,
    string Status,
    long Version,
    decimal? Weight = null,
    decimal? Width = null,
    decimal? Height = null,
    decimal? Length = null,
    decimal? Desi = null,
    decimal? CostPrice = null,
    decimal OnHand = 0,
    decimal Available = 0,
    long? InventoryVersion = null,
    Guid? OfferId = null,
    decimal? ListPrice = null,
    decimal? SalePrice = null,
    string? Currency = null,
    string? OfferStatus = null,
    long? PriceVersion = null,
    long? OfferVersion = null,
    decimal? VatRate = null,
    string? VatInclusion = null,
    string? RoundingMode = null,
    decimal? SafetyStock = null,
    IReadOnlyList<string>? MediaUrls = null,
    IReadOnlyDictionary<string, string>? Options = null,
    IReadOnlyList<ProductVariantPlatformStatusView>? PlatformStatuses = null,
    decimal? DefaultListPrice = null,
    decimal? DefaultSalePrice = null,
    IReadOnlyList<ProductAttributeAssignmentView>? Attributes = null,
    // The product card the variant belongs to (a family view lists every colour card's variants).
    Guid? ProductId = null);
public sealed record ProductAttributeAssignmentView(Guid AttributeId, Guid? ValueId, string? TextValue, decimal? NumberValue, bool? BooleanValue, int SortOrder);
public sealed record ProductOptionValueView(Guid Id, string Label);
public sealed record ProductOptionView(Guid Id, string Label, IReadOnlyList<ProductOptionValueView> Values);
public sealed record ProductVariantPlatformStatusView(
    string Platform,
    string PlatformCode,
    bool IsLinked,
    string Status = "UNLINKED",
    Guid? ConnectionId = null,
    Guid? OfferId = null,
    decimal? ListPrice = null,
    decimal? SalePrice = null,
    string? Currency = null,
    decimal? VatRate = null,
    string? VatInclusion = null,
    string? RoundingMode = null,
    decimal? SafetyStock = null,
    long? OfferVersion = null,
    // Present at the marketplace: a variant link, or a LIVE listing of the panel's own send (a family send lists colour
    // cards that get no link of their own), unless the link is broken (IsMissing). IsLinked also counts a variant only
    // queued for publication there, which may never have arrived.
    bool IsMatched = false,
    // The marketplace no longer knows the variant (its link is NOT_FOUND or REJECTED): it is neither matched nor live
    // there. Never set from a missing link or a SUSPECT/UNVERIFIED one.
    bool IsMissing = false,
    // The status of the variant's offer on this connection (ACTIVE / PASSIVE …), so an edit keeps it.
    string? OfferStatus = null,
    // The offer's stored "Özel Fiyat" choice: true follows the panel price, false keeps its own, null was never chosen
    // (the screens then read it from the prices).
    bool? FollowsPanelPrice = null,
    // Whether the marketplace sells the matched variant now (ListingSaleState ON_SALE / OFF_SALE, null unknown) and,
    // when closed, the reason it named. Beside Status, never part of it.
    string? SaleState = null,
    string? SaleStateReason = null,
    // The variant's own listing state on this connection (catalog.channel_listing_variants: LIVE, REJECTED,
    // APPROVAL_PENDING, UNKNOWN …), null when it has no listing there; and why the marketplace refused it, only while
    // that state is REJECTED (null when no reason was given). The editor's variant status light reads these.
    string? ListingStatus = null,
    string? RejectionReason = null,
    // The own price the product file left waiting while Özel Fiyat is off (ChannelOffer.OwnSalePrice): what turning it on offers.
    decimal? OwnListPrice = null,
    decimal? OwnSalePrice = null);
public sealed record ProductPlatformStatusView(
    string Platform,
    string Status,
    int MatchedVariantCount = 0,
    int VariantCount = 0,
    bool IsChecking = false,
    string PlatformCode = PlatformCodes.Trendyol,
    // Variants the marketplace no longer knows (link NOT_FOUND or REJECTED); they are not in MatchedVariantCount.
    int MissingVariantCount = 0,
    // Matched variants the marketplace says are on sale / closed to sale; the rest of the matched ones are unknown.
    // OffSaleStockZeroVariantCount: those of the closed ones whose only named reason is a stock of 0.
    // OffSaleReasonCounts: the closed ones beyond a stock of 0 (ListingSaleState.ClosedBeyondStock) by the reason the
    // marketplace named; those closed without a named reason are OffSale - OffSaleStockZero - the sum of these. The
    // products list, the publish card and the Satışa Kapalı filter read the closures through this one rule.
    int OnSaleVariantCount = 0,
    int OffSaleVariantCount = 0,
    int OffSaleStockZeroVariantCount = 0,
    IReadOnlyDictionary<string, int>? OffSaleReasonCounts = null,
    // Why the marketplace refused the card (the profile's last rejection, as the marketplace wrote it), only while its
    // status is a marketplace refusal (REJECTED, PARTIAL_REJECTED); null when none was given.
    string? RejectionReason = null,
    // Variants whose listing there the marketplace refused (REJECTED) or still reviews (APPROVAL_PENDING): in neither
    // MatchedVariantCount nor MissingVariantCount.
    int RejectedVariantCount = 0,
    int PendingVariantCount = 0)
{
    // While the card's product update is on its way (its profile UPDATE_QUEUED, UPDATE_*_SUBMITTED or
    // UPDATE_IN_PROGRESS): the refused variants sent again ("Onaya Gönderildi", not in RejectedVariantCount) and the
    // matched ones the update goes out for ("Güncelleniyor", also in MatchedVariantCount).
    public int ResubmittedVariantCount { get; init; }
    public int UpdatingVariantCount { get; init; }
    // Linked variants whose listing waits for a person (MANUAL_REVIEW): not in MatchedVariantCount ("İncelemede").
    public int ReviewVariantCount { get; init; }
    // Matched variants of unknown sale state whose marketplace named why (ListingSaleState.ListedActive: Shopify lists the product
    // ACTIVE but its Online Store publication does not show it). Still unknown, never counted as on sale or closed; the list mark says
    // so instead of "henüz bildirmedi". Null (left out of the answer) when there are none.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? ListedActiveVariantCount { get; init; }
    // Variants whose link the owner cut there ("Bağlantıyı Kopar", UNLINKED): neither matched nor missing, sent nothing until
    // "Bağlantıyı Geri Al". Null (left out of the answer) when there are none.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? UnlinkedVariantCount { get; init; }
    // Of those the ones "Eşleştirmeyi Dene" cut because the marketplace did not hold them: it may ask about them again.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? UnlinkedByLookupVariantCount { get; init; }
    // The owner's last "Satışa Aç / Kapat" here while the marketplace's list does not show it (PanelSaleRequests); null when he
    // asked for nothing or the list shows what he asked.
    public PlatformSaleRequestView? SaleRequest { get; init; }
}
// Request: ON_SALE or OFF_SALE. Outcome: CHECKING (not read since), DIFFERENT (the list still shows the other state) or
// UNREPORTED (the list does not say). Never a state of its own: the counts above are what the marketplace lists.
public sealed record PlatformSaleRequestView(string Request, DateTimeOffset RequestedAt, string Outcome);
public sealed record ProductView(
    Guid Id,
    string Title,
    string Description,
    Guid? BrandId,
    Guid? CategoryId,
    string Status,
    DateTimeOffset UpdatedAt,
    long Version,
    IReadOnlyList<ProductVariantView> Variants,
    string? PrimaryImageUrl = null,
    decimal TotalStock = 0,
    decimal? StartingPrice = null,
    string Currency = "TRY",
    string? ModelCode = null,
    IReadOnlyList<string>? ActivePlatforms = null,
    IReadOnlyList<ProductAttributeAssignmentView>? Attributes = null,
    IReadOnlyList<ProductOptionView>? Options = null,
    IReadOnlyList<string>? MediaUrls = null,
    IReadOnlyList<string>? FamilyMediaUrls = null,
    IReadOnlyList<ProductPlatformStatusView>? PlatformStatuses = null,
    string? CategoryPath = null,
    IReadOnlyList<ProductFamilyMediaView>? FamilyMediaItems = null,
    bool HasCustomMediaOrder = false,
    decimal? DefaultListPrice = null,
    decimal? DefaultSalePrice = null,
    int? WarrantyMonths = null,
    Guid? TrendyolWebColorValueId = null,
    decimal? VatRate = null,
    string? VatInclusion = null,
    int? DeliveryDays = null)
{
    public IReadOnlyList<string>? FamilyOrderedMediaUrls { get; init; }
    // Every product card of the family (same brand and model code: one per colour), the opened one first.
    public IReadOnlyList<Guid>? FamilyProductIds { get; init; }
    // The Version of every card of FamilyProductIds as read (WEB-SAYFALAR-2): the editor sends them back with a save
    // (UpdateProductCommand.LoadedFamilyVersions), so a colour card changed meanwhile is not overwritten.
    public IReadOnlyDictionary<Guid, long>? FamilyVersions { get; init; }
    // The editor's read only: the model's variants in the row order the editor last saved (dragging a row writes it). A variant
    // added since by an import or a product file is not in it. Null when the editor never saved the model.
    public IReadOnlyList<Guid>? SavedVariantOrder { get; init; }
    // Every colour card's own pictures (gallery, variant pictures, size chart), oldest card first whichever was opened:
    // the editor writes each colour's pictures to its own card from these.
    public IReadOnlyList<ProductFamilyGalleryView>? FamilyGalleries { get; init; }
    // The card's picture marked as its size chart (Beden Tablosu); it is the last of MediaUrls and of every variant's.
    public string? SizeChartUrl { get; init; }
    // The products list only: the model's front picture, the first picture of the family gallery as the editor shows it
    // (never a size chart), the same on every card of the family. Null when the family has no such picture.
    public string? FamilyImageUrl { get; init; }
    // The products list only: the card's model family (ProductFamilyKeyPolicy.FamilyKey: brand + model code), so the
    // list groups cards and its bulk actions reach a family as the server does; another brand's cards stay apart.
    public string? FamilyKey { get; init; }
    // The products list only: the highest positive sale price over the card's variants (StartingPrice is the lowest), so the
    // list shows the model's price range; null when no variant has a price.
    public decimal? HighestPrice { get; init; }
    // The products list only: the tags of the card's model (product_model_tags), by name; null elsewhere and without one.
    public IReadOnlyList<ProductTagChipView>? Tags { get; init; }
}
public sealed record ProductFamilyGalleryView(Guid ProductId, IReadOnlyList<string> MediaUrls, IReadOnlyList<string> VariantMediaUrls, string? SizeChartUrl);
public sealed record ProductFamilyMediaView(string Url, IReadOnlyList<Guid> MediaIds, IReadOnlyList<string> SourceProductTitles);
public sealed record ProductSummaryView(
    int TotalCount,
    int ActiveCount,
    int OutOfStockCount,
    int LowStockCount,
    IReadOnlyList<string> Platforms,
    // Units on hand (MAIN) across every catalog product; a product below zero adds nothing.
    decimal TotalUnits = 0);
public sealed record ListingProfileView(Guid Id, Guid ProductId, Guid ConnectionId, string? TitleOverride, string? DescriptionOverride,
    string? ExternalCategoryId, string? ExternalBrandId, int? DeliveryTimeDays, bool Enabled, string DesiredStatus, string ActualStatus,
    long Version);
public sealed record PublicationLineView(Guid VariantId, string Sku, string? Barcode, string DesiredStatus, string ActualStatus, string? RejectionCode);
/// <summary>LeftOutValues: the optional field values the update went without for want of a current value mapping ("Ürün Detayı:
/// Yıkamalı"); the marketplace never got them, so nothing was deleted. A warning, never a failure.</summary>
/// <summary>Held: the picked fields that did not go because the marketplace takes them only with every required category attribute.</summary>
public sealed record ProductUpdateQueued(Guid JobId, IReadOnlyList<string> Notices, IReadOnlyList<ProductUpdateSkippedVariant> SkippedVariants, IReadOnlyList<string>? LeftOutValues = null,
    ProductUpdateHeld? Held = null);
/// <summary>The part of a queued update that stayed behind (an empty required attribute): why, naming the attribute, and its field codes.</summary>
public sealed record ProductUpdateHeld(string Message, IReadOnlyList<string> Fields)
{
    // The refusal a caller answers with when it cannot show what stayed behind; not part of the answer's shape.
    [System.Text.Json.Serialization.JsonIgnore] public string Code { get; init; } = "REQUIRED_ATTRIBUTE_MISSING";
}
/// <summary>A variant "Platformlarda Güncelle" left out of a card's update, with its options ("Lacivert / 2XL") and reason:
/// a Hepsiburada variant with no HB code link is not on Hepsiburada yet, so its card's other variants go without it.</summary>
public sealed record ProductUpdateSkippedVariant(string Sku, string? Options, string Code, string Message);

// A listing profile the panel made for a product matched to a marketplace listing (Source MARKETPLACE_IMPORT) carries no
// value of its own (owner decision 6 Nov 2026: the card wins). Where an update would take a field from the profile first,
// the card's value goes, and the owner is told so: one notice per field, naming the product, the marketplace, the field
// and the card value sent. A field the update sends that the card lacks too stops the update before anything is queued,
// asking the owner to fill it on the card (EmptyCardField).
//   Teslimat Süresi: Trendyol deliveryDuration, Hepsiburada DispatchTime, PTT AVM delivery (ProductPublicationComposer.DeliveryDays).
//   Garanti Süresi: Hepsiburada GarantiSuresi (HepsiburadaProductPublicationComposer). The editor stores the warranty's 0
//   as empty and the composer sends that 0, so an empty card warranty is the card's 0, never a stop.
public static class ImportedProfileCardFallbacks
{
    public const string EmptyCardFieldCode = "PRODUCT_CARD_FIELD_REQUIRED";

    // The stop for a field the update sends that neither the profile nor the card holds: "RYP003T – Trendyol: Teslimat
    // Süresi boş; ürün kartında doldurun." Null when nothing is missing.
    public static string? EmptyCardField(string? platformCode, string platformName, string productLabel, string? profileSource, int? profileDeliveryDays, int? cardDeliveryDays, IReadOnlyCollection<string>? fields)
    {
        if (!string.Equals(profileSource, MarketplaceHub.Domain.ChannelListingProfileSource.MarketplaceImport, StringComparison.Ordinal)) return null;
        var platform = platformCode?.Trim().ToUpperInvariant();
        var picked = fields?.Select(field => field?.Trim().ToUpperInvariant()).Where(field => !string.IsNullOrEmpty(field)).ToHashSet(StringComparer.Ordinal);
        var deliverySent = picked is null || picked.Contains(ProductUpdateFields.Delivery);
        if (platform is PlatformCodes.Trendyol or PlatformCodes.Hepsiburada or PlatformCodes.PttAvm && deliverySent && profileDeliveryDays is not > 0 && cardDeliveryDays is not > 0)
            return $"{productLabel} – {platformName}: Teslimat Süresi boş; ürün kartında doldurun.";
        return null;
    }

    public static IReadOnlyList<string> Notices(string? platformCode, string platformName, string productLabel, string? profileSource,
        int? profileDeliveryDays, string? profileWarranty, int? cardDeliveryDays, int? cardWarrantyMonths, IReadOnlyCollection<string>? fields, bool bulk = false)
    {
        if (!string.Equals(profileSource, MarketplaceHub.Domain.ChannelListingProfileSource.MarketplaceImport, StringComparison.Ordinal)) return [];
        var platform = platformCode?.Trim().ToUpperInvariant();
        var picked = fields?.Select(field => field?.Trim().ToUpperInvariant()).Where(field => !string.IsNullOrEmpty(field)).ToHashSet(StringComparer.Ordinal);
        bool Picked(string field) => picked is null || picked.Contains(field);
        var notices = new List<string>();
        // One sentence naming the marketplace inside it (no " · ": the bell cuts a message there; owner 18 Dec 2026).
        var prefix = $"{NoticeTurkish.Locative(platformName)} {productLabel} için pazaryerinden oluşturulan yayın profilinde";
        if (platform is PlatformCodes.Trendyol or PlatformCodes.Hepsiburada or PlatformCodes.PttAvm && Picked(ProductUpdateFields.Delivery) && profileDeliveryDays is not > 0 && cardDeliveryDays is > 0)
            notices.Add($"{prefix} Teslimat Süresi yok; ürün kartındaki {cardDeliveryDays} gün gönderildi.");
        // A narrow request (HepsiburadaNarrowContent) carries no warranty, so none is named.
        var narrow = ProductUpdateFields.Sections(fields, bulk).Value?.HepsiburadaNarrow is not null;
        var hepsiburadaPackage = !narrow && (picked is null
            || new[] { ProductUpdateFields.Title, ProductUpdateFields.Description, ProductUpdateFields.Images, ProductUpdateFields.Attributes,
                ProductUpdateFields.Warranty, ProductUpdateFields.Desi, ProductUpdateFields.VatRate }.Any(picked.Contains));
        // An empty card warranty is never sent (the composer refuses it as a missing Garanti Süresi): nothing to name.
        if (platform == PlatformCodes.Hepsiburada && hepsiburadaPackage && string.IsNullOrWhiteSpace(profileWarranty) && cardWarrantyMonths is int cardWarranty)
            notices.Add($"{prefix} Garanti Süresi yok; ürün kartındaki {cardWarranty} ay gönderildi.");
        return notices;
    }
}

public sealed record PublicationStatusView(Guid ProductId, Guid ConnectionId, Guid? ProfileId, string? DesiredStatus, string? ActualStatus, string? LastRejectionCode, Guid? LastJobId, string? LastJobStatus, IReadOnlyList<PublicationLineView> Lines,
    PublicationAttributeHistoryView? AttributeHistory = null);
/// <summary>Which marketplace fields a card may hold there (PublicationLeftOutHistory). Basis READ: the marketplace's own list read the
/// card within seven days (ReadAt); HeldFieldIds, the fields it showed plus those of the panel's sends since. Basis SENDS: no recent read;
/// Known when a send of the panel that carried the attribute list succeeded and the card did not come from the marketplace, HeldFieldIds the
/// fields any send carried. A value a send would leave out may be held there (and the send would delete it) unless Known and its field is
/// not among HeldFieldIds. OwnWebColors: the card's colours a send gives the marketplace's own Web Color where the panel has no match for
/// them (TrendyolOwnWebColors); null for none.</summary>
public sealed record PublicationAttributeHistoryView(bool Known, IReadOnlyList<string> HeldFieldIds, string Basis = PublicationAttributeHistoryBasis.Sends, DateTimeOffset? ReadAt = null,
    IReadOnlyList<string>? OwnWebColors = null);
public static class PublicationAttributeHistoryBasis
{
    public const string Read = "READ";
    public const string Sends = "SENDS";
}

public sealed record CreateCategoryCommand(string Name, Guid? ParentId);
public sealed record UpdateCategoryCommand(string Name, Guid? ParentId, bool IsActive);
public sealed record CreateBrandCommand(string Name);
public sealed record UpdateBrandCommand(string Name, bool IsActive);
public sealed record CreateAttributeValueCommand(string Value, int SortOrder);
public sealed record UpdateAttributeValueCommand(string Value, int SortOrder);
// Only the shown name changes; the attribute code (and every mapping that points at the attribute) stays.
public sealed record RenameAttributeCommand(string Name);
public sealed record ReorderAttributeValuesCommand(IReadOnlyList<Guid> ValueIds);
public sealed record CreateAttributeCommand(string Code, string Name, string DataType, string? SelectionMode, string? Unit, IReadOnlyList<CreateAttributeValueCommand> Values);
public sealed record AttributeRequirementCommand(Guid AttributeId, bool IsRequired, bool AllowsCustomValue, int DisplayOrder, string Role = "ATTRIBUTE");
public sealed record CategoryAttributeRequirementView(Guid AttributeId, bool IsRequired, bool AllowsCustomValue, int DisplayOrder, AttributeView Attribute, string Role = "ATTRIBUTE", bool IsWebColor = false);
public sealed record CreateVariantCommand(string Sku, string? Barcode, string? ModelCode, IReadOnlyDictionary<string, string>? Options = null,
    decimal? Weight = null, decimal? Width = null, decimal? Height = null, decimal? Length = null, decimal? Desi = null,
    IReadOnlyList<ProductAttributeCommand>? Attributes = null, int SortOrder = 0, decimal? CostPrice = null, decimal? DefaultListPrice = null,
    decimal? DefaultSalePrice = null, decimal? OnHand = null);
// OnHand: a new variant's opening stock, saved with the variant together with its opening stock ledger row (null or 0: none).
// CostPrice: null leaves the stored cost as it is. A sent cost carries LoadedCostPrice, the cost the editor was
// loaded with (null: it was empty); the update is refused when the stored cost is no longer that one (K2). Desi works
// the same way with LoadedDesi, since the products import writes desi too.
// LoadedVersion: the variant's version the editor loaded the row with. A row whose data the save would change is refused
// (409 VARIANT_CHANGED) when the variant moved on since, so a family save never writes a sibling colour card's older
// price, stock code or barcode over a newer one. Null (an older client) skips the check.
public sealed record UpdateVariantCommand(Guid Id, string Sku, string? Barcode, string? ModelCode, int SortOrder = 0, IReadOnlyDictionary<string,
    string>? Options = null, IReadOnlyList<ProductAttributeCommand>? Attributes = null, decimal? CostPrice = null, decimal? DefaultListPrice = null,
    decimal? DefaultSalePrice = null, decimal? LoadedCostPrice = null, decimal? Desi = null, decimal? LoadedDesi = null, long? LoadedVersion = null);
public sealed record ProductAttributeCommand(Guid AttributeId, Guid? ValueId, string? TextValue, decimal? NumberValue, bool? BooleanValue, int SortOrder);
public sealed record CreateProductCommand(string Title, string Description, Guid? BrandId, Guid? CategoryId,
    IReadOnlyList<CreateVariantCommand> Variants, IReadOnlyList<ProductAttributeCommand>? Attributes = null, string? Status = null,
    decimal? DefaultListPrice = null, decimal? DefaultSalePrice = null, int? WarrantyMonths = null, Guid? TrendyolWebColorValueId = null,
    decimal? VatRate = null, string? VatInclusion = null, int? DeliveryDays = null);
public sealed record BulkProductStatusCommand(IReadOnlyList<Guid> ProductIds, string Status);
// Toplu Satışa Aç (owner, 13 Nov 2026: "Eksik olanı atlasın, bildirsin"): the complete cards go on sale, a closed card
// missing a required field (ProductRequiredFields) is skipped and named with what it misses.
public sealed record BulkProductStatusResult(int UpdatedCount, IReadOnlyList<RequiredFieldsSkippedProduct> Skipped);
// A card a bulk opening left closed: its title, model code (first variant's, if any) and the labels of the fields it misses.
public sealed record RequiredFieldsSkippedProduct(Guid ProductId, string Title, string? ModelCode, IReadOnlyList<string> MissingFields);
public sealed record BulkProductDeleteCommand(IReadOnlyList<Guid> ProductIds);
// A catalog delete: the products removed and the publication or price/stock jobs still waiting for them, cancelled with
// them (nothing was sent for those yet). PendingJobCount is the same count before the delete, for its confirmation.
public sealed record ProductDeleteResult(int DeletedCount, int CancelledJobCount);
public sealed record ProductDeletePreview(int PendingJobCount);
// Toplu Değer Ata: one field (BulkProductFields) set to one value on every colour card and variant of the selected
// models. Only that field is written; nothing is sent to a marketplace. Overwrite (default false): a field that holds a value
// is left as it is and only the empty ones are filled (BulkProductFields.HasEmptyState); true writes over the held values.
public sealed record BulkProductFieldCommand(IReadOnlyList<Guid>? ProductIds, string? Field, string? Value, bool Overwrite = false);
// What a bulk field run would overwrite, for its confirmation (POST /products/bulk-field/preview; it changes nothing). Value is
// optional: without a readable one every model holding a value counts as overwritten.
public sealed record BulkProductFieldPreviewCommand(IReadOnlyList<Guid>? ProductIds, string? Field, string? Value);
// Models: the models of the selection. EmptyModels: those that hold nothing in the field (a run fills them either way).
// OverwriteModels: those holding a value other than the given one (a run with Overwrite writes over it; without it they are left).
public sealed record BulkProductFieldPreview(int Models, int EmptyModels, int OverwriteModels);
// Model: the model code (or the card's name when it has none) the line is about.
public sealed record BulkProductFieldFailure(string Model, string Message);
// Skipped: the closed cards Satış Durumu = Satışa Açık left for a missing required field (also named in Failures).
// ModelColours (KATALOG-14 phase D5b): the colour cards of the models a model field reached ("Model İçindeki N Renge Uygulandı").
// LeftFilledModels: models that held another value and were left because the run did not overwrite. OverwrittenModels: models
// whose held value the run wrote over.
public sealed record BulkProductFieldResult(int UpdatedCount, int UnchangedCount, int VariantCount, IReadOnlyList<BulkProductFieldFailure> Failures, IReadOnlyList<RequiredFieldsSkippedProduct>? Skipped = null, int ModelColours = 0,
    int LeftFilledModels = 0, int OverwrittenModels = 0);
// Variant ekleme append-only'dir: envanter veya dış listeye bağlı mevcut satış satırları sessizce silinmez.
// Product list "Platformlara Yayınla": every selected card to every selected marketplace. A new offer takes its VAT
// from the product model (KDV Oranı and KDV Dahil mi), never from a sibling offer or a store default: without it the card is
// refused (VAT_RATE_REQUIRED). VatRate is kept only so older callers still bind: the panel no longer sends it and it is ignored.
public sealed record BulkPublicationCommand(IReadOnlyList<Guid> ProductIds, IReadOnlyList<Guid> ConnectionIds, decimal? VatRate = null);
// Gap: the same reason as the publish window shows it (PublicationReadinessContracts.cs), with where to fix it.
public sealed record BulkPublicationFailure(Guid ProductId, string ProductTitle, Guid ConnectionId, string Code, string Message, PublicationGap? Gap = null);
// Jobs: what was queued, so the panel can follow each job to its result (owner, 7 Nov 2026).
public sealed record BulkPublicationJob(Guid ProductId, Guid ConnectionId, Guid JobId);
/// <summary>A variant Yayınla left out of a send that adds to a card already on the marketplace, with its reason.</summary>
public sealed record PublicationSkippedVariant(string Sku, string Code, string Message);
public sealed record PublicationEnqueued(Guid JobId, IReadOnlyList<PublicationSkippedVariant> SkippedVariants);
/// <summary>The variants a queued card went without (PublicationSkippedVariant): the card is counted in Queued, these are not on their way.</summary>
public sealed record BulkPublicationLeftOut(Guid ProductId, string ProductTitle, Guid ConnectionId, IReadOnlyList<PublicationSkippedVariant> Variants);
public sealed record BulkPublicationResult(int Queued, int Skipped, IReadOnlyList<BulkPublicationFailure> Failed, IReadOnlyList<BulkPublicationJob>? Jobs = null, IReadOnlyList<BulkPublicationLeftOut>? LeftOut = null);
public sealed record UpdateProductCommand(string Title, string Description, Guid? BrandId, Guid? CategoryId,
    IReadOnlyList<ProductAttributeCommand>? Attributes = null, IReadOnlyList<CreateVariantCommand>? VariantsToCreate = null,
    IReadOnlyList<UpdateVariantCommand>? VariantUpdates = null, string? Status = null, decimal? DefaultListPrice = null,
    decimal? DefaultSalePrice = null, IReadOnlyList<Guid>? VariantIdsToDelete = null, int? WarrantyMonths = null,
    Guid? TrendyolWebColorValueId = null, decimal? VatRate = null, string? VatInclusion = null, int? DeliveryDays = null,
    IReadOnlyList<Guid>? PlaceholderVariantIdsToDelete = null, IReadOnlyList<string>? FamilySharedFields = null, IReadOnlyDictionary<Guid,
    long>? LoadedFamilyVersions = null, bool ClearWarrantyMonths = false);
// Teslimat Süresi on the product card: whole days, 1-30 (n11 takes at most 30); a new card starts at 1.
public static class ProductDeliveryDays
{
    public const int Default = 1;
    public const int Min = 1;
    public const int Max = 30;
    public const string InvalidMessage = "Teslimat süresi 1-30 gün arasında tam sayı olmalıdır.";
    public static bool IsValid(int days) => days is >= Min and <= Max;
}
public sealed record UpsertListingProfileCommand(string? TitleOverride, string? DescriptionOverride, string? ExternalCategoryId, string? ExternalBrandId, int? DeliveryTimeDays, bool Enabled);

// The codes a marketplace holds for each variant of a product's colour family, as its last import read them:
// the Hepsiburada hbSku and the Shopify variant id are the link ids, beside the marketplace barcode and stock code.
public sealed record ProductMarketplaceCodesView(IReadOnlyList<MarketplaceCodeConnectionView> Connections, IReadOnlyList<VariantMarketplaceCodesView> Variants);
public sealed record MarketplaceCodeConnectionView(Guid ConnectionId, string PlatformCode, string DisplayName);
public sealed record VariantMarketplaceCodesView(Guid VariantId, string Sku, string? Barcode, IReadOnlyList<VariantMarketplaceCodeView> Codes);
// LastSeenAt: when a product import last read the code at the marketplace (null: never verified). HealthStatus:
// null when healthy, NOT_FOUND or REJECTED when the marketplace no longer knows it (HealthReason says why).
public sealed record VariantMarketplaceCodeView(Guid ConnectionId, string ExternalId, string? ExternalBarcode, string? ExternalSku, DateTimeOffset? LastSeenAt = null, string? HealthStatus = null, string? HealthReason = null);
// Codes typed in the product editor: a code links the variant on that connection, an empty one removes its link.
public sealed record UpdateMarketplaceCodesCommand(IReadOnlyList<MarketplaceCodeChange>? Codes);
public sealed record MarketplaceCodeChange(Guid VariantId, Guid ConnectionId, string? Code);
// The panel's own price of a variant (the product card's Liste/Satış Fiyatı). No marketplace offer changes with it and
// nothing is sent to a marketplace.
public sealed record UpdateVariantDefaultPricesCommand(decimal ListPrice, decimal SalePrice, string? Reason = null);
public sealed record VariantDefaultPricesView(Guid Id, Guid ProductId, decimal? DefaultListPrice, decimal? DefaultSalePrice, long Version, long ProductVersion);
// The panel's own unit cost of a variant (Toplu Düzenleme's Maliyet). 0 means not entered, as everywhere (stored as empty). Never sent to a marketplace.
public sealed record UpdateVariantCostCommand(decimal CostPrice);
public sealed record VariantCostView(Guid Id, Guid ProductId, decimal? CostPrice, long Version, long ProductVersion);

public interface IVariantCostService
{
    Task<ServiceResult<VariantCostView>> UpdateVariantCostAsync(Guid tenantId, Guid userId, Guid variantId, long expectedVersion, UpdateVariantCostCommand command, string correlationId, CancellationToken cancellationToken);
}

public interface ICatalogService
{
    Task<PageResult<CategoryView>> ListCategoriesAsync(Guid tenantId, int limit, string? after, CancellationToken cancellationToken);
    Task<ServiceResult<CategoryView>> GetCategoryAsync(Guid tenantId, Guid id, CancellationToken cancellationToken);
    Task<ServiceResult<CategoryView>> CreateCategoryAsync(Guid tenantId, CreateCategoryCommand command, CancellationToken cancellationToken);
    Task<ServiceResult<CategoryView>> UpdateCategoryAsync(Guid tenantId, Guid id, long expectedVersion, UpdateCategoryCommand command, CancellationToken cancellationToken);
    Task<PageResult<BrandView>> ListBrandsAsync(Guid tenantId, int limit, string? after, CancellationToken cancellationToken);
    Task<ServiceResult<BrandView>> GetBrandAsync(Guid tenantId, Guid id, CancellationToken cancellationToken);
    Task<ServiceResult<BrandView>> CreateBrandAsync(Guid tenantId, CreateBrandCommand command, CancellationToken cancellationToken);
    Task<ServiceResult<BrandView>> UpdateBrandAsync(Guid tenantId, Guid id, long expectedVersion, UpdateBrandCommand command, CancellationToken cancellationToken);
    Task<PageResult<AttributeView>> ListAttributesAsync(Guid tenantId, int limit, string? after, CancellationToken cancellationToken);
    Task<ServiceResult<AttributeView>> CreateAttributeAsync(Guid tenantId, CreateAttributeCommand command, CancellationToken cancellationToken);
    Task<ServiceResult<AttributeView>> DeactivateAttributeAsync(Guid tenantId, Guid attributeId, long expectedVersion, CancellationToken cancellationToken);
    Task<ServiceResult<AttributeView>> RenameAttributeAsync(Guid tenantId, Guid attributeId, long expectedVersion, RenameAttributeCommand command, CancellationToken cancellationToken);
    Task<ServiceResult<AttributeView>> AddAttributeValuesAsync(Guid tenantId, Guid attributeId, IReadOnlyList<CreateAttributeValueCommand> values, CancellationToken cancellationToken);
    Task<ServiceResult<AttributeView>> UpdateAttributeValueAsync(Guid tenantId, Guid attributeId, Guid valueId, long expectedVersion, UpdateAttributeValueCommand command, CancellationToken cancellationToken);
    Task<ServiceResult<AttributeView>> ReorderAttributeValuesAsync(Guid tenantId, Guid attributeId, long expectedVersion, ReorderAttributeValuesCommand command, CancellationToken cancellationToken);
    Task<ServiceResult<AttributeView>> DeactivateAttributeValueAsync(Guid tenantId, Guid attributeId, Guid valueId, CancellationToken cancellationToken);
    Task<ServiceResult<IReadOnlyList<Guid>>> UsedAttributeValueIdsAsync(Guid tenantId, Guid attributeId, CancellationToken cancellationToken);
    Task<ServiceResult<IReadOnlyList<CategoryAttributeRequirementView>>> GetRequirementsAsync(Guid tenantId, Guid categoryId, CancellationToken cancellationToken);
    Task<ServiceResult<IReadOnlyList<AttributeRequirementCommand>>> ReplaceRequirementsAsync(Guid tenantId, Guid categoryId, long expectedVersion, IReadOnlyList<AttributeRequirementCommand> requirements, CancellationToken cancellationToken);
    // tags: the Ürün etiketleri filter (ProductTagFilter); null lists as before.
    Task<PageResult<ProductView>> ListProductsAsync(Guid tenantId, int limit, string? after, string? status, string? search, string? platform, string? stock, string? sort, CancellationToken cancellationToken, ProductTagFilter? tags = null);
    Task<ProductSummaryView> ProductSummaryAsync(Guid tenantId, CancellationToken cancellationToken);
    // actorUserId and correlationId name who made the change in Ürün Hareketleri (product_change_entries).
    Task<ServiceResult<BulkProductStatusResult>> BulkSetStatusAsync(Guid tenantId, BulkProductStatusCommand command, CancellationToken cancellationToken, Guid? actorUserId = null, string? correlationId = null);
    // actorUserId and correlationId go into the PRODUCT_DELETED audit row each deleted card leaves (B14B-I01). mayDeleteLive
    // false (a role below the owner and administrators): only draft cards may be deleted (403 PRODUCT_DELETE_NOT_DRAFT).
    Task<ServiceResult<ProductDeleteResult>> DeleteProductAsync(Guid tenantId, Guid id, long expectedVersion, CancellationToken cancellationToken, Guid? actorUserId = null, string? correlationId = null, bool mayDeleteLive = true);
    Task<ServiceResult<ProductDeleteResult>> BulkDeleteProductsAsync(Guid tenantId, BulkProductDeleteCommand command, CancellationToken cancellationToken, Guid? actorUserId = null, string? correlationId = null, bool mayDeleteLive = true);
    Task<ServiceResult<ProductDeletePreview>> PreviewProductDeleteAsync(Guid tenantId, BulkProductDeleteCommand command, CancellationToken cancellationToken);
    Task<ServiceResult<BulkProductFieldResult>> BulkSetFieldAsync(Guid tenantId, BulkProductFieldCommand command, CancellationToken cancellationToken, Guid? actorUserId = null, string? correlationId = null);
    Task<ServiceResult<ProductView>> CreateProductAsync(Guid tenantId, CreateProductCommand command, CancellationToken cancellationToken, Guid? actorUserId = null, string? correlationId = null);
    Task<ServiceResult<ProductView>> GetProductAsync(Guid tenantId, Guid id, CancellationToken cancellationToken);
    Task<ServiceResult<ProductMarketplaceCodesView>> GetProductMarketplaceCodesAsync(Guid tenantId, Guid id, CancellationToken cancellationToken);
    Task<ServiceResult<ProductMarketplaceCodesView>> UpdateProductMarketplaceCodesAsync(Guid tenantId, Guid id, UpdateMarketplaceCodesCommand command, CancellationToken cancellationToken);
    // mayDeleteLive false (a role below the owner and administrators): variantIdsToDelete may name only variants of draft
    // cards (B14B review); a deleted variant leaves a VARIANT_DELETED audit row either way.
    Task<ServiceResult<ProductView>> UpdateProductAsync(Guid tenantId, Guid id, long expectedVersion, UpdateProductCommand command,
        CancellationToken cancellationToken, Guid? actorUserId = null, string? correlationId = null, bool mayDeleteLive = true);
    Task<ServiceResult<VariantDefaultPricesView>> UpdateVariantDefaultPricesAsync(Guid tenantId, Guid userId, Guid variantId, long expectedVersion, UpdateVariantDefaultPricesCommand command, string correlationId, CancellationToken cancellationToken);
    Task<ServiceResult<ListingProfileView>> GetListingProfileAsync(Guid tenantId, Guid productId, Guid connectionId, CancellationToken cancellationToken);
    Task<ServiceResult<ListingProfileView>> UpsertListingProfileAsync(Guid tenantId, Guid productId, Guid connectionId, long? expectedVersion, UpsertListingProfileCommand command, CancellationToken cancellationToken);
    Task<ServiceResult<Guid>> EnqueuePublicationAsync(Guid tenantId, Guid productId, Guid connectionId, string idempotencyKey, string correlationId, CancellationToken cancellationToken);
    // The same send, with the variants it left out (a card already on the marketplace sends the variants that can go).
    Task<ServiceResult<PublicationEnqueued>> EnqueuePublicationWithSkippedAsync(Guid tenantId, Guid productId, Guid connectionId, string idempotencyKey, string correlationId, CancellationToken cancellationToken);
    Task<ServiceResult<BulkPublicationResult>> EnqueueBulkPublicationAsync(Guid tenantId, Guid userId, BulkPublicationCommand command, string idempotencyKey, string correlationId, CancellationToken cancellationToken);
    // The same update, with the notices the panel records in its notification center (a card value sent where the
    // listing profile read from the marketplace has none: ImportedProfileCardFallbacks).
    // sendGroupId: the cards one "Platformlarda Güncelle" sends to the connection together share it; Trendyol sends them in
    // shared requests (TrendyolUpdateGroups). bulk: the send comes from the Ürünler list (HepsiburadaNarrowContent).
    Task<ServiceResult<ProductUpdateQueued>> EnqueueProductUpdateWithNoticesAsync(Guid tenantId, Guid productId, Guid connectionId,
        string idempotencyKey, string correlationId, CancellationToken cancellationToken, IReadOnlyCollection<string>? fields = null,
        Guid? sendGroupId = null, bool bulk = false);
    Task<ServiceResult<Guid>> EnqueuePazaramaSaleStatusAsync(Guid tenantId, Guid connectionId, IReadOnlyList<string> barcodes, bool close, string idempotencyKey, string correlationId, CancellationToken cancellationToken, Guid? actor = null);
    Task<ServiceResult<Guid>> RequestPublicationStatusRefreshAsync(Guid tenantId, Guid productId, Guid connectionId, CancellationToken cancellationToken);
    Task<ServiceResult<PublicationStatusView>> GetPublicationStatusAsync(Guid tenantId, Guid productId, Guid connectionId, CancellationToken cancellationToken);
}

public sealed record InventoryItemView(Guid Id, Guid VariantId, string Sku, string LocationCode, decimal OnHand, decimal Reserved, decimal Available,
    long ProjectionVersion, DateTimeOffset? ReconciledAt, long Version, decimal? ObservedRemoteQuantity = null,
    DateTimeOffset? ObservedRemoteAt = null);
// Sets MAIN on-hand stock to an absolute value only while it still equals ExpectedOnHand (the value the user saw).
// Relative: OnHand was counted as an amount added to or taken from ExpectedOnHand, so a stock that moved to that very number
// meanwhile (5, take 1, an order sold 1: 4) is a changed stock, not a write already done.
public sealed record StockSetCommand(decimal OnHand, decimal ExpectedOnHand, string Reason, string SourceEventId, bool Relative = false);
public sealed record ChannelOfferView(Guid Id, Guid ConnectionId, Guid VariantId, decimal ListPrice, decimal SalePrice, string Currency,
    decimal? VatRate, string VatInclusion, string RoundingMode, decimal SafetyStock, string Status, long PriceVersion, long Version,
    bool? FollowsPanelPrice = null);
// FollowsPanelPrice: the "Özel Fiyat" choice stored with the offer (true follows the panel price, false keeps its own);
// null in a request leaves the stored choice as it is. VatRate: null is "unknown" (no send reads it, the model's rate goes);
// an edit without one keeps the stored rate.
public sealed record UpsertChannelOfferCommand(Guid ConnectionId, Guid VariantId, decimal ListPrice, decimal SalePrice, string Currency,
    decimal? VatRate, string VatInclusion, string RoundingMode, decimal SafetyStock, string Status, string Reason, bool? FollowsPanelPrice = null);
public sealed record UpdateChannelOfferCommand(decimal ListPrice, decimal SalePrice, string Currency, decimal? VatRate, string VatInclusion, string RoundingMode, decimal SafetyStock, string Status, string Reason, bool? FollowsPanelPrice = null);
// Turns "Özel Fiyat" off (FollowsPanelPrice true) on the variants' existing offers of one connection without a price change
// (a variant without an offer there gets none); nothing is sent to a marketplace. Turning it on (false) is refused here: it
// needs its amount, so it goes with the offer's own price write.
public sealed record SetChannelOfferPanelFollowCommand(Guid ConnectionId, IReadOnlyList<Guid> VariantIds, bool FollowsPanelPrice);
// Owner rule of 18 Nov 2026 ("teklif kaydı yoksa panel fiyatıyla gönder"), per connection, read only. OpensOffers: the platform
// gets missing offers opened (Trendyol, Hepsiburada, Shopify). LinkedWithoutOffer: active variants linked to a listing there
// without an offer; of them Openable get one at the panel price, MissingPanelPrice (no panel sale price above zero, or a
// list price below it) and MissingVat do not. Following: offers that follow the panel price on its next change (Özel Fiyat
// off, or a choice never stored on a variant with a saved panel price); FollowingAtOtherPrice of them hold another price
// now ("Fiyatları Panel Fiyatına Eşitle" would change them), FollowingWithoutPanelPrice have no panel price to follow.
// CustomPrice: Özel Fiyat on. Differences: up to 50 of FollowingAtOtherPrice with both prices. PriceChangesOnFirstStockSend:
// active offers whose price in force differs from the value last confirmed (else stored): it goes with their next stock send.
public sealed record PanelPriceOfferDifference(Guid VariantId, string Sku, decimal SalePrice, decimal ListPrice, decimal PanelSalePrice, decimal PanelListPrice, bool? FollowsPanelPrice);
public sealed record PanelPriceOfferPreview(Guid ConnectionId, string PlatformCode, bool OpensOffers, bool AutomaticWritesOpen,
    int LinkedWithoutOffer, int Openable, int MissingPanelPrice, int MissingVat, int Following, int FollowingAtOtherPrice,
    int FollowingWithoutPanelPrice, int CustomPrice, IReadOnlyList<PanelPriceOfferDifference> Differences, int PriceChangesOnFirstStockSend);
// Owner rule of 18 Nov 2026 ("panel fiyatları ilk çekilen pazaryerinden"): the read-only preview of the one-off fill of the
// variants without a saved panel price, from the offer of the marketplace each was first read from (its oldest offer).
// Fillable: that offer has a sale price above zero; ZeroPrice: it has none (left empty); WithoutOffer: no offer at all.
public sealed record PanelPriceFillRow(Guid VariantId, string Sku, string PlatformCode, decimal ListPrice, decimal SalePrice);
// OfferChanges: per marketplace, the active offers (Özel Fiyat off) whose stored price the fill pulls to the new panel price,
// with the total, median and largest absolute difference of the sale price (owner decision of 18 Nov 2026: shown before).
public sealed record PanelPriceFillOfferChange(string PlatformCode, int Offers, decimal TotalDifference, decimal MedianDifference, decimal LargestDifference);
public sealed record PanelPriceFillPreview(int WithoutPanelPrice, int Fillable, int ZeroPrice, int WithoutOffer, IReadOnlyDictionary<string,
    int> FillableBySource, IReadOnlyList<PanelPriceFillRow> Sample, IReadOnlyList<PanelPriceFillOfferChange> OfferChanges);
// The fill itself: ExpectedCount is the preview's Fillable; a different count now stops it (409) with nothing written.
public sealed record PanelPriceFillCommand(int ExpectedCount);
// "Fiyat ve Stokları Güncelle" confirmation (read only): Variants, the active sizes linked to the chosen connections whose
// panel price may take the marketplace's price (their offer there keeps no own price); OtherOffers, those sizes' offers
// without Özel Fiyat on other connections that would follow it. Upper bounds: a size whose price is already equal stays.
public sealed record PriceImportPreview(int Variants, int OtherOffers);
public sealed record PanelPriceFillApplied(int Filled, int OffersRepriced);
public sealed record PanelPriceOffersOpened(Guid ConnectionId, int Opened, int MissingPanelPrice, int MissingVat);
public sealed record ChannelOfferPanelFollowView(int UpdatedCount);

public interface IInventoryService
{
    Task<PageResult<InventoryItemView>> ListAsync(Guid tenantId, int limit, string? after, CancellationToken cancellationToken);
    Task<ServiceResult<InventoryItemView>> SetOnHandAsync(Guid tenantId, Guid userId, Guid variantId, StockSetCommand command, string idempotencyKey, string correlationId, CancellationToken cancellationToken);
    Task<ServiceResult<ChannelOfferView>> UpsertOfferAsync(Guid tenantId, Guid userId, UpsertChannelOfferCommand command, CancellationToken cancellationToken);
    Task<ServiceResult<ChannelOfferView>> GetOfferAsync(Guid tenantId, Guid id, CancellationToken cancellationToken);
    Task<ServiceResult<ChannelOfferView>> UpdateOfferAsync(Guid tenantId, Guid userId, Guid id, long expectedVersion, UpdateChannelOfferCommand command, CancellationToken cancellationToken);
    Task<ServiceResult<ChannelOfferPanelFollowView>> SetOfferPanelFollowAsync(Guid tenantId, SetChannelOfferPanelFollowCommand command, CancellationToken cancellationToken);
    Task<ServiceResult<Guid>> EnqueuePriceInventorySyncAsync(Guid tenantId, Guid connectionId, string idempotencyKey, string correlationId, CancellationToken cancellationToken, string? stockCode = null);
    Task<ServiceResult<Guid>> EnqueueProductPriceInventorySyncAsync(Guid tenantId, Guid productId, Guid connectionId, string idempotencyKey, string correlationId, CancellationToken cancellationToken, bool price = true, bool stock = true);
    // "Stok ve Fiyatı Yeniden Gönder" (StockResendPolicy): what would go, read only; then one job per marketplace.
    Task<ServiceResult<StockResendPreview>> PreviewStockResendAsync(Guid tenantId, StockResendRequest request, CancellationToken cancellationToken);
    Task<ServiceResult<StockResendQueued>> EnqueueStockResendAsync(Guid tenantId, Guid? actorUserId, StockResendRequest request, string idempotencyKey, string correlationId, CancellationToken cancellationToken);
    Task<ServiceResult<PanelPriceOfferPreview>> PanelPriceOfferPreviewAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken);
    Task<ServiceResult<PanelPriceOffersOpened>> OpenPanelPriceOffersAsync(Guid tenantId, Guid userId, Guid connectionId, CancellationToken cancellationToken);
    Task<PanelPriceFillPreview> PanelPriceFillPreviewAsync(Guid tenantId, CancellationToken cancellationToken);
    Task<PriceImportPreview> PriceImportPreviewAsync(Guid tenantId, IReadOnlyCollection<Guid> connectionIds, CancellationToken cancellationToken);
    Task<ServiceResult<PanelPriceFillApplied>> ApplyPanelPriceFillAsync(Guid tenantId, Guid userId, PanelPriceFillCommand command, string correlationId, CancellationToken cancellationToken);
}

public sealed record ReferenceItemView(string ExternalId, string? ParentExternalId, string Name, string Path, int Depth, bool IsLeaf, bool IsActive, bool? IsRequired, bool? AllowsCustomValue, bool? AllowsMultipleValues);
public sealed record ReferenceDataView(Guid SnapshotId, string ResourceType, DateTimeOffset FetchedAt, IReadOnlyList<ReferenceItemView> Items);
// A slice of a current reference snapshot (a search, a lookup by id or no items at all) with the snapshot's id, age
// and size, so a large list such as Trendyol's 800k brands is never sent whole.
public sealed record ReferenceSliceView(Guid SnapshotId, string ResourceType, DateTimeOffset FetchedAt, int ItemCount, IReadOnlyList<ReferenceItemView> Items);
// Source: MANUAL or TEMPLATE for attribute and value mappings (filled from another category's
// decision), null for category and brand mappings.
public sealed record CatalogMappingView(Guid Id, Guid ConnectionId, Guid SnapshotId, Guid LocalId, string ScopeExternalId, string ExternalId,
    string Status, DateTimeOffset? VerifiedAt, long Version, int? MissingRequiredAttributeCount = null, string? Source = null);
// UpdateTemplate: also use this decision for the connection's other categories (the default);
// false keeps it to this category only.
// ExternalName: the marketplace record's name as the user saw it when choosing it. A brand list is updated in place
// (Kuyruk Faz 1B), so a brand mapping is refused (409 REFERENCE_ITEM_CHANGED) unless the current row still carries it.
// `ReplacesLocalId` / `ReplacesVersion` (attribute mappings): the panel attribute this save takes the field from, removed in
// the same save (a field chosen for another panel attribute); without them a field another attribute holds is refused.
public sealed record UpsertCatalogMappingCommand(Guid ConnectionId, Guid SnapshotId, string ExternalId, string Status, string Role = "ATTRIBUTE", bool UpdateTemplate = true, string? ExternalName = null,
    Guid? ReplacesLocalId = null, long? ReplacesVersion = null);
// A refused shrinking brand list read: the current list size, the refusal (its summary names both counts), and whether the owner
// approved it (ApprovedAt) for the next read, which then applies it once until ApprovalExpiresAt.
public sealed record BrandListShrinkView(Guid ConnectionId, int CurrentCount, DateTimeOffset LastSeenAt, string Summary, DateTimeOffset? ApprovedAt, DateTimeOffset? ApprovalExpiresAt);
// The same for a category, field or value list (28-2, 24 Dec 2026): a connection may have several, each named by its issue (Id).
// ResourceType: CATEGORIES, CATEGORY_ATTRIBUTES or ATTRIBUTE_VALUES; the summary names the category and the field.
public sealed record ReferenceListShrinkView(Guid Id, string ResourceType, DateTimeOffset LastSeenAt, string Summary, DateTimeOffset? ApprovedAt, DateTimeOffset? ApprovalExpiresAt);
// "Birebir Eşle" (Shopify): the panel categories mapped (or to be mapped) to the store product type of the same name, how
// many unmapped ones have no such type, and how many match two of the store's types (left to the user).
public sealed record ShopifyExactCategoryMatchView(int MatchCount, int WithoutTypeCount, bool Applied, IReadOnlyList<ShopifyExactCategoryMatchItem> Matches);
public sealed record ShopifyExactCategoryMatchItem(Guid CategoryId, string CategoryName, string ProductType);


// Names a panel attribute and its values carry on the other marketplace connections (from their
// templates), used as extra hints when suggesting matches on another marketplace.
public sealed record MarketplaceNameHintsView(IReadOnlyList<string> AttributeNames, IReadOnlyDictionary<Guid, IReadOnlyList<string>> ValueNames);

// A value sent for a marketplace attribute whenever the product has none (e.g. Menşei = TR).
// SourceField: instead of a fixed value, a field of the product itself (MODEL_CODE, SKU, BARCODE, TITLE).
public sealed record ConnectionAttributeDefaultView(string ExternalAttributeId, string AttributeName, string? ExternalValueId, string? ValueName, string? CustomValue, DateTimeOffset UpdatedAt, long Version, string? SourceField = null);
public sealed record UpsertConnectionAttributeDefaultCommand(string AttributeName, string? ExternalValueId, string? ValueName, string? CustomValue, string? SourceField = null);

// Value mappings to review. SameCategory: one panel value mapped to several marketplace values in
// one category (only one can be sent). CrossCategory: one panel value mapped to different
// marketplace values in different categories of the same marketplace attribute.
// Scopes (cross-category only): the categories holding this option, each with its mapping version, so the panel
// can set one option in every category through the ordinary versioned value-mapping save.
public sealed record MappingConflictScopeView(string ScopeExternalId, string CategoryName, long Version);
public sealed record MappingConflictOptionView(string ExternalId, string Name, long Version, DateTimeOffset? VerifiedAt, int Categories, IReadOnlyList<MappingConflictScopeView>? Scopes = null);
public sealed record MappingConflictView(string ScopeExternalId, string CategoryName, string AttributeName, Guid LocalValueId, string LocalValueName, IReadOnlyList<MappingConflictOptionView> Options, string? TemplateExternalId);
public sealed record MappingConflictsView(IReadOnlyList<MappingConflictView> SameCategory, IReadOnlyList<MappingConflictView> CrossCategory);

public interface IReferenceDataService
{
    Task<ServiceResult<MappingConflictsView>> ListMappingConflictsAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken);
    Task<ServiceResult<MarketplaceNameHintsView>> MarketplaceNameHintsAsync(Guid tenantId, Guid localAttributeId, Guid targetConnectionId, CancellationToken cancellationToken);
    // For every panel attribute: the marketplace attribute names it is mapped to on the other connections.
    Task<ServiceResult<IReadOnlyDictionary<Guid, IReadOnlyList<string>>>> AttributeNameHintsAsync(Guid tenantId, Guid targetConnectionId, CancellationToken cancellationToken);
    Task<ServiceResult<IReadOnlyList<ConnectionAttributeDefaultView>>> ListAttributeDefaultsAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken);
    Task<ServiceResult<ConnectionAttributeDefaultView>> UpsertAttributeDefaultAsync(Guid tenantId, Guid connectionId, string externalAttributeId, UpsertConnectionAttributeDefaultCommand command, CancellationToken cancellationToken);
    Task<ServiceResult<bool>> DeleteAttributeDefaultAsync(Guid tenantId, Guid connectionId, string externalAttributeId, CancellationToken cancellationToken);
    // Fills a mapped marketplace category from the decisions made for the connection's other categories.
    Task<ServiceResult<ReferenceDataView>> ListAsync(Guid tenantId, Guid connectionId, string resourceType, string? parentExternalId, CancellationToken cancellationToken);
    // One category of the current category list (its snapshot id with that one row, or no row when the list lacks it):
    // the publish check reads a mapped category's state without the whole tree (1.3 MB on Trendyol).
    Task<ServiceResult<ReferenceDataView>> FindCategoryAsync(Guid tenantId, Guid connectionId, string externalId, CancellationToken cancellationToken);
    // The current value lists of several fields of one marketplace category, by field, each as ListAsync gives it for
    // ATTRIBUTE_VALUES "{category}/{field}". A field whose list was never fetched is left out (the single read answers
    // it with REFERENCE_SNAPSHOT_UNAVAILABLE).
    Task<ServiceResult<IReadOnlyDictionary<string,
        ReferenceDataView>>> ListAttributeValueReferencesAsync(Guid tenantId, Guid connectionId, string categoryExternalId,
            IReadOnlyCollection<string> attributeExternalIds, CancellationToken cancellationToken);
    // The value mappings of several fields of one marketplace category ("{category}/{field}" scopes), by field: every
    // asked field is in the result (an empty list when it holds none), each list as ListMappingsAsync gives it.
    Task<ServiceResult<IReadOnlyDictionary<string,
        IReadOnlyList<CatalogMappingView>>>> ListAttributeValueMappingsAsync(Guid tenantId, Guid connectionId, string categoryExternalId,
            IReadOnlyCollection<string> attributeExternalIds, CancellationToken cancellationToken);
    // The connection's current brand snapshot: its id, age and size, without items.
    Task<ServiceResult<ReferenceSliceView>> BrandSummaryAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken);
    // Brands of the current snapshot whose id is the query or whose name starts with or contains it.
    Task<ServiceResult<ReferenceSliceView>> SearchBrandsAsync(Guid tenantId, Guid connectionId, string? query, int? limit, CancellationToken cancellationToken);
    // Brands of the current snapshot with the given ids; an id it does not hold is left out.
    Task<ServiceResult<ReferenceSliceView>> LookupBrandsAsync(Guid tenantId, Guid connectionId, IReadOnlyCollection<string> externalIds, CancellationToken cancellationToken);
    // The marketplace brands a catalog import met that no panel brand is mapped to on this connection (ImportedBrandRule).
    Task<ServiceResult<IReadOnlyList<UnmappedMarketplaceBrandView>>> UnmappedBrandsAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken);
    // Kuyruk Faz 1B: the brand list read that was refused for shrinking (REFERENCE_LIST_SHRANK), or null when none waits.
    Task<ServiceResult<BrandListShrinkView?>> BrandListShrinkAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken);
    // "Küçülmeyi Onayla": the next brand list read of the connection may apply that shrink once (within 48 hours); audited.
    Task<ServiceResult<BrandListShrinkView>> ApproveBrandListShrinkAsync(Guid tenantId, Guid? actorUserId, Guid connectionId, string correlationId, CancellationToken cancellationToken);
    // "Onayı Geri Al": that approval taken back before a read used it (the issue Open again); audited, idempotent.
    Task<ServiceResult<BrandListShrinkView>> RevokeBrandListShrinkApprovalAsync(Guid tenantId, Guid? actorUserId, Guid connectionId, string correlationId, CancellationToken cancellationToken);
    // The same refusal, approval and its revocation for the connection's category, field and value lists.
    Task<ServiceResult<IReadOnlyList<ReferenceListShrinkView>>> ListShrinksAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken);
    Task<ServiceResult<ReferenceListShrinkView>> ApproveListShrinkAsync(Guid tenantId, Guid? actorUserId, Guid connectionId, Guid issueId, string correlationId, CancellationToken cancellationToken);
    Task<ServiceResult<ReferenceListShrinkView>> RevokeListShrinkApprovalAsync(Guid tenantId, Guid? actorUserId, Guid connectionId, Guid issueId, string correlationId, CancellationToken cancellationToken);
    Task<ServiceResult<IReadOnlyList<CatalogMappingView>>> ListMappingsAsync(Guid tenantId, string mappingType, Guid connectionId, string? scopeExternalId, CancellationToken cancellationToken);
    // The panel values mapped in each field of one marketplace category, by the field's external id: the category
    // window's value progress in one read instead of one list per field.
    Task<ServiceResult<IReadOnlyDictionary<string, IReadOnlyList<Guid>>>> AttributeValueMappingProgressAsync(Guid tenantId, Guid connectionId, string categoryExternalId, CancellationToken cancellationToken);
    Task<ServiceResult<CatalogMappingView?>> GetMappingAsync(Guid tenantId, string mappingType, Guid localId, Guid connectionId, string? scopeExternalId, string? externalId, CancellationToken cancellationToken);
    Task<ServiceResult<CatalogMappingView>> UpsertMappingAsync(Guid tenantId, string mappingType, Guid localId, long? expectedVersion, UpsertCatalogMappingCommand command, CancellationToken cancellationToken);
    Task<ServiceResult<bool>> DeleteMappingAsync(Guid tenantId, string mappingType, Guid localId, Guid connectionId, string? scopeExternalId, string? externalId, long expectedVersion, CancellationToken cancellationToken);
    // "Birebir Eşle" on the Shopify category mappings: apply false only counts what would be mapped.
    Task<ServiceResult<ShopifyExactCategoryMatchView>> ExactMatchShopifyCategoriesAsync(Guid tenantId, Guid connectionId, bool apply, CancellationToken cancellationToken);
}
