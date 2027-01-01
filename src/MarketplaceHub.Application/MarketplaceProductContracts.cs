namespace MarketplaceHub.Application;

public enum AdapterErrorClass
{
    TransientNetwork,
    RateLimit,
    Remote5xx,
    Authentication,
    Validation,
    BusinessConflict,
    NotFound,
    NotSupported,
    ContractViolation,
    InternalBug
}

public sealed record AdapterContext(
    Guid TenantId,
    Guid ConnectionId,
    string CorrelationId,
    string IdempotencyKey,
    DateTimeOffset DeadlineUtc,
    bool IsStageCapabilityProbe = false,
    IntegrationOperation Operation = IntegrationOperation.Manual,
    bool IsAutomaticInvoiceMarketplaceDelivery = false,
    bool IsExplicitManualInvoiceDelivery = false,
    // Owner decision (6 Nov 2026, ExchangeInvoiceResendPolicy): the same, already delivered invoice link is sent again after a
    // Hepsiburada exchange, so the package is expected to hold an invoice already.
    bool IsExchangeInvoiceResend = false,
    // A gathered price and stock send (PriceSendGathering): a request refused whole is split until the refused line stands alone, so
    // one bad line does not hold back the lines gathered with it.
    bool IsolatesRefusedLines = false);
public sealed record AdapterError(AdapterErrorClass Class, string Code, string SafeMessage, int? HttpStatus, TimeSpan? RetryAfter, string? RemoteRequestId);
public sealed record RateLimitMetadata(int? Remaining, DateTimeOffset? ResetAt, TimeSpan? RetryAfter, int? Limit = null);
public sealed record AdapterResult<T>(bool IsSuccess, T? Value, AdapterError? Error, RateLimitMetadata? RateLimit)
{
    public static AdapterResult<T> Success(T value, RateLimitMetadata? rateLimit = null) => new(true, value, null, rateLimit);
    public static AdapterResult<T> Failure(AdapterError error, RateLimitMetadata? rateLimit = null) => new(false, default, error, rateLimit);
}

public sealed record AdapterPageRequest(string? Cursor, int Limit);
// RereadOrderId: the order number of a record the mapper refused while its number was still readable (no order date, an
// unknown currency, a malformed package…). The order joins the re-read list (RejectedOrderRereadPolicy) on every
// marketplace, and a read by that number answers with the same refusal as a contract error, not "not found".
public sealed record AdapterPageIssue(string Code, string Identity, string Message, string? RereadOrderId = null);
// LastModifiedSeen: the latest change time among the page's parent records (Shopify: every order a return page walked,
// with or without a return), so a read sorted by that time can restart its query from there before the 25,000-result cap.
public sealed record AdapterPageResult<T>(IReadOnlyList<T> Items, string? NextCursor, bool HasMore, int? TotalCount = null, IReadOnlyList<AdapterPageIssue>? Issues = null, DateTimeOffset? LastModifiedSeen = null)
{
    // The total counts exactly the listings the walk names, each once: a walk that ends with another number of distinct
    // listings missed or repeated some (Hepsiburada pages above 10, HepsiburadaListingWalk).
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool TotalMustMatch { get; init; }

