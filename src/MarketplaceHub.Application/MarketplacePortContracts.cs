namespace MarketplaceHub.Application;

public interface IConnectionPort
{
    Task<AdapterResult<ConnectionIdentity>> TestAsync(AdapterContext context, CancellationToken cancellationToken);
    Task<AdapterResult<IReadOnlyList<CapabilityEvidence>>> DiscoverCapabilitiesAsync(AdapterContext context, CancellationToken cancellationToken);
}

// Order finance (commission, allowance, transfer date): read-only, asked for one order at a time. A movement always has
// its code, amount, allowance and date (one without them is in Skipped instead); Commission is null when not sent.
// MovementId: Pazarama's trxId when it sent one beside trxCode; it only tells apart movements that share a code
// (PazaramaFinanceSyncJobHandler.Keys), so it is left out of the stored and the API's JSON.
public sealed record RemoteFinanceTransaction(string TransactionCode, string Status, decimal Amount, decimal? Commission, decimal Allowance, decimal CouponDiscount, decimal IntegrationAmount, decimal CargoDebt, decimal Stoppage, int Installments, DateTimeOffset TransactionDate, DateTimeOffset? TransferredDate,
    [property: System.Text.Json.Serialization.JsonIgnore] string? MovementId = null);
public sealed record RemoteCommissionInvoice(string OrderNumber, string? InvoiceNumber, DateTimeOffset? InvoiceDate, decimal VatAmount, string? OperationStatus);
public sealed record RemoteOrderFinance(IReadOnlyList<RemoteFinanceTransaction> Transactions, IReadOnlyList<RemoteCommissionInvoice> CommissionInvoices, IReadOnlyList<RemoteSkippedFinanceRecord>? Skipped = null)
{
    public IReadOnlyList<RemoteSkippedFinanceRecord> Skipped { get; init; } = Skipped ?? [];
}

public interface IOrderFinancePort
{
    Task<AdapterResult<RemoteOrderFinance>> GetOrderFinanceAsync(AdapterContext context, string orderNumber, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken);
}

public interface IReferenceDataPort
{
    Task<AdapterResult<AdapterPageResult<RemoteReferenceItem>>> ReadAsync(AdapterContext context, ReferenceResource resource, AdapterPageRequest page, CancellationToken cancellationToken);
}

public interface IProductPort
{
    Task<AdapterResult<AdapterPageResult<RemoteProduct>>> ListAsync(AdapterContext context, AdapterPageRequest page, ProductReadFilter filter, CancellationToken cancellationToken);
    Task<AdapterResult<AdapterPageResult<RemoteCatalogProduct>>> ListCatalogAsync(AdapterContext context, AdapterPageRequest page, ProductReadFilter filter, CancellationToken cancellationToken);
    Task<AdapterResult<RemoteOperationRef>> CreateAsync(AdapterContext context, ProductPublication publication, CancellationToken cancellationToken);
    Task<AdapterResult<RemoteOperationRef>> UpdateUnapprovedAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken);
    Task<AdapterResult<RemoteOperationRef>> UpdateApprovedContentAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken);
    Task<AdapterResult<RemoteOperationRef>> UpdateApprovedVariantsAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken);
    Task<AdapterResult<RemoteOperationRef>> UpdateApprovedDeliveryAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken);
    Task<AdapterResult<RemoteOperationStatus>> GetOperationAsync(AdapterContext context, string externalOperationId, CancellationToken cancellationToken);
    Task<AdapterResult<RemotePublicationStatus>> GetPublicationStatusAsync(AdapterContext context, string barcode, CancellationToken cancellationToken);
    Task<AdapterResult<RemoteOperationRef>> ArchiveAsync(AdapterContext context, string payloadJson, CancellationToken cancellationToken);
}

public interface IProductVisualLookupPort
{
    Task<AdapterResult<RemoteProduct?>> FindByBarcodeAsync(AdapterContext context, string barcode, CancellationToken cancellationToken);
}

// A marketplace that answers whether it holds one code (PTT AVM's BarkodKontrol), for the link verification. True or
// false only from a well-formed answer; null when the answer could not tell. A refused request is a failure, never false.
public interface IListingCodeCheckPort
{
    Task<AdapterResult<bool?>> HoldsCodeAsync(AdapterContext context, string code, CancellationToken cancellationToken);
}

