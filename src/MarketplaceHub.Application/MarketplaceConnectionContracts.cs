namespace MarketplaceHub.Application;

// LastErrorCode is the last refused test or sync read (cleared by the next successful test); LastErrorAt is when the
// last job attempt failed with that code (null when no such attempt is found). DisabledAt is when it was last disabled.
// InvoiceTrackingEnabled is what counts (MarketplaceInvoiceTrackingPolicy.IsTracked): on whenever InvoiceCreationEnabled is.
public sealed record ConnectionView(Guid Id, Guid PublicId, string PlatformCode, string Environment, string DisplayName, string ExternalStoreId, string Status, string ApiVersion, DateTimeOffset? LastTestedAt, DateTimeOffset? LastSuccessAt, string? LastErrorCode, bool HasCredential, bool ExternalWritesEnabled, long Version, bool InvoiceCreationEnabled = true, string? N11ShipmentTemplate = null, int? N11PreparingDay = null, DateTimeOffset? DisabledAt = null, DateTimeOffset? LastErrorAt = null, string? WebhookNotice = null, string? WebhookNoticeCode = null, bool InvoiceTrackingEnabled = true,
    // OpensItself: the next passed test opens it (ConnectionOpeningStates). StoreIdEditable: it never passed a test, so its store number may still be
    // corrected. FirstSendState: what the first automatic price and stock send waits for, or OFF (FirstSendStates); null: it is behind the store. Check: what the
    // last test of a store that waits to be opened said (its Message only with the answer that created it), and what a creation's test said.
    bool OpensItself = false, bool StoreIdEditable = false, string? FirstSendState = null, DateTimeOffset? FirstSendAt = null, ConnectionCheckView? Check = null);
// What WebhookNotice says of the webhook after Pasife Al or activation: it did not open or close with the connection (and is
// tried again hourly), or Hepsiburada's, registered by hand, stays as it is.
public static class WebhookNoticeCodes
{
    public const string NotOpened = "WEBHOOK_NOT_OPENED";
    public const string NotClosed = "WEBHOOK_NOT_CLOSED";
    public const string ByHand = "WEBHOOK_BY_HAND";
}
public sealed record CapabilityView(string Code, string SupportLevel, string ApiVersion, string Environment, string StoreScope, string? SourceUrl, DateTimeOffset? VerifiedAt, string? ConstraintsJson, string? EvidenceNote, long Version, bool VerifiedForConnection = false);
// What the software itself is to a marketplace, the same for every tenant and never typed: the name after the seller id in Trendyol's
// User-Agent, and the integrator user a Hepsiburada seller authorises on his own panel (Entegratör Ekle).
public static class IntegratorIdentity
{
    public const string TrendyolName = "Ravencia";
    public const string HepsiburadaUsername = "ravencia_dev";
}
// Shopify: the app's Client ID and Client Secret (Dev Dashboard), or the Admin API token of an app opened before those.
public sealed record CreateConnectionCommand(string DisplayName, string Environment, string ExternalStoreId, string ApiVersion, string? PlatformCode = null, string? ShopifyAccessToken = null, string? HepsiburadaServiceKey = null, string? N11AppKey = null, string? N11AppSecret = null, string? PazaramaClientId = null, string? PazaramaClientSecret = null, string? PttAvmUsername = null, string? PttAvmPassword = null, string? ShopifyClientId = null, string? ShopifyClientSecret = null);
// N11ShipmentTemplate and N11PreparingDay are the n11 product create settings; null keeps the
// saved value and an empty template clears it.
public sealed record UpdateConnectionCommand(string DisplayName, string? Environment = null, string? ExternalStoreId = null, bool? ExternalWritesEnabled = null, bool? InvoiceCreationEnabled = null, string? N11ShipmentTemplate = null, int? N11PreparingDay = null, bool? InvoiceTrackingEnabled = null);
// Sipariş Masrafları of an own store (Shopify): what one order costs the shop. Null figures: none entered. Saved: the shop's own were saved
// (the installation's own shop is costed at its built-in figures until then).
public sealed record StoreOrderCostsView(decimal? Cargo, decimal? CardPercent, decimal? CardFixed, decimal? PlatformPercent, bool PaysReturnCargo, bool Saved, long Version);
public sealed record StoreOrderCostsCommand(decimal? Cargo, decimal? CardPercent, decimal? CardFixed, decimal? PlatformPercent, bool PaysReturnCargo);
// The figures a workspace typed for one marketplace store, for its own deal there; null: nothing typed, the panel's estimate (Panel) is used.
// CommissionRate and ServiceFeeRate in %, Cargo (one way) and ServiceFee in ₺ per order, all VAT included; a store has either ServiceFee or
// ServiceFeeRate, as its marketplace charges. PaysReturnCargo false: a return's cargo costs the shop nothing. Version 0: nothing saved yet.
public sealed record StoreCostFiguresView(decimal? CommissionRate, decimal? Cargo, decimal? ServiceFee, decimal? ServiceFeeRate, bool? PaysReturnCargo, StoreCostEstimatesView Panel, long Version);
// CommissionRate: the store's average over its recent order lines (null: no line carries one). Cargo: a Trendyol store's amount, learned from its
// recent cargo invoices (CargoLearned) or, when it never had one, the starting amount; null when its last invoice is too old and on a
// marketplace whose cargo goes by the parcel's desi and carrier.
public sealed record StoreCostEstimatesView(decimal? CommissionRate, decimal? Cargo, bool CargoLearned, decimal? ServiceFee, decimal? ServiceFeeRate);
public sealed record StoreCostFiguresCommand(decimal? CommissionRate, decimal? Cargo, decimal? ServiceFee, decimal? ServiceFeeRate, bool? PaysReturnCargo);
// The stores with something typed, for the price calculator. OnlyStore: the workspace has no other store on that marketplace, so a price
// that names no store may take the figures.
public sealed record StoreCostFiguresListView(IReadOnlyList<StoreCostFiguresItemView> Items);
public sealed record StoreCostFiguresItemView(Guid ConnectionId, string PlatformCode, decimal? CommissionRate, decimal? Cargo, decimal? ServiceFee, decimal? ServiceFeeRate, bool OnlyStore);
public sealed record CredentialCommand(
    string? ApiKey,
    string? ApiSecret,
    string? Email = null,
    string? Password = null,
    string? ShopifyAccessToken = null,
    string? HepsiburadaServiceKey = null,
    string? PttAvmUsername = null,
    string? PttAvmPassword = null,
    string? ShopifyClientId = null,
    string? ShopifyClientSecret = null);