    // Requests this answer took beyond the first (Trendyol's brand pages are asked for several at a time), for the read's request count.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int ExtraRequests { get; init; }
}
// SellerNumber: the marketplace's own number of the store, where it answers one that is not typed in the panel (n11).
public sealed record ConnectionIdentity(string PlatformCode, string Environment, string ExternalStoreId, string ApiVersion, string ScopeFingerprint, string? SellerNumber = null);
public sealed record CapabilityEvidence(string Code, string SupportLevel, string ApiVersion, string Environment, string StoreScope, string SourceUrl, string SourceVersion, string? RequiredScope, string? ConstraintsJson, string EvidenceNote, string? FixtureChecksum, DateTimeOffset VerifiedAt);
public sealed record RemoteReferenceItem(string ResourceType, string ExternalId, string? ParentExternalId, string Name, string Path, int Depth, bool IsLeaf, bool IsActive, string RawJson, bool? IsRequired = null, bool? AllowsCustomValue = null, bool? AllowsMultipleValues = null);
public sealed record ReferenceResource(string ResourceType, string? ParentExternalId);
public sealed record RemoteOperationRef(string ExternalOperationId, string Kind, DateTimeOffset SubmittedAt);
// Reasons: every failure reason the marketplace gave for the line, verbatim (ErrorCode keeps the first).
// ApprovedFields: the fields the marketplace says it approved on this line, field by field (Hepsiburada's product update
// status: updateResults[].fieldName with fieldResult APPROVED; NAME, DESCRIPTION, DESI …). Null when the answer names
// none. It is narrower than Succeeded (which also counts a line still in review as accepted for the job) and only the
// known-values store reads it. Left out of JSON when null, so a serialised line (Pazarama's operation id) is unchanged.
// ResultCodes: a refused Hepsiburada product update line's raw answer as codes ("productStatus=COMPLETED; MEDIA=REJECTED"),
// kept so the job records which statuses the refusal came with (13 Dec 2026); null elsewhere and left out of JSON.
public sealed record RemoteOperationLine(string ExternalKey, bool Succeeded, string? ExternalId, string? ErrorCode, bool Retryable, string? Status = null, IReadOnlyList<string>? Reasons = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? ApprovedFields = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? ResultCodes = null);
// UnlistedLinesUnconfirmed: the answer lists refused lines alone (Hepsiburada) but failed as a whole, so a line it
// leaves out was not shown to be applied. IssueCode/IssueSummary: the lines went through, but something the job must
// show did not (Shopify: pictures that did not arrive). ReportedItemCount: how many items the marketplace says the
// batch holds (Trendyol itemCount), when it says so; more than the lines listed means the answer is not complete yet.
// UnconfirmedPart: a split Hepsiburada request (priced lines in the listing upload, the others in the stock upload) whose
// one half failed: the lines of that half it leaves out are unconfirmed, those of the other half read as usual.
public sealed record RemoteOperationStatus(string ExternalOperationId, string Status, IReadOnlyList<RemoteOperationLine> Lines, bool UnlistedLinesUnconfirmed = false, string? IssueCode = null, string? IssueSummary = null, int? ReportedItemCount = null, string? UnconfirmedPart = null);

public static class RemoteOperationParts
{
    public const string Priced = "PRICED";
    public const string StockOnly = "STOCK_ONLY";
}
public sealed record ProductPublication(Guid ProductId, string PayloadHash, string PayloadJson);
public sealed record ProductPublicationJobPayload(Guid JobId, Guid ProductId, Guid ProfileId, string Phase, string PayloadHash, string PayloadJson, string? ExternalOperationId, DateTimeOffset? SubmittedAt,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool MatchedOutsidePanel = false);
// NotSentVariantIds: the card's variants the update behind this check left out (ProductUpdateJobPayload); the check does
// not expect them in the marketplace's answer and leaves them as they are.
public sealed record ProductApprovalReconciliationJobPayload(Guid JobId, Guid ProductId, Guid ProfileId, string PayloadHash, DateTimeOffset StartedAt, DateTimeOffset DeadlineAt, string? ExternalOperationId = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<Guid>? NotSentVariantIds = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] HepsiburadaUpdateLateRead? LateRead = null);
// LateRead (13 Dec 2026): this check is the late re-read of a Hepsiburada product update whose answer refused variants:
// the same trackingId (ExternalOperationId) read again, read only, at about +15 min and +1 h after the refusal, never a
// send. UpdateJobId: the refused update job; ProfileId: its card on this connection (the payload's own ProfileId stays
// empty, as this read is no publication success of the card); Phase: its product request (POLL_UNAPPROVED or POLL_CONTENT); RefusedVariantIds:
// the variants it refused; ReadsDone: the read slots used (at most two, a skipped one included); ReadsAnswered: the reads
// Hepsiburada answered with the refusal again; ReadsInReview: those it answered still in review (or without a result yet).
public sealed record HepsiburadaUpdateLateRead(Guid UpdateJobId, Guid ProfileId, string Phase, DateTimeOffset RejectedAt, IReadOnlyList<Guid> RefusedVariantIds, int ReadsDone = 0, int ReadsAnswered = 0, int ReadsInReview = 0);
public sealed record ProductUpdatePublication(Guid ProductId, string Mode, string PayloadHash, string UnapprovedPayloadJson, string ApprovedContentPayloadJson, string ApprovedVariantPayloadJson, string ApprovedDeliveryPayloadJson);
// The product information "Platformlarda Güncelle" sends, as the requests a marketplace takes it in. Trendyol updates an
// approved product in three separate calls: content (title, description, images, attributes), variant (desi, VAT rate)
// and delivery (the product card's Teslimat Süresi); each goes only when one of its fields was picked. The content
// request carries only the picked content fields (ContentParts): content-bulk-update takes a partial update (only
// contentId is required) except for the attributes, which go as the whole list when any of them goes (Trendyol doc,
// updateContentBulk). The variant request carries the barcode and only the picked variant fields (VariantParts):
// Trendyol's guide (Ürün Güncelleme Onaylı Ürün v2, Varyant Güncelleme, checked 6.11.2026) takes a partial update there
// and deletes a field sent as null. A product Trendyol has not approved yet, and every Hepsiburada product, takes one
// full update carrying all of it.
// Hepsiburada: whether a field its single update carries was picked (it alone takes the warranty); its delivery time
// goes apart, as Delivery, in a listing shipping-info upload.
// ContentParts / VariantParts: the picked content / variant fields; null is all of them (a send with no field list).
public sealed record ProductUpdateSections(bool Content, bool Variants, bool Delivery, bool Hepsiburada = true, ProductContentParts? ContentParts = null, ProductVariantParts? VariantParts = null)
{
    public static readonly ProductUpdateSections All = new(true, true, true);
    // Whether a Trendyol request has a picked field: a pick Trendyol does not carry (the warranty alone) sends nothing
    // there, not the whole card.
    public bool Trendyol => Content || Variants || Delivery;
    public bool Any => Trendyol || Hepsiburada;
    // The fields Hepsiburada gets in a narrow request, the identity and these alone (HepsiburadaNarrowContent); null is its whole package.
    public ProductContentParts? HepsiburadaNarrow { get; init; }
    // The pick would go narrow from the product's editor, but this is a send from the Ürünler list, where the whole package still goes.
    public bool HepsiburadaNarrowWaitsForBulk { get; init; }
    // The fields the approved Trendyol content request carries: none when no content field was picked.
    public ProductContentParts ContentFields => Content ? ContentParts ?? ProductContentParts.All : ProductContentParts.None;
    // The fields the approved Trendyol variant request carries beside the barcode: none when no variant field was picked.
    public ProductVariantParts VariantFields => Variants ? VariantParts ?? ProductVariantParts.All : ProductVariantParts.None;
}