// A marketplace that keeps a model family as one product under the parent barcode (PTT AVM) answers its variants'
// publication status through that product: one status per barcode asked, under the barcode as asked.
public interface IProductFamilyStatusPort
{
    Task<AdapterResult<IReadOnlyList<RemotePublicationStatus>>> GetFamilyPublicationStatusAsync(AdapterContext context, string parentBarcode, IReadOnlyList<FamilyVariantQuery> variants, CancellationToken cancellationToken);
}

// A marketplace whose own product lists carry the approval state (Pazarama's approved and unapproved lists) answers
// many products' publication status from one walk of those lists instead of one lookup per barcode. The walk stops
// after maxRequests list requests; Complete says it reached the end of both lists. A barcode it did not list is not
// in the snapshot (unknown, never "missing"): the caller asks for it on its own.
public interface IProductApprovalSnapshotPort
{
    Task<AdapterResult<ProductApprovalSnapshot>> ReadApprovalSnapshotAsync(AdapterContext context, int maxRequests, CancellationToken cancellationToken);
}

public sealed record ProductApprovalSnapshot(IReadOnlyDictionary<string, RemotePublicationStatus> ByBarcode, bool Complete, int Requests);

// A family variant asked about: its barcode and the colour and size it was sent with (null when not known), and whether
// the send's tracking result accepted it (a succeeded product job of the publication carried it; the card did not refuse it).
public sealed record FamilyVariantQuery(string Barcode, string? Color, string? Size, bool SendAccepted = false);

public interface IInventoryPricePort
{
    Task<AdapterResult<RemoteOperationRef>> PushPriceAndInventoryAsync(AdapterContext context, string payloadJson, CancellationToken cancellationToken);
}

public interface IOrderPort
{
    Task<AdapterResult<AdapterPageResult<RemoteOrder>>> PollAsync(AdapterContext context, OrderPollWindow window, AdapterPageRequest page, CancellationToken cancellationToken);
    Task<AdapterResult<RemoteOrder>> GetAsync(AdapterContext context, string externalOrderId, CancellationToken cancellationToken);
    Task<AdapterResult<RemoteOrderPackage>> GetShipmentPackageAsync(AdapterContext context, string externalPackageId, CancellationToken cancellationToken) =>
        Task.FromResult(AdapterResult<RemoteOrderPackage>.Failure(new(AdapterErrorClass.NotSupported, "ORDER_PACKAGE_READ_UNSUPPORTED", "Bu pazaryerinde paket ayrıntısı okuması desteklenmiyor.", null, null, null)));
    Task<AdapterResult<RemoteOrderPackage>> GetShipmentPackageAsync(AdapterContext context, string externalPackageId, DateTimeOffset? packageStatusOccurredAt, CancellationToken cancellationToken) =>
        GetShipmentPackageAsync(context, externalPackageId, cancellationToken);
    // What the panel already knows about an order lets an adapter ask the right place first
    // (its storefront, a date window around it) instead of searching every source.
    Task<AdapterResult<RemoteOrder>> GetAsync(AdapterContext context, string externalOrderId, OrderLookupHint? hint, CancellationToken cancellationToken) =>
        GetAsync(context, externalOrderId, cancellationToken);
    Task<AdapterResult<RemoteOrderPackage>> GetShipmentPackageAsync(AdapterContext context, string externalPackageId, PackageLookup lookup, CancellationToken cancellationToken) =>
        GetShipmentPackageAsync(context, externalPackageId, lookup.StatusOccurredAt, cancellationToken);
    // Packages of known orders that share a storefront and date window, read in one request
    // where the marketplace allows it. A package the marketplace did not return is left out.
    Task<AdapterResult<IReadOnlyList<RemoteOrder>>> GetShipmentPackagesAsync(AdapterContext context, IReadOnlyList<string> externalPackageIds, OrderLookupHint? hint, CancellationToken cancellationToken) =>
        Task.FromResult(AdapterResult<IReadOnlyList<RemoteOrder>>.Failure(new(AdapterErrorClass.NotSupported, "ORDER_PACKAGE_BATCH_READ_UNSUPPORTED", "Bu pazaryerinde toplu paket okuması desteklenmiyor.", null, null, null)));
    Task<AdapterResult<PackageActionResult>> ExecutePackageActionAsync(AdapterContext context, PackageActionCommand command, CancellationToken cancellationToken);
    Task<AdapterResult<IReadOnlyList<RemoteCargoCompany>>> GetChangeableCargoCompaniesAsync(AdapterContext context, string externalPackageId, CancellationToken cancellationToken);
    Task<AdapterResult<IReadOnlyList<RemotePackageableLine>>> GetPackageableLineItemsAsync(AdapterContext context, string externalLineItemId, CancellationToken cancellationToken);
    Task<AdapterResult<CreateOrderPackageResult>> CreateOrderPackageAsync(AdapterContext context, CreateOrderPackageCommand command, CancellationToken cancellationToken);
    Task<AdapterResult<bool>> CreateCommonLabelAsync(AdapterContext context, CommonLabelRequest request, CancellationToken cancellationToken);
    Task<AdapterResult<CommonLabelDocument>> GetCommonLabelAsync(AdapterContext context, string cargoTrackingNumber, CancellationToken cancellationToken, string format = "ZPL");
    Task<AdapterResult<StageTestOrderResult>> CreateStageTestOrderAsync(AdapterContext context, string barcode, CancellationToken cancellationToken);
}