public sealed record SyncPolicyView(
    Guid Id,
    string ResourceType,
    int IntervalSeconds,
    int OverlapSeconds,
    int JitterSeconds,
    bool Enabled,
    long Version,
    DateTimeOffset? LastSuccessAt = null,
    DateTimeOffset? LastModifiedWatermark = null,
    string HealthStatus = "OFFLINE",
    DateTimeOffset? LastAttemptAt = null,
    int ConsecutiveFailureCount = 0,
    int LastRequestCount = 0,
    int LastReceivedCount = 0,
    int LastChangedCount = 0,
    int LastInsertedCount = 0,
    int LastUpdatedCount = 0,
    int LastSkippedCount = 0,
    int LastFailedCount = 0,
    int LastRetryCount = 0,
    int LastRateLimitCount = 0,
    string RecoveryGapStatus = "UNKNOWN",
    double? RecoveryGapDays = null,
    bool RequiresExternalWrites = false,
    long? LastDurationMs = null,
    int ConnectionBacklogCount = 0,
    DateTimeOffset? ConnectionOldestBacklogAt = null,
    int ConnectionManualReviewCount = 0,
    int ConnectionDeadJobCount24h = 0,
    DateTimeOffset? LastCursorAdvancedAt = null,
    DateTimeOffset? CursorStagnantSince = null,
    string CursorProgressStatus = "UNKNOWN",
    SyncCadenceView? Cadence = null);
// The cadence the scheduler keeps for a policy (SyncCadencePolicy): the interval of this pass, the bounds a user may
// choose within and why, and the idle rule. Null on policies without a user-chosen cadence.
public sealed record SyncCadenceView(
    int EffectiveIntervalSeconds,
    int DefaultIntervalSeconds,
    int MinimumIntervalSeconds,
    int MaximumIntervalSeconds,
    string Basis,
    string? IdleKind,
    bool IdleBackoffEnabled,
    int? IdleIntervalSeconds,
    int? DefaultIdleIntervalSeconds,
    bool IdleActive,
    bool StageFloor,
    // Why the scheduler does not queue the flow right now (no open return, price/stock writes off); null when it runs.
    string? HeldReason = null);