// The fields of Trendyol's approved variant request (products/variants/bulk-update) that go beside the barcode. Never the
// stock code or the origin: nothing picks them, and a field sent there is overwritten (a null one deleted).
public sealed record ProductVariantParts(bool Desi, bool VatRate)
{
    public static readonly ProductVariantParts All = new(true, true);
    public static readonly ProductVariantParts None = new(false, false);
    public bool Any => Desi || VatRate;
}

// The fields of Trendyol's approved content request (content-bulk-update) that go. Attributes is the whole attribute
// list (colour, size and Menşei included), never a part of it.
public sealed record ProductContentParts(bool Title, bool Description, bool Images, bool Attributes)
{
    public static readonly ProductContentParts All = new(true, true, true, true);
    public static readonly ProductContentParts None = new(false, false, false, false);
    public bool Any => Title || Description || Images || Attributes;
}

public static class ProductUpdateFields
{
    public const string Title = "TITLE";
    public const string Description = "DESCRIPTION";
    public const string Images = "IMAGES";
    public const string Attributes = "ATTRIBUTES";
    public const string Desi = "DESI";
    public const string VatRate = "VAT_RATE";
    public const string Delivery = "DELIVERY";
    public const string Warranty = "WARRANTY";
    // Menşei is no field of its own: it is a category attribute (it goes with ATTRIBUTES); Trendyol's variant request
    // never carries the listing's origin. A page opened before that still sends "ORIGIN"; it is dropped instead of
    // refusing the whole update.
    private const string RetiredOrigin = "ORIGIN";

    private static readonly string[] ContentFields = [Title, Description, Images, Attributes];
    private static readonly string[] VariantFields = [Desi, VatRate];
    private static readonly string[] HepsiburadaFields = [Title, Description, Images, Attributes, Warranty, Desi, VatRate];
    public static readonly IReadOnlySet<string> Known = new HashSet<string>([.. ContentFields, .. VariantFields, Delivery, Warranty], StringComparer.Ordinal);