// A read-only diagnostic (Trendyol, 11 Nov 2026): the order-number queries of getShipmentPackages and a stream window,
// answered as their bodies with the buyer's personal fields removed and only the order's own packages kept. Nothing is
// projected from it; it shows how Trendyol lists a resend ("Yeniden Gönderim") package.
public sealed record RawOrderRead(string Query, int? HttpStatus, string? ErrorCode, string? Body);

public interface IOrderRawReadPort
{
    Task<AdapterResult<IReadOnlyList<RawOrderRead>>> ReadOrderRawAsync(AdapterContext context, string orderNumber, IReadOnlyList<string> packageIds, DateTimeOffset orderedAt, DateTimeOffset streamStart, DateTimeOffset streamEnd, CancellationToken cancellationToken);
}

public interface IOrderPackageReadPort
{
    Task<AdapterResult<AdapterPageResult<RemoteOrderPackage>>> PollPackagesAsync(AdapterContext context, PackagePollWindow window, AdapterPageRequest page, CancellationToken cancellationToken);
    Task<AdapterResult<PackageTrackingStatusSnapshot>> GetPackageTrackingInfoAsync(AdapterContext context, string packageNumber, CancellationToken cancellationToken);
}

// Reads a return line's status history from the marketplace (Trendyol only); nothing is written.
public interface IReturnAuditPort
{
    Task<AdapterResult<IReadOnlyList<RemoteReturnLineAudit>>> ReturnLineAuditsAsync(AdapterContext context, string externalLineId, CancellationToken cancellationToken);
}

// Reads several return claims by their ids in one request (Trendyol getClaims claimIds, "tekil veya çoğul"); nothing is
// written. Claims the marketplace does not return are simply missing from the list.
public interface IReturnBatchReadPort
{
    Task<AdapterResult<IReadOnlyList<RemoteReturnClaim>>> GetManyAsync(AdapterContext context, IReadOnlyList<string> externalReturnIds, CancellationToken cancellationToken);
}

public interface IReturnPort
{
    Task<AdapterResult<AdapterPageResult<RemoteReturnClaim>>> PollAsync(AdapterContext context, ReturnPollWindow window, AdapterPageRequest page, CancellationToken cancellationToken);
    Task<AdapterResult<RemoteReturnClaim>> GetAsync(AdapterContext context, string externalReturnId, CancellationToken cancellationToken);
    Task<AdapterResult<IReadOnlyList<ReturnIssueReason>>> IssueReasonsAsync(AdapterContext context, CancellationToken cancellationToken);
    Task<AdapterResult<ReturnActionResult>> ExecuteAsync(AdapterContext context, ReturnActionCommand command, CancellationToken cancellationToken);
    // The carriers a denial can name for the shipment back to the buyer; only n11 asks for one (ClaimReturnDeny).
    Task<AdapterResult<IReadOnlyList<ReturnShipmentCompany>>> ReturnShipmentCompaniesAsync(AdapterContext context, CancellationToken cancellationToken) =>
        Task.FromResult(AdapterResult<IReadOnlyList<ReturnShipmentCompany>>.Success([]));
}