// ResetToDefault puts the application default cadence back (the given cadence is ignored) and lets later
// default changes reach the policy again. Null idle fields keep what the policy has; an idle interval of 0 puts the
// application's back.
public sealed record UpdateSyncPolicyCommand(int IntervalSeconds, int OverlapSeconds, int JitterSeconds, bool Enabled, bool ResetToDefault = false, bool? IdleBackoffEnabled = null, int? IdleIntervalSeconds = null);
// The external write switches of one connection changed together (the automatic price/stock pair): each policy with
// the version the panel holds; all change or none does.
public sealed record UpdateExternalWriteGroupCommand(bool Enabled, IReadOnlyList<ExternalWriteGroupPolicy> Policies);
public sealed record ExternalWriteGroupPolicy(string ResourceType, long Version);
public sealed record WebhookSubscriptionView(Guid Id, string AuthenticationType, string Status, string? ExternalSubscriptionId, DateTimeOffset? VerifiedAt, DateTimeOffset? LastReceivedAt, long Version);
public sealed record CreateWebhookSubscriptionCommand(string AuthenticationType, string? Username, string? Password, string? ApiKey);

// A webhook as the marketplace lists it. Status: ACTIVE or PASSIVE (Trendyol passivates a
// webhook whose deliveries keep failing).
// Topic is the event a Shopify subscription delivers (Trendyol lists one webhook for all events).
public sealed record RemoteWebhook(string Id, string? Url, string Status, string? Username, string? Topic = null);

// Registers the panel's order-notification endpoint at a marketplace. Called only when a user
// turns notifications on or off, and by the worker to reactivate a webhook the marketplace passivated.
public interface IWebhookRegistrationPort
{
    Task<AdapterResult<IReadOnlyList<RemoteWebhook>>> ListWebhooksAsync(AdapterContext context, CancellationToken cancellationToken);
    Task<AdapterResult<string>> CreateWebhookAsync(AdapterContext context, string url, string username, string password, CancellationToken cancellationToken);
    Task<AdapterResult<bool>> DeleteWebhookAsync(AdapterContext context, string externalId, CancellationToken cancellationToken);
    Task<AdapterResult<bool>> ActivateWebhookAsync(AdapterContext context, string externalId, CancellationToken cancellationToken);
    // Sets a webhook passive at the marketplace, keeping its id and address (Trendyol's deactivate service). A marketplace
    // without a passive state answers NotSupported; the caller then removes the registration instead.
    Task<AdapterResult<bool>> DeactivateWebhookAsync(AdapterContext context, string externalId, CancellationToken cancellationToken) =>
        Task.FromResult(AdapterResult<bool>.Failure(new(AdapterErrorClass.NotSupported, "WEBHOOK_DEACTIVATE_UNSUPPORTED", "Bu pazaryerinde webhook pasife alınamaz.", null, null, null)));

    // Recreates the parts of a registration the marketplace removed (Shopify drops a subscription
    // after repeated failed deliveries). Returns the new external id, or null when nothing changed.
    Task<AdapterResult<string?>> RestoreMissingWebhooksAsync(AdapterContext context, string externalId, CancellationToken cancellationToken) =>
        Task.FromResult(AdapterResult<string?>.Success(null));
}

// State: UNSUPPORTED, OFF, ACTIVE, PASSIVE (the marketplace stopped delivering), MISSING (the
// marketplace no longer has it), or UNKNOWN (the marketplace could not be asked).
// PreviousPreparedAt: a closed Hepsiburada definition that can be made the active one again (when it was
// prepared), shown while the current one has received nothing. AdoptableFrom: an active Hepsiburada definition of an
// inactive Hepsiburada connection (a test store) that can be moved here with its address and password, shown likewise.
public sealed record InstantNotificationView(
    string State,
    string? Endpoint,
    DateTimeOffset? RegisteredAt,
    DateTimeOffset? LastReceivedAt,
    int ReceivedLast24Hours,
    string? Message,
    WebhookSetupInstructions? Setup = null,
    DateTimeOffset? LastRejectedAt = null,
    string? LastRejectedReason = null,
    DateTimeOffset? PreviousPreparedAt = null,
    WebhookAdoptableDefinition? AdoptableFrom = null,
    // A Shopify webhook opened without the app's secret key: its deliveries are admitted by the secret address and the
    // store name alone (no signature). The panel asks the seller to reopen it with the key.
    bool RouteOnly = false,
    // When the definition PreviousPreparedAt names last received a notification (null: it never did), so the panel
    // says which definition comes back.
    DateTimeOffset? PreviousLastReceivedAt = null,
    // The last call Hepsiburada made to that definition's address while it was closed (it still uses it), and when the
    // user closed it by hand (Webhook'u Kapat), so the panel warns before bringing back one closed on purpose.
    DateTimeOffset? PreviousLastRefusedAt = null,
    DateTimeOffset? PreviousClosedByHandAt = null);

public sealed record WebhookAdoptableDefinition(string ConnectionName, string Environment, DateTimeOffset PreparedAt);