    // The fields each marketplace's product update can take (the same table the editor's "Platformlarda Güncelle" shows;
    // platform-update-fields.ts). Trendyol: content (only the picked content fields), variant and delivery requests (no
    // warranty). Hepsiburada: one
    // product update with the warranty, and the dispatch time (DispatchTime) in a listing shipping-info upload of its own.
    // Shopify: the whole card in one productSet (price and stock ride along, so the picked fields do not narrow it).
    // Pazarama: the VAT rate alone (product/vatRate/bulk); it has no content update API. n11: one product-update task
    // (N11ProductUpdateComposer). Every other marketplace has no product update in the panel yet.
    public static IReadOnlySet<string> SupportedBy(string? platformCode) => platformCode?.Trim().ToUpperInvariant() switch
    {
        PlatformCodes.Trendyol => TrendyolSupported,
        PlatformCodes.Hepsiburada => HepsiburadaSupported,
        PlatformCodes.Shopify => ShopifySupported,
        PlatformCodes.Pazarama => PazaramaSupported,
        PlatformCodes.N11 => N11Supported,
        PlatformCodes.PttAvm => PttAvmProductUpdateFields.Supported,
        _ => NoneSupported
    };
    private static readonly IReadOnlySet<string> TrendyolSupported = new HashSet<string>([.. ContentFields, .. VariantFields, Delivery], StringComparer.Ordinal);
    private static readonly IReadOnlySet<string> HepsiburadaSupported = new HashSet<string>([.. HepsiburadaFields, Delivery], StringComparer.Ordinal);
    private static readonly IReadOnlySet<string> PazaramaSupported = new HashSet<string>([VatRate], StringComparer.Ordinal);
    // n11: one product-update task with the description, attributes, VAT rate and preparing day (with the shipment
    // template); name, images, brand, category and desi cannot change through the n11 API.
    private static readonly IReadOnlySet<string> N11Supported = new HashSet<string>([Description, Attributes, VatRate, Delivery], StringComparer.Ordinal);
    private static readonly IReadOnlySet<string> ShopifySupported = new HashSet<string>([Title, Description, Images], StringComparer.Ordinal);
    private static readonly IReadOnlySet<string> NoneSupported = new HashSet<string>(StringComparer.Ordinal);

    public const string UnsupportedCode = "PRODUCT_UPDATE_FIELDS_UNSUPPORTED";

    // The one sentence the panel shows for picked fields a marketplace's update does not take (the update refuses a pick
    // with none it takes, UnsupportedCode). Shopify takes the whole card whatever is picked, so it never says this.
    public static string? NotTakenMessage(string? platformCode, IEnumerable<string>? fields)
    {
        var platform = platformCode?.Trim().ToUpperInvariant();
        if (fields is null || platform == PlatformCodes.Shopify) return null;
        var supported = SupportedBy(platform);
        var notTaken = Order.Where(field => !supported.Contains(field) && fields.Any(picked => string.Equals(picked?.Trim(), field, StringComparison.OrdinalIgnoreCase))).ToList();
        if (notTaken.Count == 0) return null;
        var what = JoinTurkish(notTaken.Select(field => Labels[field]).ToList());
        // Display text only: N11 and Pazarama name what their API does take; any other marketplace says the plain fact.
        if (platform == PlatformCodes.N11)
            return $"N11 API ile {what} güncellenmiyor; bunları N11 satıcı panelinden değiştirin. "
                + "N11'e API ile yalnız açıklama, kategori özellikleri, KDV oranı ve teslimat süresi gider.";
        if (platform == PlatformCodes.Pazarama)
            return $"Pazarama API ile ürün içeriği ({what}) güncellenmiyor; bunları Pazarama satıcı panelinden değiştirin. "
                + "Pazarama'ya API ile yalnız KDV oranı gider.";
        var name = ListingVerificationPolicy.PlatformName(platform);
        return supported.Count == 0 ? $"{name} için panelde ürün bilgisi güncellemesi yok." : $"{name} API ile {what} güncellenmiyor.";
    }

    private static readonly string[] Order = [Title, Description, Images, Attributes, Warranty, Desi, Delivery, VatRate];
    private static readonly Dictionary<string, string> Labels = new(StringComparer.Ordinal)
    {
        [Title] = "ürün adı",
        [Description] = "açıklama",
        [Images] = "görseller",
        [Attributes] = "kategori özellikleri",
        [Warranty] = "garanti süresi",
        [Desi] = "desi",
        [Delivery] = "teslimat süresi",
        [VatRate] = "KDV oranı"
    };

    private static string JoinTurkish(IReadOnlyList<string> parts) =>
        parts.Count <= 1 ? string.Concat(parts) : $"{string.Join(", ", parts.Take(parts.Count - 1))} ve {parts[^1]}";