public sealed record QuestionPollRequest(string Kind, string? Status, DateTimeOffset? StartDate, DateTimeOffset? EndDate, int Page, int Size);
public sealed record RemoteQuestionConversation(string Author, string Text, DateTimeOffset? CreatedAt, string? RejectionReason = null);
public sealed record RemoteMarketplaceQuestion(
    string Id, string Kind, string Status, string Text, string? ProductName, string? ProductImageUrl,
    string? ProductSku, string? ProductBarcode, string? ProductModelCode, string? CustomerName,
    string? OrderNumber, DateTimeOffset? CreatedAt, DateTimeOffset? ExpiresAt,
    DateTimeOffset? LastModifiedAt, IReadOnlyList<RemoteQuestionConversation> Conversations, string? ProductUrl = null, string? CustomerKey = null, string? ProductExternalId = null, string? Subject = null);
// Received: the records the marketplace sent when the adapter left some out (one without an id); null: all are in Items.
public sealed record MarketplaceQuestionPage(IReadOnlyList<RemoteMarketplaceQuestion> Items, int Page, int TotalPages, long TotalElements,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] int? Received = null)
{
    // Whether the page is full is judged by what was sent, never by what could be used.
    [System.Text.Json.Serialization.JsonIgnore]
    public int ReceivedCount => Received ?? Items.Count;
}

public sealed record RemoteQuestionAnswerResult(bool Accepted, bool IsVerified, string? AnswerId);

// Reporting a customer question to the marketplace instead of answering it (advertising, insults, no question).
// Each marketplace says whether it takes a report over its API, which reasons the panel offers, in which states
// and what the question becomes afterwards.
public sealed record QuestionReportReason(string Code, string Label, bool NoteRequired = false);
public sealed record QuestionReportCapability(
    string PlatformCode, bool Supported, string? UnsupportedReason, IReadOnlyList<QuestionReportReason> Reasons,
    IReadOnlyList<string> AllowedStatuses, string? ResultStatus, int NoteMinLength, int NoteMaxLength, string? DocumentationUrl)
{
    public static QuestionReportCapability Unsupported(string platformCode, string reason, string? documentationUrl) =>
        new(platformCode, false, reason, [], [], null, 0, 0, documentationUrl);
}
public sealed record RemoteQuestionReport(string ReasonCode, string ReasonText, string? Note);
public sealed record RemoteQuestionReportResult(bool Accepted);
public sealed record ReportQuestionCommand(long Version, string? ReasonCode, string? Note);

public interface IQuestionPort
{
    Task<AdapterResult<MarketplaceQuestionPage>> ListQuestionsAsync(AdapterContext context, QuestionPollRequest request, CancellationToken cancellationToken);
    Task<AdapterResult<RemoteMarketplaceQuestion>> GetQuestionAsync(AdapterContext context, string questionId, string kind, CancellationToken cancellationToken);
    Task<AdapterResult<RemoteQuestionAnswerResult>> AnswerQuestionAsync(AdapterContext context, string questionId, string kind, string answer, CancellationToken cancellationToken);
    QuestionReportCapability ReportCapability(string platformCode);
    Task<AdapterResult<RemoteQuestionReportResult>> ReportQuestionAsync(AdapterContext context, string questionId, string kind, RemoteQuestionReport report, CancellationToken cancellationToken);
}