// What the seller sends a marketplace that registers webhooks by hand (Hepsiburada): the base
// address with its secret route, the Basic Auth user and password, and the paths it calls.
// Shown once, when prepared; the panel keeps only hashes and protected copies.
public sealed record WebhookSetupInstructions(string Environment, string BaseUrl, string Username, string Password, IReadOnlyList<string> Paths);

public interface IInstantNotificationService
{
    Task<ServiceResult<InstantNotificationView>> StatusAsync(Guid tenantId, Guid connectionId, string correlationId, CancellationToken cancellationToken);
    // clientSecret: the Shopify app's client secret, with which Shopify signs its notifications.
    Task<ServiceResult<InstantNotificationView>> EnableAsync(Guid tenantId, Guid connectionId, string correlationId, CancellationToken cancellationToken, string? clientSecret = null);
    Task<ServiceResult<InstantNotificationView>> DisableAsync(Guid tenantId, Guid connectionId, string correlationId, CancellationToken cancellationToken);
    // Bağlantıyı Sil: DisableAsync for a connection being deleted. The one webhook removal that goes to the marketplace with
    // the external write switches off (owner, 11 Dec 2026), so a deleted connection's address is not called any more.
    Task<ServiceResult<InstantNotificationView>> RemoveForDeletedConnectionAsync(Guid tenantId, Guid connectionId, string correlationId, CancellationToken cancellationToken);
    // Hepsiburada: makes the last closed definition (the address and password Hepsiburada was given) the active one
    // again, closing a newer one that has received nothing.
    // expectedPreparedAt: the PreviousPreparedAt the panel showed; another definition chosen by now answers 409.
    Task<ServiceResult<InstantNotificationView>> RestorePreviousAsync(Guid tenantId, Guid connectionId, DateTimeOffset? expectedPreparedAt, string correlationId, CancellationToken cancellationToken);
    // Hepsiburada: moves the active definition of an inactive Hepsiburada connection here, keeping the address, user and
    // password Hepsiburada was given; the current definition is closed and can be restored.
    Task<ServiceResult<InstantNotificationView>> AdoptFromInactiveAsync(Guid tenantId, Guid connectionId, string correlationId, CancellationToken cancellationToken);
    // Reactivates registered webhooks the marketplace passivated (for example after the server was off).
    Task<int> ReactivatePassiveAsync(CancellationToken cancellationToken);
    // Pasife Al: closes the connection's webhook at the marketplace (Trendyol, Shopify) and keeps it to open again. Returns
    // a note for the user when it could not be closed (or is Hepsiburada's, which is registered by hand), else null.
    Task<string?> PauseForInactiveConnectionAsync(Guid tenantId, Guid connectionId, string correlationId, CancellationToken cancellationToken);
    // Activation: opens the webhook Pasife Al closed again. Returns a warning when it could not, else null.
    Task<string?> ResumeAfterActivationAsync(Guid tenantId, Guid connectionId, string correlationId, CancellationToken cancellationToken);
    // The hourly retry of a failed close or opening; returns how many went through.
    Task<int> RetryConnectionWebhooksAsync(CancellationToken cancellationToken);
}
public sealed record CreatedWebhookSubscription(WebhookSubscriptionView Subscription, Guid ConnectionPublicId, string RouteToken);
public sealed record DeleteConnectionCommand(string Confirmation, string? Password = null, string? Code = null, string? RecoveryCode = null);
public sealed record OperationalDataResetView(
    int Products,
    int Orders,
    int Returns,
    int Invoices,
    int Categories = 0,
    int Brands = 0,
    int Options = 0,
    int CategoryAttributes = 0,
    bool ConnectionDeleted = false,
    // A connection reset keeps the issued invoices (fiscal records; deleting them would let the orders be invoiced
    // again) and the orders and returns they belong to, and says how many it kept.
    int KeptIssuedInvoices = 0,
    int CommissionTariffs = 0,
    int PromotionOffers = 0,
    // Bağlantıyı Sil: set when the order notification registered at the marketplace could not be removed from here
    // (a failed call, or Hepsiburada's hand registration), saying what the seller still has to do there.
    string? WebhookNotice = null);

// Bağlantıyı Sil before it runs: the products that go (linked to this connection alone) and the linked ones that stay:
// another connection still has them or one of their variants, or this one had only a variant link to them.
public sealed record ConnectionDeletePreviewView(int RemovedProducts, int KeptProducts);

// What a reset would remove, scope by scope, shown before it runs.
public sealed record DataResetCountView(string Scope, int Count);