    // No list (an older client) is every section, as before; an unknown code is refused rather than ignored.
    // bulk: the send comes from the Ürünler list (HepsiburadaNarrowContent.BulkEnabled).
    public static ServiceResult<ProductUpdateSections> Sections(IReadOnlyCollection<string>? fields, bool bulk = false)
    {
        if (fields is null) return ServiceResult<ProductUpdateSections>.Ok(ProductUpdateSections.All);
        var codes = fields.Select(field => field?.Trim().ToUpperInvariant() ?? "").Where(code => code != RetiredOrigin).ToHashSet(StringComparer.Ordinal);
        var unknown = codes.Where(code => !Known.Contains(code)).ToList();
        if (unknown.Count > 0) return ServiceResult<ProductUpdateSections>.Fail("PRODUCT_UPDATE_FIELD_UNKNOWN", $"Tanınmayan ürün bilgisi alanı: {string.Join(", ", unknown.Take(5))}.", 422);
        var parts = new ProductContentParts(codes.Contains(Title), codes.Contains(Description), codes.Contains(Images), codes.Contains(Attributes));
        var variantParts = new ProductVariantParts(codes.Contains(Desi), codes.Contains(VatRate));
        var sections = new ProductUpdateSections(parts.Any, variantParts.Any, codes.Contains(Delivery), HepsiburadaFields.Any(codes.Contains), parts.Any ? parts : null, variantParts.Any ? variantParts : null)
        {
            HepsiburadaNarrow = HepsiburadaNarrowContent.Goes(codes, bulk) ? parts : null,
            HepsiburadaNarrowWaitsForBulk = HepsiburadaNarrowContent.WaitsForBulk(codes, bulk)
        };
        return sections.Any ? ServiceResult<ProductUpdateSections>.Ok(sections) : ServiceResult<ProductUpdateSections>.Fail("PRODUCT_UPDATE_FIELDS_REQUIRED", "Gönderilecek en az bir ürün bilgisi alanı seçin.", 422);
    }
}

// ProductOperationId: the id of the product update request once it was answered (Hepsiburada's ticket-api trackingId),
// kept while later phases (the dispatch time upload) run, so the approval check reads the product update's result.
// The grouped Trendyol send (TrendyolUpdateGroups): SendGroupId names the cards one "Platformlarda Güncelle" sent to
// one connection together; GroupReadySince is when this card was ready at its current SUBMIT phase; GroupLeaderJobId is
// the card whose job sent the shared request and polls it (set while the card waits at POLL_*); SharedRequests lists
// the shared requests the card went in (the job drawer shows them); GroupOutcome is the result the polling card stored
// for this card (phase GROUP_STOPPED). NotSentVariantIds: the card's variants the update left out (Hepsiburada: no HB
// code link, not on Hepsiburada yet); the job neither sends nor settles them and keeps them as they are.
public sealed record ProductUpdateJobPayload(Guid JobId, Guid ProductId, Guid ProfileId, string Phase, string Mode, string PayloadHash, string UnapprovedPayloadJson, string ApprovedContentPayloadJson, string ApprovedVariantPayloadJson, string ApprovedDeliveryPayloadJson, string? ExternalOperationId, DateTimeOffset? SubmittedAt, string? ProductOperationId = null, IReadOnlyList<string>? ContentNotFoundBarcodes = null,
    Guid? SendGroupId = null, DateTimeOffset? GroupReadySince = null, Guid? GroupLeaderJobId = null, IReadOnlyList<ProductUpdateSharedRequest>? SharedRequests = null, ProductUpdateGroupOutcome? GroupOutcome = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<Guid>? NotSentVariantIds = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyDictionary<Guid, HepsiburadaRefusedLine>? RefusedLineCodes = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Fields = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool StopAfterAnswer = false);