public sealed record MarketplaceQuestionView(Guid Id, Guid ConnectionId, string PlatformCode, string StoreName, string ExternalQuestionId, string Kind, string Status, string QuestionText, string? ProductName, string? ProductImageUrl, string? ProductSku, string? ProductBarcode, string? ProductModelCode, string? CustomerName, string? ExternalOrderNumber, IReadOnlyList<RemoteQuestionConversation> Conversations, DateTimeOffset? CreatedAt, DateTimeOffset? ExpiresAt, DateTimeOffset? LastRemoteModifiedAt, DateTimeOffset LastSyncedAt, long Version, string? ProductUrl = null, string? AnswerSubmissionStatus = null, string? PendingAnswerText = null, string? Subject = null);
public sealed record MarketplaceQuestionTemplateView(Guid Id, string Title, string Text, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, long Version);
public sealed record SaveQuestionTemplateCommand(string Title, string Text);
public sealed record AnswerQuestionCommand(string Text, long Version);
public sealed record QuestionSyncView(int Added, int Updated, DateTimeOffset SyncedAt, string? Error = null, AdapterError? Failure = null);
public sealed record MarketplaceQuestionSyncStateView(Guid ConnectionId, string PlatformCode, string StoreName, bool HistoryImported, DateTimeOffset? HistoryStartedAt, string ProgressStatus, int ImportedCount, DateTimeOffset? LastRunStartedAt, DateTimeOffset? LastSuccessAt, string? LastError, int ProductQuestionCount = 0, int OrderQuestionCount = 0);
public sealed record QuestionListQuery(string Kind, string? Status, string? PlatformCode, Guid? ConnectionId, DateTimeOffset? DateFrom, DateTimeOffset? DateTo, string? Search, int Page = 1, int Limit = 50, string Sort = "NEWEST");
public sealed record MarketplaceQuestionListPage(IReadOnlyList<MarketplaceQuestionView> Items, int Page, int Limit, int TotalCount)
{
    /// <summary>Unified paging (API-GUVENLIK-8): the cursor of the next page, null on the last page or where the order is not total.</summary>
    public string? NextCursor { get; init; }

    /// <summary>Unified paging: whether a page follows this one.</summary>
    public bool HasMore { get; init; }

    /// <summary>NumberedPage: the page size (the same as <see cref="Limit"/>, its older name).</summary>
    public int PageSize { get; init; }
}

public interface IMarketplaceQuestionService
{
    Task<MarketplaceQuestionListPage> ListAsync(Guid tenantId, QuestionListQuery query, CancellationToken cancellationToken);
    Task<MarketplaceQuestionView?> GetAsync(Guid tenantId, Guid id, CancellationToken cancellationToken);
    Task<IReadOnlyList<MarketplaceQuestionView>?> CustomerHistoryAsync(Guid tenantId, Guid id, CancellationToken cancellationToken);
    Task<QuestionSyncView> SyncConnectionAsync(Guid tenantId, Guid connectionId, string? kind, CancellationToken cancellationToken, JobReadRecorder? reads = null);
    Task<IReadOnlyList<MarketplaceQuestionSyncStateView>> SyncStatesAsync(Guid tenantId, CancellationToken cancellationToken);
    Task<ServiceResult<MarketplaceQuestionView>> AnswerAsync(Guid tenantId, Guid userId, Guid id, long expectedVersion, string answer, string idempotencyKey, string correlationId, CancellationToken cancellationToken);
    QuestionReportCapability ReportCapability(string platformCode);
    Task<ServiceResult<MarketplaceQuestionView>> ReportAsync(Guid tenantId, Guid userId, Guid id, ReportQuestionCommand command, string idempotencyKey, string correlationId, CancellationToken cancellationToken);
    Task<IReadOnlyList<MarketplaceQuestionTemplateView>> TemplatesAsync(Guid tenantId, CancellationToken cancellationToken);
    Task<ServiceResult<MarketplaceQuestionTemplateView>> SaveTemplateAsync(Guid tenantId, Guid? id, long? expectedVersion, SaveQuestionTemplateCommand command, CancellationToken cancellationToken);
    Task<ServiceResult<bool>> DeleteTemplateAsync(Guid tenantId, Guid id, long expectedVersion, CancellationToken cancellationToken);
}

public interface IWebhookVerifier
{
    ValueTask<AdapterResult<VerifiedWebhookEnvelope>> VerifyAsync(ReadOnlyMemory<byte> rawBody, IReadOnlyDictionary<string, string> headers, Guid connectionId, Guid subscriptionId, CancellationToken cancellationToken);
}