// A connection's full reset: what it removes (issued invoices included), the linked products it keeps (used by another
// connection or created on the panel; only their link to this connection goes) and the reset job when one is queued or
// running.
public sealed record FullResetConnectionCommand(string? Confirmation, string? Password = null, string? Code = null, string? RecoveryCode = null);
public sealed record ConnectionFullResetJobView(Guid JobId, string Status, string? ProgressLabel, int? ProgressPercent, DateTimeOffset CreatedAt);
public sealed record ConnectionFullResetView(IReadOnlyList<DataResetCountView> Items, int KeptProducts, ConnectionFullResetJobView? Job);

public interface IOperationalDataMaintenanceService
{
    Task<ServiceResult<ConnectionFullResetView>> FullResetAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken);
    Task<ServiceResult<ConnectionFullResetView>> RequestFullResetAsync(Guid tenantId, Guid actorUserId, Guid connectionId, long expectedVersion, FullResetConnectionCommand command, string correlationId, CancellationToken cancellationToken);
    // The reset job's work (ConnectionFullResetJobHandler); jobId is the running job, which stays.
    Task<JobOutcome> RunFullResetAsync(Guid tenantId, Guid connectionId, Guid? jobId, CancellationToken cancellationToken);
    Task<ServiceResult<ConnectionDeletePreviewView>> DeletePreviewAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken);
    Task<ServiceResult<OperationalDataResetView>> DeleteConnectionAsync(Guid tenantId, Guid actorUserId, Guid connectionId, long expectedVersion, DeleteConnectionCommand command, string correlationId, CancellationToken cancellationToken);
}

// G: the automatic price/stock pipeline of each marketplace connection, as the monitor panel shows it.
// AcknowledgedAt: the job's "Görüldü" in the failed-pushes list (null when unseen, and always in the monitor's LatestFailure).
public sealed record PriceStockPushFailureView(Guid JobId, string? ErrorCode, string? ErrorSummary, string Status, DateTimeOffset? At, DateTimeOffset? AcknowledgedAt = null);
public sealed record PriceStockOfferIssueView(string Code, string Summary, DateTimeOffset LastSeenAt);
public sealed record PriceStockConnectionMonitorView(
    Guid ConnectionId,
    string PlatformCode,
    string DisplayName,
    string Status,
    bool MasterSwitchOn,
    bool PriceWriteEnabled,
    bool StockWriteEnabled,
    bool AutomaticWritesOpen,
    DateTimeOffset? LastSuccessfulPushAt,
    int QueuedJobs,
    int WaitingForOrderRead,
    int FailedPushes7d,
    int ManualReviewPushes,
    int InvalidOffers,
    int NotFoundLinks,
    int RejectedLinks,
    PriceStockPushFailureView? LatestFailure,
    IReadOnlyList<PriceStockOfferIssueView> InvalidOfferSamples,
    // Where new orders come from (WebhookPollingPolicy.OrderSource*), the last notification received and the cadence
    // the scheduled order read actually runs at (null when the connection's order read is off).
    string OrderSource,
    DateTimeOffset? LastNotificationAt,
    int? OrderReadIntervalSeconds,
    // The panel products behind NotFoundLinks and RejectedLinks, so the seller can see which listings the marketplace
    // no longer holds (most first, at most PriceStockMonitorService.LostListingProductLimit).
    IReadOnlyList<PriceStockLostListingView> LostListings,
    // Problems still open that the owner marked "Görüldü" (owner, 3 Dec 2026): they are in none of the counts above and
    // never colour the row; the Sorun cell shows them calmly ("3 görüldü") and its window lists them under Görülenler.
    int SeenFailedPushes = 0,
    int SeenLinks = 0,
    int SeenManualReviewPushes = 0,
    // Links the owner removed ("Eşleştirmeyi Kaldır", UNLINKED): no problem, never counted; listed for "Eşleştirmeyi Geri Al".
    int UnlinkedLinks = 0,
    // Its automatic writes are on for its owner and wait for the first read (FirstSendStates).
    bool FirstSendWaits = false);
// One panel product whose linked variant codes the marketplace no longer holds (NOT_FOUND) or refused (REJECTED):
// its title, how many of its variants, their stock codes in order and when the first of them broke.
public sealed record PriceStockLostListingView(Guid ProductId, string Title, string HealthStatus, int Variants, IReadOnlyList<string> Skus, DateTimeOffset? Since);
public sealed record PriceStockMonitorView(DateTimeOffset GeneratedAt, IReadOnlyList<PriceStockConnectionMonitorView> Connections);
public sealed record PriceStockEmergencyStopView(int ConnectionsStopped, int PoliciesDisabled, int JobsCancelled);