// StopAfterAnswer: the tenant was closed between two parts of the update; the answer waited for is read and the next part is not sent by
// itself (TenantReopening).
// Fields: the product fields the owner picked (RunningSendPolicy.NormalizedFields), null when the update sends every field it
// can; read only to name the send in Çalışanlar (the pictures alone are a picture send), never by the job itself.
// RefusedLineCodes: per variant Hepsiburada refused in the product request, the raw answer it came with as codes
// (RemoteOperationLine.ResultCodes) and the rejection code that refusal gave the listing. A later refusal of the same
// variant (the dispatch time upload) replaces the listing's code, so a late approval of the product request no longer
// answers it (review of 14 Dec 2026).
public sealed record HepsiburadaRefusedLine(string Codes, string? RejectionCode);
// One request several cards went in: the part (CONTENT, VARIANTS, DELIVERY, UNAPPROVED), the marketplace's batch id,
// how many cards and items it carried, and the job that sent it.
public sealed record ProductUpdateSharedRequest(string Part, string ExternalOperationId, int Cards, int Items, Guid LeaderJobId);
// Kind: BLOCKED, DEAD or MANUAL_REVIEW; ProfileStatus and RejectionCode: what the card's listing profile is set to;
// Code and Message: the job's result.
public sealed record ProductUpdateGroupOutcome(string Kind, string ProfileStatus, string? RejectionCode, string Code, string Message, string? RemoteRequestId);
public sealed record ProductArchiveJobPayload(Guid JobId, Guid ProductId, Guid ProfileId, bool Archived, string Phase, string PayloadHash, string PayloadJson, string? ExternalOperationId, DateTimeOffset StartedAt, DateTimeOffset DeadlineAt);
public sealed record RemoteProduct(string ExternalProductId, string? ExternalVariantId, string? Barcode, string? Sku, string RawJson);
public sealed record RemoteCatalogProduct(
    string ExternalProductId,
    string? ProductMainId,
    string Title,
    string Description,
    string? BrandExternalId,
    string? BrandName,
    string? CategoryExternalId,
    string? CategoryName,
    IReadOnlyList<string> ImageUrls,
    IReadOnlyList<RemoteCatalogVariant> Variants,
    string RawJson,
    bool IsDraft = false,
    bool IsPendingApproval = false,
    // A product not yet approved (IsPendingApproval): the approval state its marketplace gave, PENDING_APPROVAL or
    // REJECTED, null when it named none or one we do not know; and, when rejected, the reasons it named (null if none).
    string? ApprovalStatus = null,
    string? RejectionReason = null);
public sealed record RemoteInventoryLevel(string ExternalLocationId, string? LocationName, decimal Quantity, string RawJson);
public sealed record RemoteCatalogVariant(
    string ExternalVariantId,
    string Sku,
    string? Barcode,
    string? ModelCode,
    IReadOnlyDictionary<string, string> Options,
    bool Archived,
    decimal? SalePrice,
    decimal? ListPrice,
    decimal? VatRate,
    decimal? StockQuantity,
    string? Currency,
    string RawJson,
    IReadOnlyList<string>? ImageUrls = null,
    IReadOnlyList<RemoteInventoryLevel>? InventoryLevels = null,
    // The marketplace's desi (volumetric weight) when it carries one; ImportedDesi drops 0 and nonsense.
    decimal? Desi = null,
    // The marketplace keeps and ships this variant's stock (n11depom, isFulfilledByHB): the stock is not the seller's to
    // send. Null when the marketplace answer does not say.
    bool? FulfilledByMarketplace = null,
    // Whether the marketplace sells the variant now (ListingSaleState.OnSale / OffSale) and, when closed, why
    // (ListingSaleState reasons). Null when the answer does not say: unknown, never inferred.
    string? SaleState = null,
    string? SaleStateReason = null,
    // A read that asked for the stock per location (ProductReadFilter.InventoryLevels) and could not give the one the send
    // writes to: why (InventoryLevels then holds the active locations it did read). Null: nothing to say.
    string? StockReadNote = null)
{
    // The marketplace's own status names the product active (Shopify's ACTIVE), which says nothing of a sale on a channel: only a
    // sale-status job's read takes it as open there (SaleStatusPlatform.ReadState). Null where the status is not read. Never stored:
    // a read of the list hands it on, a staged snapshot leaves it out.
    [System.Text.Json.Serialization.JsonIgnore] public bool? ListedActive { get; init; }
}

// A desi read from a marketplace or an import file counts only when it is a real measurement: Trendyol
// answers 0 for a product whose desi was never entered. Above the panel limit (ProductDesi) it is not one either.
public static class ImportedDesi
{
    public const decimal Maximum = ProductDesi.Maximum;

    public static decimal? From(decimal? value) => value is > 0 and <= Maximum ? decimal.Round(value.Value, 2, MidpointRounding.AwayFromZero) : null;

    // A desi sent as text: "2,5", "2.5", "2,5 desi" or "3 kg". A single comma is the decimal separator
    // (Turkish), so "2,5" is 2.5 and not 25; with both marks the last one separates the decimals.
    public static decimal? FromText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var value = text.Trim();
        foreach (var unit in new[] { "desi", "kg" })
        {
            if (!value.EndsWith(unit, StringComparison.OrdinalIgnoreCase)) continue;
            value = value[..^unit.Length].TrimEnd();
            break;
        }
        var commas = value.Count(character => character == ',');
        if (commas > 1) return null;
        if (commas == 1)
            value = value.Contains('.', StringComparison.Ordinal) && value.LastIndexOf('.') > value.LastIndexOf(',')
                ? value.Replace(",", "", StringComparison.Ordinal)
                : value.Replace(".", "", StringComparison.Ordinal).Replace(',', '.');
        return decimal.TryParse(value, System.Globalization.NumberStyles.AllowDecimalPoint, System.Globalization.CultureInfo.InvariantCulture, out var parsed) ? From(parsed) : null;
    }

    // A desi field of a marketplace answer: a JSON number, or text read by FromText.
    public static decimal? FromJson(System.Text.Json.JsonElement value) => value.ValueKind switch
    {
        System.Text.Json.JsonValueKind.Number => value.TryGetDecimal(out var number) ? From(number) : null,
        System.Text.Json.JsonValueKind.String => FromText(value.GetString()),
        _ => null
    };
}
// Hidden: approved, but its store's own channel does not show it (Shopify's Online Store); told, not an error.
public sealed record RemotePublicationStatus(string Barcode, string Status, string? ExternalProductId, string? ExternalVariantId, string? RejectionCode, string RawJson,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool Hidden = false);
public sealed record ProductReadFilter(DateTimeOffset? ModifiedAfter, string? Barcode = null, string? ProductMainId = null, string? ContentId = null, string? ProductUrl = null, bool IncludePendingApproval = false, bool CatalogStructure = false,
    // Shopify only (Pazaryeri Karşılaştırması): each variant's inventory levels are read beside the page, so the stock of
    // the location the send writes to is known (RemoteCatalogVariant.InventoryLevels, StockReadNote).
    bool InventoryLevels = false,
    // Trendyol only (a sale-status read after an archive): only archived products are asked for (V2 approved list status=archived).
    bool ArchivedOnly = false,
    // Trendyol only (a sale-status read): several barcodes in one read (V2 approved list "barcodes", at most 50).
    IReadOnlyList<string>? Barcodes = null,
    // Hepsiburada and Shopify only ("Eşleştirmeyi Dene" on an unmatched product): the seller's stock code alone (merchantSkuList; sku).
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Sku = null);
public sealed record PriceInventoryPushLine(Guid VariantId, Guid OfferId, string Barcode, decimal Quantity, decimal ListPrice, decimal SalePrice, string Currency, long ProjectionVersion, long PriceVersion, string PriceHash, string? MerchantSku = null, string? HepsiburadaSku = null, string? ExternalVariantId = null,
    // Fields left out of the request: the value equals the one the marketplace confirmed last (Trendyol), or the
    // marketplace keeps the stock itself (n11depom, Hepsiburada fulfilment). Both false is a full line.
    bool QuantityOmitted = false, bool PriceOmitted = false,
    // The offer's safety stock the quantity was computed with; null on lines queued before it was carried.
    decimal? SafetyStock = null,
    // Left out because the user did not pick it ("Platformlarda Güncelle" with only the price or only the stock): the
    // value may still differ from the marketplace's, so its mark stays and a later send still carries it.
    bool PriceHeld = false, bool StockHeld = false,
    // Why a stock line carries no price (owner rule of 18 Nov 2026: the price goes with every stock send): the price in
    // force is empty, 0 or a list price below the sale price, so the stock went alone. Recorded in the send log.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? PriceNote = null,
    // The offer write model's desired-value versions the line carries (OfferWriteState): null on every line until the model
    // decides (phase F1) and on lines queued before it; such a line is judged the old way.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] long? StockDesiredVersion = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] long? PriceDesiredVersion = null);
// Automatic: the job was built by the system on its own (a stock or price change, the reconcile scan); its values are
// rebuilt the same way before the send (PriceInventoryComposer automatic mode). Trigger: why it was queued
// (PriceStockSendTriggers), recorded in the send log; null on jobs queued before it was carried.
// ResendVariantIds: "Stok ve Fiyatı Yeniden Gönder" (StockResendPolicy): the variants whose stock the owner sends
// again; the worker rebuilds the request for them alone, whatever their stock marks say. Null on every other job.
public sealed record PriceInventoryJobPayload(Guid JobId, Guid ConnectionId, string Phase, string PayloadHash, string PayloadJson, IReadOnlyList<PriceInventoryPushLine> Lines, string? ExternalOperationId, DateTimeOffset? SubmittedAt, Guid? VariantId = null, Guid? ProductId = null, bool Manual = false, bool Automatic = false, string? Trigger = null, bool HoldPrice = false, bool HoldStock = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<Guid>? ResendVariantIds = null,
    // The owner confirmed that a PTT AVM product of the resend may carry cards he did not select (never a draft).
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool ResendRideAlong = false,
    // A full reconciliation batch (2 Dec 2026): the resent stock carries the price as a due stock send would. A batch queued
    // before has none and stays stock only.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool ResendPrice = false,
    // Of such a batch, the variants whose price is held (their stock-only line): the price guard of a scheduled run.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<Guid>? PriceHeldVariantIds = null,
    // A scheduled full reconciliation batch: its prices are checked again against the confirmed ones when it is sent.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool GuardPrices = false,
    // PTT AVM (2 Dec 2026): the products the request carries with only their changed variants, and the checks of them
    // (what PTT AVM held before the send), PttAvmPartialVariantPolicy. Null on every other send.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<PttAvmPartialProduct>? PttAvmPartial = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<PttAvmPartialCheck>? PttAvmChecks = null,
    // PTT AVM: the only products this request may carry partially; empty: every product whole (the catch-up scan, a request
    // that fell back). Null: the composer decides by the connection's state.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? PttAvmPartialAllowed = null,
    // PTT AVM: reads after the send that failed so far (they are tried again before the check's result is unknown).
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] int PttAvmVerifyReads = 0,
    // The variants that check held at the send (FS-4): the run counts them held, never missing, skipped or excluded. PTT AVM
    // leaves their products out of the request; elsewhere they go with their stock alone.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<Guid>? GuardHeldVariantIds = null,
    // PTT AVM (3 Dec 2026): the products the read before the send sent whole, and why (shown only; the send is unchanged).
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<PttAvmReadFallback>? PttAvmReadFallbacks = null,
    // A batch of a nightly DIFF run (owner decision K-1, 2 Dec 2026): a listing whose stock Hepsiburada keeps goes with its
    // price alone, never its stock (a plain resend leaves such a listing out). False on every other job.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool ResendFulfilledPrice = false,
    // "Stok ve Fiyatı Yeniden Gönder" (owner, 18 Dec 2026): the kind the owner chose (StockResendKinds), kept on the job for
    // whoever reads it. The build reads HoldPrice, HoldStock and ResendPrice, never this, so a job queued before (none) is
    // rebuilt as it always was: ResendPrice means stock and price, else stock.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? ResendKind = null,
    // Offer write model F4 (review of 20 Dec 2026): an automatic job's offers whose send the model decided otherwise than the legacy
    // marks would (a lane left out for an accepted reason, a lane the model sends where legacy would settle it). The SUBMIT rebuild
    // replays exactly these choices (PriceInventoryBuildOptions.ReplayModelChoices), so the request it checks is the queued one.
    // Null on every other job and on jobs queued before.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<OfferModelChoice>? ModelChoices = null,
    // The price and stock a "Satışa Aç" owes before it unarchives the listing (SaleStatusJobService.QueueDueStockAsync, owner, 21 Dec
    // 2026): the archive hold (ListingSendHold, PlatformProfile.SaleReasonsNotSent) is the very thing the owner opens, so it does not
    // hold this send; a refusal, a not-found or a missing link still do. False on every other job.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool SaleOpening = false,
    // Pazarama's price edits and increases gathered into one request (PriceSendGathering): the variants it carries. Null on every other job.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<Guid>? GatheredVariantIds = null,
    // Of such a send, the newest change that had passed the order read wait when it was gathered (its own dispatch's time).
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? GatheredChangedAt = null,
    // The product cards the owner selected for a resend, as the request sent them: a press repeated under its key is known by them
    // (RequestKeyMatches.StockResend), not by the variants its models have at that moment. Null on every other job.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<Guid>? ResendProductIds = null);

// One offer's send as the model decided it in an automatic build: the fields used (a line build carries its line answer in both) and
// the lanes left out for an accepted reason or the no-code rule (never settled, so their marks stay due).
// F4c: DoubtStock/DoubtPrice: the lanes the model sent only for their doubt (legacy would not have sent them); the retry bound counts
// exactly these sends (OfferWriteModelDecider.DoubtResendsSpent).
public sealed record OfferModelChoice(Guid OfferId, bool Stock, bool Price, bool SkippedStock = false, bool SkippedPrice = false, bool DoubtStock = false, bool DoubtPrice = false);
public sealed record BatchResult<T>(IReadOnlyList<T> Lines, string? ExternalOperationId, bool IsPartial);