// The reasons an automatic price/stock send leaves an offer out (PriceInventoryComposer refusals). Every one of them is
// listed in each invalid-offers answer (ReasonCodes) so the panel can put each in words; ReasonSummary is the sentence
// the composer wrote for that offer.
public static class PriceStockOfferIssueCodes
{
    public const string ChannelOfferInvalid = "CHANNEL_OFFER_INVALID";
    public const string HepsiburadaListingLinkRequired = "HEPSIBURADA_LISTING_LINK_REQUIRED";
    // The stock code Hepsiburada lists the variant under has a space or stands on another listing too: its upload would refuse the whole file.
    public const string HepsiburadaListingCodeInvalid = "HEPSIBURADA_LISTING_CODE_INVALID";
    public const string PazaramaBarcodeInvalid = "PAZARAMA_BARCODE_INVALID";
    // A PttAVM product with variants whose product code the panel does not hold: one issue per product, on its first variant.
    public const string PttAvmProductCodeMissing = "PTTAVM_PRODUCT_CODE_MISSING";
    // Two variants of a PttAVM product would go under one colour and size, so the product stays out: one issue, on the first of the two.
    public const string PttAvmVariantNameRepeated = "PTTAVM_VARIANT_NAME_REPEATED";
    // Not a refusal of a send, so not in All: a comparison read found the listing on sale with more stock than the panel holds,
    // and the panel sends it none (no offer, or a paused one). The invalid-offers list shows it under ChannelOfferInvalid.
    public const string MarketplaceStockUnsent = "MARKETPLACE_STOCK_UNSENT";
    public static IReadOnlyList<string> All { get; } = [ChannelOfferInvalid, HepsiburadaListingLinkRequired, HepsiburadaListingCodeInvalid, PazaramaBarcodeInvalid, PttAvmProductCodeMissing,
        PttAvmVariantNameRepeated];
    public static bool IsOfferProblem(string? code) => code is not null && All.Contains(code);
}

// One offer the automatic send leaves out (an open offer issue of the connection): the panel variant, its product, the
// panel and offer prices and the composer's reason. A variant with no offer row has no offer id or offer prices.
public sealed record PriceStockInvalidOfferView(
    Guid? OfferId,
    Guid VariantId,
    Guid? ProductId,
    string? Sku,
    string? Barcode,
    string? ProductTitle,
    string? VariantLabel,
    string ReasonCode,
    string ReasonSummary,
    decimal? PanelListPrice,
    decimal? PanelSalePrice,
    decimal? OfferListPrice,
    decimal? OfferSalePrice,
    string? Currency,
    DateTimeOffset LastSeenAt);
public sealed record PriceStockReasonCountView(string Code, int Count);
// TotalCount is the monitor's InvalidOffers for the connection (every open offer issue, same rule); FilteredCount is what
// search and reason leave, which the pages cover. Reasons counts every open issue by code, before the filters.
public sealed record PriceStockInvalidOffersView(
    IReadOnlyList<PriceStockInvalidOfferView> Items,
    int Page,
    int PageSize,
    int TotalCount,
    int FilteredCount,
    IReadOnlyList<PriceStockReasonCountView> Reasons,
    IReadOnlyList<string> ReasonCodes);
// "Sorun Yok" over offers of the invalid-offers list (owner, 24 Nov 2026): their open issues are resolved in the panel only,
// nothing is sent. Marked: the open issues it resolved; AlreadyClosed: the named offers with no open issue (resolved
// already, by an earlier mark or by the system), which a repeat of the same request finds.
public sealed record PriceStockOfferNoProblemCommand(IReadOnlyList<Guid> VariantIds);
public sealed record PriceStockOfferNoProblemView(int Marked, int AlreadyClosed);
// The monitor's FailedPushes7d (kind "failed": blocked or dead in the last 7 days) or ManualReviewPushes (kind
// "manual-review"), newest first; TotalCount is that monitor number.
// TotalCount: every open send of the kind, seen or not (seen ones last); UnseenCount: those the monitor counts.
public sealed record PriceStockFailedPushesView(IReadOnlyList<PriceStockPushFailureView> Items, int Page, int PageSize, int TotalCount, int UnseenCount = 0);
// One variant link the marketplace no longer holds (NOT_FOUND) or refused (REJECTED); product fields are null when the
// variant or its card is gone.
// AcknowledgedAt/AcknowledgedByName: the owner's "Görüldü" on the link (plan 2 Dec 2026, decision 3): the row stays listed
// (faded) but leaves the monitor's numbers; it holds until the link breaks again. ExternalId/HealthReason: the code the
// link holds and why it broke.
public sealed record PriceStockLostLinkView(Guid VariantId, Guid? ProductId, string? Sku, string? Barcode, string? ProductTitle, string? VariantLabel, string HealthStatus, DateTimeOffset? Since,
    string? ExternalId = null, string? HealthReason = null, DateTimeOffset? AcknowledgedAt = null, string? AcknowledgedByName = null);
// TotalCount: every broken link of the asked health, seen or not (the window lists them all). UnseenCount: those not
// marked "Görüldü", which is the monitor's NotFoundLinks or RejectedLinks (both when no health is asked).
public sealed record PriceStockLostLinksView(IReadOnlyList<PriceStockLostLinkView> Items, int Page, int PageSize, int TotalCount, int UnseenCount = 0);
// The lost-links window's row actions, over variants of one connection (at most PriceStockLostLinkActionLimit).
public sealed record PriceStockLostLinksCommand(IReadOnlyList<Guid> VariantIds);
// CutNotFound: the link of a code the marketplace says it does not hold is cut; left out, the lookup only heals.
public sealed record PriceStockLostLinksLookupCommand(IReadOnlyList<Guid> VariantIds, bool CutNotFound = false);
// "Görüldü" / its "Geri Al": Changed rows marked or unmarked, Unchanged already so, NotBroken named variants whose link is
// healthy or gone (nothing to mark).
public sealed record PriceStockLostLinksAcknowledgeView(int Changed, int Unchanged, int NotBroken);
// "Eşleştirmeyi Kaldır" / "Eşleştirmeyi Geri Al": Removed links changed (each with an audit record), NotBroken named variants
// whose link was not in the state the action takes (healthy, gone, already removed), which are left alone. Nothing is sent.
public sealed record PriceStockLostLinksUnlinkView(int Removed, int NotBroken);
// "Eşleştirmeyi Dene": JobId the lookup that asks the marketplace about the Asked links (null when none is asked now);
// AskedRecently links left out because they were asked about just before (ListingVerificationPolicy.ManualLookupDueAt); NextAt when the
// press may be repeated; NotAskable named variants whose link is not broken, or whose publication is on its way.
public sealed record PriceStockLostLinksLookupView(Guid? JobId, int Asked, int AskedRecently, int NotAskable, DateTimeOffset? NextAt);

public interface ILostLinkLookupService
{
    // Asks the marketplace once more, by the nightly lookup's own rules, whether it holds the named broken links of the connection.
    // One LISTING_LOOKUP job, nothing is written to the marketplace; with cutNotFound a code it says it does not hold has
    // its link cut in the panel. A repeat while it is open answers with that job.
    Task<ServiceResult<PriceStockLostLinksLookupView>> RequestAsync(Guid tenantId, Guid userId, Guid connectionId, IReadOnlyList<Guid> variantIds, bool cutNotFound, string correlationId, CancellationToken cancellationToken);

    // The same press on variants that have no link there: the marketplace is asked for the panel's codes and what Ürün Eşleme's rules link
    // is linked. Nothing is sent, no product, price or stock of the panel is written. NotAskable: variants with a link, cut ones too, of a
    // draft card, or whose publication is on its way.
    Task<ServiceResult<PriceStockLostLinksLookupView>> RequestMatchAsync(Guid tenantId, Guid userId, Guid connectionId, IReadOnlyList<Guid> variantIds, string correlationId, CancellationToken cancellationToken);
}

public interface IPriceStockMonitorService
{
    Task<PriceStockMonitorView> MonitorAsync(Guid tenantId, CancellationToken cancellationToken);
    // The detail lists behind the monitor's numbers for one connection, read-only, page 1-based. CONNECTION_NOT_FOUND
    // (404) for a connection the monitor does not show (another tenant's, deleted, not a marketplace).
    Task<ServiceResult<PriceStockInvalidOffersView>> InvalidOffersAsync(Guid tenantId, Guid connectionId, string? search, string? reason, int page, int pageSize, CancellationToken cancellationToken);
    // "Sorun Yok": resolves the open offer issues of the named variants on the connection, with the offer values as the
    // mark's fingerprint and one audit record each (who, when). Changes panel records only. Idempotent.
    Task<ServiceResult<PriceStockOfferNoProblemView>> MarkOffersNoProblemAsync(Guid tenantId, Guid connectionId, IReadOnlyList<Guid> variantIds, Guid actorUserId, string correlationId, CancellationToken cancellationToken);
    Task<ServiceResult<PriceStockFailedPushesView>> FailedPushesAsync(Guid tenantId, Guid connectionId, string? kind, int page, int pageSize, CancellationToken cancellationToken);
    Task<ServiceResult<PriceStockLostLinksView>> LostLinksAsync(Guid tenantId, Guid connectionId, string? health, int page, int pageSize, CancellationToken cancellationToken,
        IReadOnlyCollection<Guid>? productIds = null);
    // "Görüldü" (clear: its "Geri Al") on broken links of the connection: the link's LISTING_MISSING issue carries the mark;
    // one audit record each. Panel records only. Idempotent.
    Task<ServiceResult<PriceStockLostLinksAcknowledgeView>> AcknowledgeLostLinksAsync(Guid tenantId, Guid connectionId, IReadOnlyList<Guid> variantIds, bool clear, Guid actorUserId, string correlationId, CancellationToken cancellationToken);
    // "Eşleştirmeyi Kaldır": the named broken (NOT_FOUND / REJECTED) links of the connection become UNLINKED (kept, left out
    // of every send, never revived by a read), one audit record each, their issues closed. Never automatic; nothing is sent.
    Task<ServiceResult<PriceStockLostLinksUnlinkView>> UnlinkLostLinksAsync(Guid tenantId, Guid connectionId, IReadOnlyList<Guid> variantIds, Guid actorUserId, string correlationId, CancellationToken cancellationToken);
    // "Eşleştirmeyi Geri Al": the named UNLINKED links of the connection take back the state they had (NOT_FOUND or REJECTED),
    // with one audit record each. Never automatic; nothing is sent.
    Task<ServiceResult<PriceStockLostLinksUnlinkView>> RelinkLostLinksAsync(Guid tenantId, Guid connectionId, IReadOnlyList<Guid> variantIds, Guid actorUserId, string correlationId, CancellationToken cancellationToken);
    // "Tüm Otomatik Yazmaları Durdur": every connection's PRICE_WRITE and STOCK_WRITE off and every queued price/stock
    // job cancelled, in one save. Switching them on again takes a new baseline (decision B).
    Task<PriceStockEmergencyStopView> StopAllAutomaticWritesAsync(Guid tenantId, Guid actorUserId, string correlationId, CancellationToken cancellationToken);
}

public interface IMarketplaceConnectionService
{
    Task<PageResult<ConnectionView>> ListAsync(Guid tenantId, int limit, string? after, CancellationToken cancellationToken);
    Task<ServiceResult<ConnectionView>> CreateAsync(Guid tenantId, CreateConnectionCommand command, CancellationToken cancellationToken);
    Task<ServiceResult<ConnectionView>> GetAsync(Guid tenantId, Guid id, CancellationToken cancellationToken);
    // elevated: the caller is an owner or administrator. Only they may change whether the panel writes to the marketplace or
    // creates invoices; other edits stay open to operations (G5). Nobody moves a connection to another environment or
    // store: that is a new connection (CONNECTION_SCOPE_IMMUTABLE).
    Task<ServiceResult<ConnectionView>> UpdateAsync(Guid tenantId, Guid id, long expectedVersion, UpdateConnectionCommand command, CancellationToken cancellationToken, bool elevated = true);
    Task<ServiceResult<ConnectionView>> RotateCredentialAsync(Guid tenantId, Guid id, long expectedVersion, CredentialCommand command, CancellationToken cancellationToken);
    Task<ServiceResult<Guid>> EnqueueInitialDataSyncAsync(Guid tenantId, Guid id, string idempotencyKey, long expectedVersion, string correlationId, CancellationToken cancellationToken);
    Task<ServiceResult<ConnectionView>> SetActiveAsync(Guid tenantId, Guid id, long expectedVersion, bool active, CancellationToken cancellationToken);
    Task<ServiceResult<IReadOnlyList<CapabilityView>>> CapabilitiesAsync(Guid tenantId, Guid id, CancellationToken cancellationToken);
    Task<ServiceResult<IReadOnlyList<SyncPolicyView>>> SyncPoliciesAsync(Guid tenantId, Guid id, CancellationToken cancellationToken);
    Task<ServiceResult<SyncPolicyView>> UpsertSyncPolicyAsync(Guid tenantId, Guid id, string resourceType, long? expectedVersion, UpdateSyncPolicyCommand command, CancellationToken cancellationToken, bool elevated = true, Guid? actorUserId = null);
    Task<ServiceResult<IReadOnlyList<SyncPolicyView>>> UpdateExternalWriteGroupAsync(Guid tenantId, Guid id, UpdateExternalWriteGroupCommand command, CancellationToken cancellationToken, bool elevated = true, Guid? actorUserId = null);
    Task<ServiceResult<CreatedWebhookSubscription>> CreateWebhookAsync(Guid tenantId, Guid id, CreateWebhookSubscriptionCommand command, CancellationToken cancellationToken);
    Task<ServiceResult<WebhookSubscriptionView>> RevokeWebhookAsync(Guid tenantId, Guid id, Guid subscriptionId, CancellationToken cancellationToken);
}
