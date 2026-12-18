using MarketplaceHub.Domain;

namespace MarketplaceHub.Application;

public static class InvoicingJobTypes
{
    public const string ConnectionTest = "EFATURAM_CONNECTION_TEST";
    public const string InvoiceSubmit = "INVOICE_SUBMIT";
    public const string InvoiceReconcile = "INVOICE_RECONCILE";
    public const string InvoiceDocumentFetch = "INVOICE_DOCUMENT_FETCH";
    public const string MarketplaceDelivery = "INVOICE_MARKETPLACE_DELIVERY";
    public const string ManualOrderInvoiceDelivery = "MANUAL_ORDER_INVOICE_DELIVERY";
    public const string InvoiceCancellation = "INVOICE_CANCELLATION";
    public const string InvoiceDueScan = "INVOICE_DUE_SCAN";
    public const string StageCapabilityProbe = "EFATURAM_STAGE_CAPABILITY_PROBE";

    // Every job type InvoicingJobProcessor runs: the worker routes exactly these to it (ARC-006, 6 Dec 2026: the worker kept
    // its own hand-written copy of this list, so a type added in one place only would have died UNSUPPORTED_JOB_TYPE).
    public static readonly IReadOnlyList<string> All =
        [ConnectionTest, InvoiceSubmit, InvoiceReconcile, InvoiceDocumentFetch, MarketplaceDelivery, ManualOrderInvoiceDelivery, InvoiceCancellation, InvoiceDueScan, StageCapabilityProbe];

    public static bool IsInvoicingJob(string jobType) => All.Contains(jobType, StringComparer.Ordinal);
}

public static class InvoicingCapabilities
{
    public const string ConnectionTest = "CONNECTION_TEST";
    public const string InvoiceSubmit = "INVOICE_SUBMIT";
    public const string InvoiceStatusRead = "INVOICE_STATUS_READ";
    public const string InvoiceDocumentRead = "INVOICE_DOCUMENT_READ";
    public const string InvoiceCancel = "INVOICE_CANCEL";
    public const string InvoiceDeliver = "INVOICE_DELIVER";
}

public static class OneTimeInvoiceDeliveryPolicy
{
    public const string TargetOrderNumber = "4480000001";
    public const string PriorNoWriteFailureCode = "HEPSIBURADA_CAPABILITY_NOT_ENABLED";
    public const string DeliveryAlreadyFailedErrorCode = "DELIVERY_ALREADY_FAILED";

    public static bool IsAuthorizedTarget(string? orderNumber) =>
        orderNumber is TargetOrderNumber or "4030000001";

    public static bool IsAuthorizedStageDocument(string? orderNumber, Guid invoiceId) =>
        orderNumber == "4030000001" && invoiceId == Guid.Parse("01a125c4-a478-74a8-8865-943228b09515")
        || orderNumber == TargetOrderNumber && invoiceId == Guid.Parse("01a121b0-28bf-7bc7-9e3e-0c1ca397c0ae");

    public static bool IsEligibleSourceFailure(string? latestErrorCode, bool hasPriorNoWriteAttempt) =>
        latestErrorCode == InvoiceMarketplaceRetryPolicy.RepeatedRemoteFailure
        || string.Equals(latestErrorCode, PriorNoWriteFailureCode, StringComparison.Ordinal)
        || string.Equals(latestErrorCode, DeliveryAlreadyFailedErrorCode, StringComparison.Ordinal)
            && hasPriorNoWriteAttempt;

    public static bool IsSafePriorFailure(string? status, string? errorCode, string? externalReference) =>
        string.Equals(status, "FAILED", StringComparison.Ordinal)
        && (errorCode == PriorNoWriteFailureCode || errorCode == InvoiceMarketplaceRetryPolicy.RepeatedRemoteFailure)
        && string.IsNullOrWhiteSpace(externalReference);
}

public sealed record InvoiceSubmission(Guid InvoiceId, string LocalReferenceId, string InvoiceType, string Currency, string PayloadJson, string RequestHash);
public sealed record InvoiceSubmissionResult(string ExternalReference, string? InvoiceNumber, string? EttnUuid, string RawStatus, string? RemoteRequestId);
public sealed record ExternalInvoiceReference(string ExternalReference, string? EttnUuid, string? InvoiceType = null);
public sealed record InvoiceRemoteStatus(string ExternalReference, string RawStatus, string CanonicalStatus, string? InvoiceNumber, string? EttnUuid, bool IsTerminal, string? GibStatus = null, int? GibStatusCode = null);
public sealed record RemoteInvoiceDocument(string DocumentKind, string MimeType, string FileName, byte[] Content, string? ExternalDocumentId, string? PermanentUrl = null);
public sealed record InvoiceCancellation(string ExternalReference, string? EttnUuid, string Reason);
public sealed record InvoiceCancellationResult(string ExternalReference, string RawStatus, string CanonicalStatus, bool IsTerminal);
// StoreFrontCode: the stored storefront of the package's order (Trendyol sends it as the storeFrontCode header; null = TR).
public sealed record InvoiceDeliveryCommand(string ExternalPackageId, string DeliveryType, string PayloadJson, string RequestHash, string? StoreFrontCode = null);
public sealed record InvoiceDeliveryResult(
    string ExternalReference,
    string RawStatus,
    bool SameAttemptVerified = false,
    string? VerifiedInvoiceNumber = null,
    string? VerifiedInvoiceLink = null);
public sealed record ExternalInvoiceDeliveryReference(
    string ExternalReference,
    string? OrderNumber = null,
    string? ExternalOrderId = null,
    string? InvoiceNumber = null,
    string? InvoiceLink = null,
    // Where the package can be found (order date, storefront, last status time), so a marketplace that
    // searches by date window and storefront reads the right one instead of trying them all.
    PackageLookup? Lookup = null);
public sealed record InvoiceDeliveryStatus(
    string ExternalReference,
    string RawStatus,
    bool IsTerminal,
    string? VerifiedInvoiceNumber = null,
    string? VerifiedInvoiceLink = null,
    bool ReferencesAreAuthoritative = false);

public static class InvoiceDeliveryProofPolicy
{
    public static bool HasExactProof(InvoiceDeliveryStatus status, string? invoiceNumber, string? invoiceLink)
    {
        var numberMatches = !string.IsNullOrWhiteSpace(invoiceNumber)
            && string.Equals(status.VerifiedInvoiceNumber, invoiceNumber, StringComparison.Ordinal);
        var linkMatches = !string.IsNullOrWhiteSpace(invoiceLink)
            && string.Equals(status.VerifiedInvoiceLink, invoiceLink, StringComparison.Ordinal);
        return status.ReferencesAreAuthoritative
            ? numberMatches && linkMatches
            : numberMatches || linkMatches;
    }

    // Every link the panel stored for this invoice is its own (E-Faturam's permanent URL for invoices delivered with it,
    // the panel's public link and its .pdf alias for the older ones and for n11/Pazarama): the marketplace showing any of
    // them shows this invoice. An empty set proves nothing by link.
    public static bool HasExactProof(InvoiceDeliveryStatus status, string? invoiceNumber, IReadOnlyCollection<string> ownInvoiceLinks) =>
        ownInvoiceLinks.Count == 0
            ? HasExactProof(status, invoiceNumber, (string?)null)
            : ownInvoiceLinks.Any(link => HasExactProof(status, invoiceNumber, link));
}
public sealed record RemoteMissingInvoicePackage(string OrderNumber, string PackageNumber, string? OrderStatus);

public enum InvoiceDeliveryFailureDisposition
{
    Retry,
    Unknown,
    Failed
}

public static class InvoiceDeliveryFailurePolicy
{
    public static InvoiceDeliveryFailureDisposition Classify(AdapterErrorClass errorClass) => errorClass switch
    {
        // A rate-limit response explicitly rejects the request before a
        // delivery result is returned, so retrying is safe for this adapter.
        AdapterErrorClass.RateLimit => InvoiceDeliveryFailureDisposition.Retry,
        // Trendyol has no delivery-status query for this flow and the
        // adapter does not advertise a provider idempotency header. A network
        // timeout, 5xx, or conflict may have happened after remote execution.
        AdapterErrorClass.TransientNetwork or AdapterErrorClass.Remote5xx or AdapterErrorClass.BusinessConflict => InvoiceDeliveryFailureDisposition.Unknown,
        _ => InvoiceDeliveryFailureDisposition.Failed
    };
}

public enum InvoiceDeliveryRecoveryAction
{
    WaitForMarketplaceReadback,
    RetryDelivery,
    ConfirmDelivery,
    StopRejected,
    ManualReview
}

public static class InvoiceDeliveryRecoveryPolicy
{
    public const int HepsiburadaRemoteFailureLimit = 3;
    public const string HepsiburadaAcceptedButReadbackMissingErrorCode = "HEPSIBURADA_INVOICE_DELIVERY_READBACK_MISSING";
    public const string MarketplaceInvoiceNotPresentErrorCode = "REMOTE_INVOICE_NOT_PRESENT";
    public const string MarketplaceInvoiceIdentityMismatchErrorCode = "MARKETPLACE_INVOICE_IDENTITY_MISMATCH";

    public static bool ShouldStopAfterRemoteFailures(string? platformCode, int failureCount) =>
        string.Equals(platformCode, PlatformCodes.Hepsiburada, StringComparison.OrdinalIgnoreCase)
        && failureCount >= HepsiburadaRemoteFailureLimit;

    // Hepsiburada accepted the link for a package read empty just before it, but did not yet show an invoice; a later
    // read that shows one confirms this delivery (Hepsiburada never reports which invoice number is attached).
    public static bool ConfirmsAcceptedHepsiburadaAttemptReadback(
        string? deliveryStatus,
        string? deliveryErrorCode,
        MarketplaceInvoiceStatus observedMarketplaceStatus,
        DateTimeOffset? observedAt,
        DateTimeOffset acceptedAttemptAt) =>
        string.Equals(deliveryStatus, "UNKNOWN", StringComparison.Ordinal)
        && string.Equals(deliveryErrorCode, HepsiburadaAcceptedButReadbackMissingErrorCode, StringComparison.Ordinal)
        && observedMarketplaceStatus == MarketplaceInvoiceStatus.Invoiced
        && observedAt is { } readAt
        && readAt > acceptedAttemptAt;

    // A read that says only "an invoice is there" (no number) cannot contradict a delivery that was confirmed, whether
    // the invoice already reads Completed or still waits for its other packages (MarketplacePending).
    public static bool ShouldPreservePreviouslyConfirmedDelivery(
        InvoiceStatus invoiceStatus,
        string? deliveryStatus,
        string? remoteInvoiceNumber) =>
        invoiceStatus is InvoiceStatus.Completed or InvoiceStatus.MarketplacePending
        && string.Equals(deliveryStatus, "CONFIRMED", StringComparison.Ordinal)
        && string.IsNullOrWhiteSpace(remoteInvoiceNumber);

    public static bool DeliveryStateChanges(InvoiceStatus currentStatus, string? currentErrorCode, InvoiceStatus status, string? errorCode) =>
        currentStatus != status || !string.Equals(currentErrorCode, errorCode, StringComparison.Ordinal);

    // The state row a marketplace read creates for an invoice nothing was ever sent for (RecordMarketplaceInvoiceDeliveryObservationAsync).
    public const string ObservationOnlyStateKeyPrefix = "marketplace-observation:";
    public const string DocumentMissingNotDeliveredErrorCode = "INVOICE_DOCUMENT_MISSING_NOT_DELIVERED";

    // A delivery was attempted (or proven) for this package when its state row came from a delivery, a proof or an
    // operator, not from a read alone. No state row means nothing was ever sent.
    public static bool HasDeliveryAttempt(string? deliveryStateKey) =>
        !string.IsNullOrWhiteSpace(deliveryStateKey)
        && !deliveryStateKey.StartsWith(ObservationOnlyStateKeyPrefix, StringComparison.Ordinal);

    // "Removed from the marketplace" needs something that was there: a read-only state row that says REVOKED for an
    // invoice nothing was sent for reads as not sent.
    public static string? DisplayDeliveryStatus(string? deliveryStateStatus, string? deliveryStateKey) =>
        string.Equals(deliveryStateStatus, "REVOKED", StringComparison.Ordinal) && !HasDeliveryAttempt(deliveryStateKey)
            ? "NOT_SENT"
            : deliveryStateStatus;

    // An invoice that was never sent, which an earlier read marked "removed from the marketplace": it is not a removal,
    // the document could not be fetched and nothing was delivered.
    public static bool IsNeverDeliveredMarkedNotPresent(InvoiceStatus invoiceStatus, string? lastErrorCode, bool hasDeliveryAttempt, bool hasDocument) =>
        !hasDeliveryAttempt && !hasDocument
        && invoiceStatus == InvoiceStatus.MarketplaceFailed
        && string.Equals(lastErrorCode, MarketplaceInvoiceNotPresentErrorCode, StringComparison.Ordinal);

    // A read without references (Hepsiburada's missing-invoice list, a status-only detail) proves the delivery when the
    // references the package already holds are exactly this invoice's number and link.
    public static bool StoredReferencesProveDelivery(
        string? packageInvoiceNumber,
        string? packageInvoiceUrl,
        string? invoiceNumber,
        string? invoiceLink) =>
        !string.IsNullOrWhiteSpace(packageInvoiceNumber) && !string.IsNullOrWhiteSpace(packageInvoiceUrl)
        && !string.IsNullOrWhiteSpace(invoiceNumber) && !string.IsNullOrWhiteSpace(invoiceLink)
        && string.Equals(packageInvoiceNumber.Trim(), invoiceNumber.Trim(), StringComparison.Ordinal)
        && string.Equals(packageInvoiceUrl.Trim(), invoiceLink.Trim(), StringComparison.Ordinal);

    // An invoice in ManualReview is the owner's: a read never moves it out (InvoiceDeliveryGuardPolicy.BackgroundMayMove).
    public static bool ShouldMarkMarketplaceInvoiceNotPresent(
        InvoiceStatus invoiceStatus,
        string? lastErrorCode,
        MarketplaceInvoiceStatus marketplaceStatus) =>
        marketplaceStatus == MarketplaceInvoiceStatus.NotInvoiced
        && (invoiceStatus == InvoiceStatus.Completed
            || (invoiceStatus is InvoiceStatus.MarketplacePending or InvoiceStatus.MarketplaceFailed)
                && string.Equals(lastErrorCode, MarketplaceInvoiceIdentityMismatchErrorCode, StringComparison.Ordinal));

    // Only an invoice that was delivered before (or reads Completed) is sent again: an issued invoice nothing was ever
    // sent for waits for its document and the normal delivery, it was not "removed" from the marketplace.
    public static bool ShouldQueueAutomaticRedelivery(
        InvoiceStatus invoiceStatus,
        string? lastErrorCode,
        MarketplaceInvoiceStatus marketplaceStatus,
        bool hasDeliveryAttempt = true) =>
        marketplaceStatus == MarketplaceInvoiceStatus.NotInvoiced
        && (hasDeliveryAttempt || invoiceStatus == InvoiceStatus.Completed)
        && (invoiceStatus is InvoiceStatus.Accepted or InvoiceStatus.MarketplacePending or InvoiceStatus.Completed
            || invoiceStatus == InvoiceStatus.MarketplaceFailed
                && string.Equals(lastErrorCode, MarketplaceInvoiceNotPresentErrorCode, StringComparison.Ordinal));

    public static InvoiceDeliveryRecoveryAction Decide(
        MarketplaceInvoiceStatus marketplaceStatus,
        string? marketplaceInvoiceNumber,
        string? expectedInvoiceNumber,
        DateTimeOffset? observedAt,
        DateTimeOffset uncertainAttemptAt)
    {
        if (observedAt is null || observedAt <= uncertainAttemptAt)
            return InvoiceDeliveryRecoveryAction.WaitForMarketplaceReadback;

        return marketplaceStatus switch
        {
            MarketplaceInvoiceStatus.NotInvoiced => InvoiceDeliveryRecoveryAction.RetryDelivery,
            MarketplaceInvoiceStatus.Invoiced
                when !string.IsNullOrWhiteSpace(expectedInvoiceNumber)
                     && string.Equals(marketplaceInvoiceNumber?.Trim(), expectedInvoiceNumber.Trim(), StringComparison.Ordinal)
                => InvoiceDeliveryRecoveryAction.ConfirmDelivery,
            MarketplaceInvoiceStatus.Invoiced => InvoiceDeliveryRecoveryAction.ManualReview,
            MarketplaceInvoiceStatus.Rejected => InvoiceDeliveryRecoveryAction.StopRejected,
            _ => InvoiceDeliveryRecoveryAction.WaitForMarketplaceReadback
        };
    }
}

/// <summary>
/// An invoice that is being cancelled, was cancelled, was refused or must be adjusted never has its link sent to (or
/// confirmed on) a marketplace, and a package whose link is in removal is never sent again.
/// </summary>
public static class InvoiceDeliveryGuardPolicy
{
    public const string InvoiceNotDeliverableCode = "INVOICE_DELIVERY_INVOICE_NOT_DELIVERABLE";
    public const string LinkRevocationOpenCode = "INVOICE_DELIVERY_LINK_REVOCATION_OPEN";
    public const string CancelledJobCode = "INVOICE_DELIVERY_CANCELLED_BY_INVOICE_STATE";
    // A delivery job found the invoice in ManualReview: only the owner's own action takes it out (5 Nov 2026).
    public const string ManualReviewOwnerOnlyCode = "INVOICE_MANUAL_REVIEW_OWNER_ONLY";
    // A delivery job (queued before the order was cancelled, or by any path) found the order fully cancelled: the invoice
    // link is not sent; the issued invoice waits for its e-Arşiv cancellation (scan A-2).
    public const string OrderCancelledCode = "INVOICE_DELIVERY_ORDER_CANCELLED";

    // AdjustmentRequired is the invoice of an order cancelled, or returned in full, after issuing. A partial return no
    // longer moves the invoice there: it is still delivered and the returned lines get their own note
    // (InvoiceAdjustmentTracking, "İade Belgesi Gerekli").
    public static bool InvoiceBlocksDelivery(InvoiceStatus status) => status is InvoiceStatus.Cancelled
        or InvoiceStatus.CancellationPending or InvoiceStatus.CancellationRejected or InvoiceStatus.AdjustmentRequired
        or InvoiceStatus.CancelledLocal or InvoiceStatus.Rejected;

    /// <summary>
    /// Whether a background job (a delivery, a reconcile, a marketplace read) may move the invoice from current to next.
    /// ManualReview belongs to the owner: no job takes an invoice out of it, only the owner's explicit actions do.
    /// Otherwise the state machine decides, directly or through MarketplacePending (a failed delivery a later read
    /// confirms).
    /// </summary>
    public static bool BackgroundMayMove(InvoiceStatus current, InvoiceStatus next) =>
        current == next
        || current != InvoiceStatus.ManualReview
            && (InvoiceStateMachine.CanTransition(current, next)
                || InvoiceStateMachine.CanTransition(current, InvoiceStatus.MarketplacePending)
                    && InvoiceStateMachine.CanTransition(InvoiceStatus.MarketplacePending, next));

    public static bool StateBlocksDelivery(string? deliveryStatus) =>
        MarketplaceInvoiceLinkRevocationPolicy.IsOpen(deliveryStatus)
        || string.Equals(deliveryStatus, MarketplaceInvoiceLinkRevocationPolicy.Removed, StringComparison.Ordinal);

    /// <summary>
    /// The invoice status a confirmed delivery leads to (Completed once every target package is confirmed, otherwise
    /// MarketplacePending), when the state machine allows it: directly, or through MarketplacePending for a failed
    /// delivery that a later read-back confirms. An invoice in ManualReview stays there whatever a read shows: only the
    /// owner takes it out (BackgroundMayMove). Null leaves the invoice as it is.
    /// </summary>
    public static InvoiceStatus? OutcomeStatus(InvoiceStatus current, bool allTargetsConfirmed, bool issuedAtProvider)
    {
        if (InvoiceBlocksDelivery(current)) return null;
        var target = allTargetsConfirmed ? InvoiceStatus.Completed : InvoiceStatus.MarketplacePending;
        return BackgroundMayMove(current, target) ? target : null;
    }
}

public static class MarketplaceInvoiceDeliveryEvidencePolicy
{
    public static bool HasConfirmedDelivery(string? currentStateStatus, bool hasConfirmedHistoricalAttempt) =>
        string.Equals(currentStateStatus, "CONFIRMED", StringComparison.Ordinal)
        || currentStateStatus is null && hasConfirmedHistoricalAttempt;

    public static bool AllTargetsConfirmed(IEnumerable<Guid> targetPackageIds, IEnumerable<Guid> confirmedPackageIds)
    {
        var targets = targetPackageIds.ToHashSet();
        if (targets.Count == 0) return false;
        var confirmed = confirmedPackageIds.ToHashSet();
        return targets.IsSubsetOf(confirmed);
    }
}

public interface IInvoiceProviderPort
{
    Task<AdapterResult<ConnectionIdentity>> TestConnectionAsync(AdapterContext context, CancellationToken cancellationToken);
    Task<AdapterResult<InvoiceSubmissionResult>> SubmitAsync(AdapterContext context, InvoiceSubmission submission, CancellationToken cancellationToken);
    Task<AdapterResult<InvoiceRemoteStatus>> QueryStatusAsync(AdapterContext context, ExternalInvoiceReference reference, CancellationToken cancellationToken);
    Task<AdapterResult<RemoteInvoiceDocument>> GetDocumentAsync(AdapterContext context, ExternalInvoiceReference reference, string documentKind, CancellationToken cancellationToken);
    Task<AdapterResult<InvoiceCancellationResult>> CancelAsync(AdapterContext context, InvoiceCancellation command, CancellationToken cancellationToken);

    // The GİB registered-user (e-Invoice taxpayer) entry of a VKN/TCKN. fresh skips a cached answer; a provider
    // without a documented lookup answers Unknown, which stops a corporate buyer's invoice.
    Task<EInvoiceTaxpayerLookup> LookupTaxpayerAsync(AdapterContext context, string taxId, bool fresh, CancellationToken cancellationToken) =>
        Task.FromResult(EInvoiceTaxpayerLookup.Unknown("EINVOICE_TAXPAYER_LOOKUP_UNSUPPORTED"));

    // The answer an earlier lookup left (the preview's day-long cache), without asking the provider; null when there is none.
    // The Faturalar list reads it for "Fatura Alıcısı": a buyer never looked up reads "Sorgulanmadı", never a guess.
    EInvoiceTaxpayerLookup? CachedTaxpayer(Guid connectionId, string taxId) => null;
}

public interface IInvoiceMarketplacePort
{
    Task<AdapterResult<InvoiceDeliveryResult>> DeliverAsync(AdapterContext context, InvoiceDeliveryCommand command, CancellationToken cancellationToken);
    Task<AdapterResult<InvoiceDeliveryStatus>> QueryDeliveryAsync(AdapterContext context, ExternalInvoiceDeliveryReference reference, CancellationToken cancellationToken);

    // Removes the invoice link a cancelled invoice left on a package. Only a marketplace with a documented
    // delete endpoint overrides this (Trendyol); the others keep the manual step in the seller panel.
    Task<AdapterResult<InvoiceLinkRevocationResult>> RevokeLinkAsync(AdapterContext context, InvoiceLinkRevocationCommand command, CancellationToken cancellationToken) =>
        Task.FromResult(AdapterResult<InvoiceLinkRevocationResult>.Failure(new(AdapterErrorClass.NotSupported, MarketplaceInvoiceLinkRevocationPolicy.UnsupportedCode,
            "Bu pazaryeri fatura linkini silme servisi sunmuyor; link satıcı panelinden kaldırılmalıdır.", null, null, null)));
}

// The links and the number this panel sent for the invoice: a package link is removed only when it is one of them.
public sealed record InvoiceLinkRevocationCommand(ExternalInvoiceDeliveryReference Reference, IReadOnlyList<string> ExpectedInvoiceLinks, string? ExpectedInvoiceNumber);
// AlreadyAbsent: the package held no invoice before the request, so nothing was sent.
public sealed record InvoiceLinkRevocationResult(string ExternalReference, bool AlreadyAbsent, string ObservedRawStatus);

/// <summary>
/// What a delivery state left behind by a cancelled invoice can do. AUTOMATIC: the marketplace documents a delete
/// endpoint and the panel removes the link on the operator's request (Trendyol, "Fatura Linki Silme":
/// https://developers.trendyol.com/v2.0/docs/delete-customer-invoice-link). VERIFY_ONLY: there is no delete endpoint
/// but the package can be read back, so the operator removes the link in the seller panel and the panel checks it
/// (Hepsiburada: only PUT .../invoice exists, 409 when the package already has an invoice). MANUAL: neither (n11's
/// SaveLinkSellerInvoice only replaces the link, Pazarama's order/invoice-link only updates it; no delete, no read-back).
/// </summary>
public static class MarketplaceInvoiceLinkRevocationPolicy
{
    public const string Required = "REVOCATION_REQUIRED";
    public const string Started = "REVOCATION_STARTED";
    public const string Unknown = "REVOCATION_UNKNOWN";
    public const string Removed = "LINK_REMOVED";
    public const string Automatic = "AUTOMATIC";
    public const string VerifyOnly = "VERIFY_ONLY";
    public const string Manual = "MANUAL";
    public const string UnsupportedCode = "INVOICE_LINK_REVOCATION_UNSUPPORTED";
    public const string ReadbackPendingCode = "INVOICE_LINK_REVOCATION_READBACK_PENDING";
    public const string NotOursCode = "INVOICE_LINK_NOT_FROM_THIS_INVOICE";
    // A request that never came back (process stopped mid-call) may be started again after this long; the adapter
    // reads the package first, so a link that is already gone is not deleted twice.
    public static readonly TimeSpan StaleStart = TimeSpan.FromMinutes(5);

    public static bool IsOpen(string? status) => status is Required or Started or Unknown;

    public static bool CanStart(string? status, DateTimeOffset updatedAt, DateTimeOffset now) =>
        status is Required or Unknown || (status == Started && now - updatedAt >= StaleStart);

    public static string ModeFor(string? platformCode) => platformCode?.Trim().ToUpperInvariant() switch
    {
        PlatformCodes.Trendyol => Automatic,
        PlatformCodes.Hepsiburada => VerifyOnly,
        _ => Manual
    };

    // A timeout, a server error, a rate limit or an accepted request whose effect is not yet visible: the link may be
    // gone or not, so the state waits for the next attempt (which reads first) instead of going back to "required".
    public static bool LeavesOutcomeUnknown(AdapterError error) =>
        error.Class is AdapterErrorClass.TransientNetwork or AdapterErrorClass.Remote5xx or AdapterErrorClass.RateLimit
        || string.Equals(error.Code, ReadbackPendingCode, StringComparison.Ordinal);

    public static string Instructions(string? platformCode, string? packageNumber)
    {
        var package = string.IsNullOrWhiteSpace(packageNumber) ? "ilgili" : packageNumber.Trim();
        return platformCode?.Trim().ToUpperInvariant() switch
        {
            PlatformCodes.Trendyol => $"Trendyol fatura linkini silme servisi sunuyor. “Fatura Linkini Kaldır” {package} paketindeki linki siler ve paketi yeniden okuyarak kalktığını doğrular. Servis çalışmazsa Trendyol Satıcı Paneli’nde siparişi açıp faturayı silin.",
            PlatformCodes.Hepsiburada => $"Hepsiburada gönderilen fatura linkini silme veya değiştirme servisi sunmuyor. Hepsiburada Satıcı Paneli’nde {package} paketinin faturasını kaldırın; panelde bu seçenek yoksa Hepsiburada’ya satıcı destek talebi açıp faturanın silinmesini isteyin. Sonra “Kaldırıldığını Kontrol Et” ile paneli güncelleyin.",
            PlatformCodes.N11 =>
                "N11 fatura linkini silme servisi sunmuyor. Siparişte tek aktif link olur; aynı siparişe yeni fatura linki gönderildiğinde eskisinin yerine geçer. Yeni fatura kesilmeyecekse linkin kaldırılmasını N11 satıcı desteğinden isteyin.",
            PlatformCodes.PttAvm => "PttAVM fatura linkini silme servisi sunmuyor. Yeni fatura kesilmeyecekse linkin kaldırılmasını PttAVM satıcı panelinden veya satıcı desteğinden isteyin.",
            PlatformCodes.Pazarama => "Pazarama fatura linkini silme servisi sunmuyor; link yalnız yeni bir linkle güncellenebilir. Yeni fatura kesilmeyecekse linkin kaldırılmasını Pazarama satıcı desteğinden isteyin.",
            _ => "Bu pazaryeri için fatura linkini kaldırma servisi yok. Linki pazaryerinin satıcı panelinden kaldırın."
        };
    }
}

/// <summary>
/// Hepsiburada's order detail tells per line (or per package) whether an invoice is attached. When some lines say it
/// and others leave it out, the order's invoice state is unknown, never "not invoiced": no link is sent and the
/// invoice waits for the owner with this reason (5 Nov 2026, DO3).
/// </summary>
public static class HepsiburadaInvoiceInfoPolicy
{
    public const string LineInvoiceInfoMissingCode = "HEPSIBURADA_INVOICE_INFO_MISSING";
    public const string Message = "Hepsiburada siparişinin en az bir kaleminde fatura bilgisi yok; pakette fatura olup olmadığı bilinmediği için fatura linki gönderilmedi. Hepsiburada satıcı panelinde siparişin faturasını kontrol edin; fatura yoksa Tekrar Gönder ile yeniden deneyin.";
}

public interface IHepsiburadaInvoiceStatusPort
{
    Task<AdapterResult<AdapterPageResult<RemoteMissingInvoicePackage>>> ListMissingInvoicePackagesAsync(AdapterContext context, AdapterPageRequest page, CancellationToken cancellationToken);

    // Hepsiburada's cancelled-order list (the last month, cancellation date filter, 50 a page).
    Task<AdapterResult<AdapterPageResult<RemoteCancelledOrderLine>>> ListCancelledOrderLinesAsync(AdapterContext context, DateTimeOffset since, DateTimeOffset until, AdapterPageRequest page, CancellationToken cancellationToken) =>
        Task.FromResult(AdapterResult<AdapterPageResult<RemoteCancelledOrderLine>>.Failure(new(AdapterErrorClass.NotSupported, "CANCELLED_ORDER_LIST_UNSUPPORTED", "Bu pazaryeri iptal edilen sipariş listesi vermiyor.", null, null, null)));
}

public sealed record RemoteCancelledOrderLine(string OrderNumber, string? LineItemId, DateTimeOffset? CancelledAt);

// AcknowledgeNoInvoiceDue: the owner confirmed "Yine de Kes" on the warning "Bu Sipariş İçin Fatura Gerekmiyor"
// (InvoiceNoInvoiceDuePolicy). Without it an order whose every unit was returned is refused (INVOICE_ORDER_FULLY_RETURNED);
// a fully cancelled order is refused either way (INVOICE_ORDER_FULLY_CANCELLED).
public sealed record CreateInvoiceCommand(Guid OrderId, Guid? PackageId, Guid ProviderConnectionId, Guid? OriginalInvoiceId, bool IncludeInternetSalesInfo = false, bool AcknowledgeNoInvoiceDue = false);
public sealed record InvoiceWorkspacePreviewRequest(IReadOnlyList<InvoiceWorkspacePreviewTarget> Items, bool IncludeInternetSalesInfo = false);
public sealed record InvoiceWorkspacePreviewTarget(Guid OrderId, Guid PackageId, Guid ProviderConnectionId, bool AcknowledgeNoInvoiceDue = false);
public sealed record InvoiceWorkspacePreviewConfirmRequest(IReadOnlyList<InvoiceWorkspacePreviewConfirmation> Items, bool IncludeInternetSalesInfo = false);
public sealed record InvoiceWorkspacePreviewConfirmation(Guid OrderId, Guid PackageId, Guid ProviderConnectionId, string PreviewDigest, bool AcknowledgeNoInvoiceDue = false);
// The invoice draft's line as E-Faturam receives it (TrendyolEFaturamInvoicePayload.Figures): InvoiceUnitPrice the VAT-exclusive
// unit price before the discount, LineExtensionAmount quantity times it, TaxableAmount after the discount (the VAT base).
// UnitPrice stays the order's VAT-inclusive price.
public sealed record InvoiceWorkspacePreviewLine(string Description, string? Sku, decimal Quantity, string Unit, decimal VatRate, decimal UnitPrice, decimal DiscountAmount, decimal VatAmount, decimal Total,
    decimal? InvoiceUnitPrice = null, decimal? LineExtensionAmount = null, decimal? TaxableAmount = null);
// The VAT of one rate on the invoice (the payload's totalTax.subTotalTaxes).
public sealed record InvoiceWorkspacePreviewTax(decimal VatRate, decimal TaxableAmount, decimal VatAmount);
// The totals block as E-Faturam receives it (invoiceTotal): Mal Hizmet Toplam Tutarı, Toplam İskonto, the VAT per rate,
// Vergiler Dahil Toplam and Ödenecek Tutar; AmountInWords the invoice note ("YALNIZ: ...").
public sealed record InvoiceWorkspacePreviewTotals(decimal LineExtensionAmount, decimal AllowanceTotalAmount, decimal TaxExclusiveAmount, IReadOnlyList<InvoiceWorkspacePreviewTax> Taxes,
    decimal TaxTotal, decimal TaxInclusiveAmount, decimal PayableAmount, string AmountInWords);
// The E-Arşiv internet sale's payment information as the invoice carries it (paymentInfo): the site, the payment agent, the
// payment means (MEDIATOR, CREDIT_CARD, EFT, ON_DELIVERY, OTHER) and the payment date.
public sealed record InvoiceWorkspacePreviewInternetSale(string PurchaseUrl, string? PaymentAgentName, string PaymentMeans, DateTimeOffset PaymentDate);
// The person or company the invoice is issued to, read by the code that writes the E-Faturam payload
// (TrendyolEFaturamCanonicalPayload.ReadRecipient) and by the preview's own identity and document type rules
// (InvoiceRecipientSummaries): nothing here is worked out a second time in the web.
// PartyKind: PERSON (first name and surname: every individual, and a buyer invoiced under an 11-digit TCKN) or COMPANY (its title).
// IdentityKind: TCKN, VKN or CONSUMER (the consumer e-Archive identity 11111111111 an individual's invoice carries); null when
// the order holds no usable number. InvoiceType: EARSIVFATURA or TEMELFATURA; null when the taxpayer lookup decides it and no
// answer is at hand yet. TaxpayerStatus: REGISTERED, NOT_REGISTERED or UNKNOWN from the lookup, NOT_REQUIRED for a buyer that
// is not looked up (an individual's e-Archive); null when it was not looked up. StopCode: why the invoice would stop for this
// recipient (the web's reasons table, invoice-failure-reasons.ts); null when nothing in the recipient stops it.
public sealed record InvoiceRecipientSummaryView(
    OrderBuyerTypeView BuyerType,
    string PartyKind,
    string? FirstName,
    string? Surname,
    string? CompanyTitle,
    string? IdentityKind,
    string? IdentityNumber,
    string? TaxOffice,
    string? AddressLine,
    string? District,
    string? City,
    string? PostalCode,
    string? CountryCode,
    string? InvoiceType,
    string? TaxpayerStatus,
    string? TaxpayerTitle,
    string? StopCode);
public sealed record InvoiceWorkspacePreviewItem(
    Guid OrderId,
    Guid PackageId,
    Guid ProviderConnectionId,
    string OrderNumber,
    string PlatformCode,
    string PlatformName,
    string Environment,
    string CustomerType,
    string CustomerName,
    string TaxIdentityNumber,
    string InvoiceAddressJson,
    string InvoiceType,
    string Currency,
    decimal TaxExclusiveTotal,
    decimal DiscountTotal,
    decimal TaxTotal,
    decimal PayableTotal,
    IReadOnlyList<InvoiceWorkspacePreviewLine> Lines,
    bool CanConfirm,
    string? BlockedReason,
    string PreviewDigest,
    Guid? ExistingInvoiceId,
    string? ExistingInvoiceStatus,
    string? NextAction,
    bool IncludeInternetSalesInfo = true,
    IReadOnlyList<string>? TargetPackageNumbers = null,
    string? DeliveryCarrierName = null,
    DateTimeOffset? DeliverySentAt = null,
    string? DeliveryPackageNumber = null,
    // The E-Faturam taxpayer lookup that chose InvoiceType: REGISTERED, NOT_REGISTERED, UNKNOWN; null when not looked up.
    string? TaxpayerStatus = null,
    string? TaxpayerTitle = null,
    string? TargetAlias = null,
    // Why the E-Arşiv internet sale info cannot be added yet (report item 18); the option is then off. Null when it can.
    string? InternetSalesInfoBlockedReason = null,
    // The returned units the invoice leaves out (owner's rule of 6 Nov 2026): a line returned in part is invoiced for
    // its kept units, one returned in full is not on the invoice. Empty when nothing was returned.
    IReadOnlyList<InvoiceWorkspacePreviewReturnedLine>? ReturnedLines = null,
    // InvoiceNoInvoiceDuePolicy: CANCELLED or RETURNED when every unit of the order was cancelled or returned and nothing was
    // issued (the web shows "Bu Sipariş İçin Fatura Gerekmiyor" first); null otherwise. NoInvoiceDueAcknowledged: the
    // request carried the owner's "Yine de Kes", so a fully returned order is previewed for the whole sale.
    string? NoInvoiceDue = null,
    bool NoInvoiceDueAcknowledged = false,
    // The order looks cancelled only because a package was split (its marketplace status says "split parent") and the new
    // package is not read yet: the state may be temporary, and the warning says so.
    bool NoInvoiceDueMayBeTemporary = false,
    // B14A-09: why DeliverySentAt is not a recorded "shipped" status (the package was not handed over yet, or no such record
    // was read) and which time stands in for it; null when it is the first "shipped" status.
    string? DeliverySentAtNote = null,
    // The draft as it will be sent (owner, 18 Dec 2026: "gerçek fatura taslağı gibi"): who it is issued to, the totals block,
    // the internet sale info when it is added, the order date as the invoice writes it (Istanbul day), the issue day if it
    // were sent now (the invoice is dated the moment it is sent, InvoiceSubmissionJob.StampIssueTime), the type code and the
    // E-Faturam connection that issues it (the seller's details are the ones on that E-Faturam account).
    InvoiceRecipientSummaryView? Recipient = null,
    InvoiceWorkspacePreviewTotals? Totals = null,
    InvoiceWorkspacePreviewInternetSale? InternetSale = null,
    DateOnly? OrderDate = null,
    DateOnly? IssueDate = null,
    string? InvoiceTypeCode = null,
    string? ProviderName = null);
// A line of the order whose returned units the sale invoice leaves out: Quantity units ordered, ReturnedQuantity back.
public sealed record InvoiceWorkspacePreviewReturnedLine(string Description, string? Sku, decimal Quantity, decimal ReturnedQuantity);
public sealed record InvoiceWorkspaceConfirmResult(IReadOnlyList<InvoiceWorkspaceConfirmItemResult> Items);
// ErrorCode: the invoice's error code beside Message, read through the panel's reasons table (invoice-failure-reasons.ts).
public sealed record InvoiceWorkspaceConfirmItemResult(Guid PackageId, Guid? InvoiceId, Guid? JobId, string Status, string Action, string Message, string? ErrorCode = null);
public sealed record InvoiceListView(Guid Id, string OrderNumber, string InvoiceType, string Status, string Currency, decimal PayableTotal, string? InvoiceNumber, DateTimeOffset? DueAt, DateTimeOffset CreatedAt, long Version);
public sealed record InvoiceWorkspaceItemView(
    Guid OrderId,
    Guid PackageId,
    string OrderNumber,
    string CustomerName,
    DateTimeOffset OrderedAt,
    string ShipmentStatus,
    DateTimeOffset? DeliveredAt,
    DateTimeOffset? InvoiceDueAt,
    bool IsDueSoon,
    string Currency,
    decimal Amount,
    int ProductCount,
    string? PrimaryImageUrl,
    string? CargoProviderName,
    string? CargoTrackingNumber,
    Guid? InvoiceId,
    string InvoiceStatus,
    string? InvoiceNumber,
    bool CanCreateInvoice,
    string? ShipmentAddressJson = null,
    string? InvoiceAddressJson = null,
    IReadOnlyList<InvoiceWorkspaceLineView>? Lines = null,
    string? InvoiceErrorCode = null,
    string? InvoiceDeliveryStatus = null,
    string? InvoiceDeliveryReference = null,
    bool InvoiceDocumentAvailable = false,
    string PlatformCode = PlatformCodes.Trendyol,
    string PlatformDisplayName = "Trendyol",
    bool InvoiceCreationEnabled = true,
    string? MarketplaceInvoiceReadErrorCode = null,
    string? MarketplaceInvoiceReadErrorSummary = null,
    string Environment = "UNKNOWN",
    string? MarketplaceInvoiceUrl = null,
    Guid? ManualInvoiceDocumentId = null,
    string? ManualInvoiceDocumentType = null,
    string? ManualInvoiceDocumentUrl = null,
    string? ManualInvoiceNumber = null,
    DateTimeOffset? ManualInvoiceIssuedAt = null,
    string? ManualInvoiceDeliveryStatus = null,
    string? ManualInvoiceDeliveryErrorCode = null,
    string FiscalStatus = "NONE",
    string PlatformInvoiceStatus = "UNKNOWN",
    string DeliveryStatus = "NOT_SENT",
    string? CurrentPlatformInvoiceUrl = null,
    DateTimeOffset? LastSuccessfulCheckAt = null,
    IReadOnlyList<string>? AllowedActions = null,
    IReadOnlyList<MarketplaceInvoiceReferenceHistoryView>? PreviousPlatformInvoiceReferences = null,
    Guid? MarketplaceConnectionId = null,
    string? ExternalOrderId = null,
    string? ExternalPackageNumber = null,
    // The automatic retry of the document fetch and marketplace delivery (InvoiceDeliveryAutoRetryPolicy); null when nothing is retried.
    InvoiceDeliveryRetryView? DeliveryRetry = null,
    // "İade Belgesi Gerekli": lines of the issued invoice were returned (a partial return); the invoice is still
    // delivered, the returned lines need a return document. Null when nothing is due (InvoiceAdjustmentTracking).
    string? ReturnDocumentNote = null,
    // The invoice status the seller set by hand ("UPLOADED" / "PENDING"); null when none was set by hand.
    string? ManualInvoiceStatus = null,
    // How much of the order came back before it was invoiced (owner's rule of 6 Nov 2026): FULL (no sale invoice is
    // issued, SaleReturnNote says why), PARTIAL (the invoice leaves the returned units out, see Lines' ReturnedQuantity);
    // null when nothing came back.
    string? SaleReturnScope = null,
    string? SaleReturnNote = null,
    // The invoice's problem state (InvoiceProblemNoticePolicy.StateCode: delivery-failed, retries-stopped, result-unknown,
    // review-required, adjustment-required, creation-refused); null when it needs nothing from the owner.
    string? InvoiceProblem = null,
    // Why the row is in İncelenecekler (InvoiceReviewPolicy: a problem state code, shopify-unconfirmed, fully-returned,
    // return-document); null when it needs nothing.
    string? ReviewReason = null,
    // The owner's "Çözüldü Olarak İşaretle" that holds for the current reason; null when none (or it no longer applies).
    InvoiceReviewMarkView? ReviewMark = null,
    // The situation the row is in İncelenecekler for (InvoiceReviewPolicy.ReasonKey): the mark request sends it back, so a
    // row that moved on in between is not marked for a state the owner did not see.
    string? ReviewKey = null,
    // The explanation card of ReviewReason: why the row is in İncelenecekler and what to do (InvoiceReviewReasonTexts).
    string? ReviewReasonHelp = null,
    // InvoiceNoInvoiceDuePolicy: CANCELLED or RETURNED when every unit of the order was cancelled or returned and nothing
    // was issued (the row is in "İptal ve İade", never in İncelenecekler); null otherwise.
    string? NoInvoiceDue = null,
    // The row's return chip (InvoiceNoInvoiceDuePolicy.ReturnChip): TAM_IADE / KISMI_IADE with an invoice, TAM_IPTAL /
    // KISMI_IPTAL with none; null without returns or while unknown.
    string? ReturnChip = null,
    // The owner moved the order to İadeler by hand ("İadeler'e Taşı"; "Geri Al" takes it back).
    bool MovedToReturns = false,
    // Why the row cannot be invoiced as it stands, before anyone tries (review 1 Dec 2026): INVOICE_DISCOUNT_NOT_ALLOCATABLE
    // when cancelled or returned units must leave totals holding a discount no line explains; null otherwise.
    string? IssueBlockCode = null,
    // The fiscal invoice's type (EARSIVFATURA, TEMELFATURA); null without one. The web offers the re-issue of a refused
    // invoice only where the server can allow it (InvoiceProviderRejectionPolicy: never an e-Archive).
    string? InvoiceType = null,
    // Bireysel / Kurumsal by the rule the Siparişler list uses (OrderBuyerTypes.Label over sales.orders."BuyerType").
    OrderBuyerTypeView? BuyerType = null,
    // Who the invoice is (or would be) issued to, for "Fatura Alıcısı" in the row's details (InvoiceRecipientSummaries).
    InvoiceRecipientSummaryView? Recipient = null);

public sealed record MarketplaceInvoiceReferenceHistoryView(
    string? InvoiceNumber,
    string? InvoiceUrl,
    string ChangeReason,
    DateTimeOffset ChangedAt);

public static class InvoiceWorkspaceReadIssuePolicy
{
    // Trendyol removes older packages from its package lookup. The worker
    // intentionally preserves the last known invoice state for those records,
    // so a 404 for a historical package is not an actionable workspace error.
    public static bool ShouldDisplay(string? code) =>
        !string.Equals(code?.Trim(), "REMOTE_PACKAGE_NOT_FOUND", StringComparison.OrdinalIgnoreCase);
}

public static class InvoiceWorkspaceActionPolicy
{
    public static IReadOnlyList<string> Resolve(
        string platformCode,
        MarketplaceInvoiceStatus platformStatus,
        bool hasFiscalInvoice,
        InvoiceStatus? fiscalStatus,
        bool fiscalDocumentAvailable,
        bool hasManualDocument,
        bool canCreateInvoice,
        bool hasReadError)
    {
        var actions = new List<string> { "CHECK_PLATFORM" };
        if (platformStatus != MarketplaceInvoiceStatus.NotInvoiced || hasReadError) return actions;

        if (hasFiscalInvoice || hasManualDocument)
        {
            var fiscalAccepted = fiscalStatus is InvoiceStatus.Accepted or InvoiceStatus.Completed or InvoiceStatus.MarketplaceFailed;
            if (hasManualDocument || fiscalAccepted && fiscalDocumentAvailable)
                actions.Add("DELIVER_EXISTING");
            return actions;
        }

        if (canCreateInvoice && (platformCode is PlatformCodes.Trendyol or PlatformCodes.Hepsiburada or PlatformCodes.Shopify))
            actions.Add("CREATE_FISCAL_INVOICE");
        return actions;
    }
}

// ReturnedQuantity: the line's units that came back (InvoiceSaleReturns); a sale invoice not issued yet leaves them out.
// CancelledQuantity (owner, 1 Dec 2026): the line's cancelled units, shown struck through and left out of Quantity and of
// every amount; a line cancelled whole has Quantity 0.
public sealed record InvoiceWorkspaceLineView(string Sku, string? Barcode, string Description, decimal Quantity, decimal UnitPrice, decimal VatRate, string? ImageUrl, decimal ReturnedQuantity = 0m, decimal CancelledQuantity = 0m);

// Faturalar › İadeler: "İadeler'e Taşı" / "Geri Al" of orders (InvoiceReturnMove). Moved / Undone: orders changed; Skipped:
// orders without returned units (nothing to move), already in that place, or not found.
public sealed record InvoiceReturnMoveCommand(IReadOnlyList<Guid>? OrderIds);
public sealed record InvoiceReturnMoveResult(int Changed, int Skipped);
public sealed record InvoiceWorkspaceSummaryView(int DueSoonCount, int UninvoicedCount = 0);
public sealed record InvoiceWorkspacePageQuery(
    int PageNumber = 1,
    int PageSize = 20,
    string Tab = "UNINVOICED",
    string? Search = null,
    IReadOnlyList<string>? PlatformCodes = null,
    string? ShipmentStatus = null,
    string? CargoProviderName = null,
    string? InvoiceStatus = null,
    string? InvoiceAction = null,
    DateTimeOffset? From = null,
    DateTimeOffset? To = null,
    bool ProviderHasCredential = false,
    string? Sort = null,
    // SEC-009: false for READONLY: the search term is not matched against the buyer's name.
    bool SearchPersonalData = true);
public sealed record InvoiceWorkspacePageView(
    IReadOnlyList<InvoiceWorkspaceItemView> Items,
    int TotalCount,
    int PageNumber,
    int PageSize,
    int TotalPages,
    int UninvoicedCount,
    int InvoicedCount,
    int DueSoonCount,
    int HiddenCount,
    int TotalPackageCount,
    bool HasPendingMarketplaceInvoices,
    IReadOnlyList<string> ShipmentStatuses,
    IReadOnlyList<string> CargoProviders,
    IReadOnlyList<string> InvoiceStatuses,
    // Packages per platform code under the tab and every filter except the platform filter, so the platform
    // popover shows how many each platform would bring; every workspace platform is listed, 0 included.
    IReadOnlyDictionary<string, int>? PlatformCounts = null)
{
    /// <summary>Unified paging (API-GUVENLIK-8): the cursor of the next page, null on the last page.</summary>
    public string? NextCursor { get; init; }

    /// <summary>Unified paging: whether a page follows this one.</summary>
    public bool HasMore { get; init; }

    /// <summary>
    /// "İncelenecekler": the packages (not hidden, under the list's other filters) that need the owner's eyes and are not
    /// marked handled for their current reason (InvoiceReviewPolicy). The REVIEW tab lists exactly these rows.
    /// </summary>
    public int ReviewCount { get; init; }

    /// <summary>"İptaller" (InvoiceNoInvoiceDuePolicy.CancelledTab): packages of orders whose every line is cancelled, under the
    /// list's other filters. The CANCELLED tab lists exactly these rows.</summary>
    public int CancelledCount { get; init; }

    /// <summary>"İadeler" (InvoiceNoInvoiceDuePolicy.ReturnsTab): packages of orders with an invoice and returned units, and of
    /// orders the owner moved there by hand, under the list's other filters. The RETURNS tab lists exactly these rows.</summary>
    public int ReturnsCount { get; init; }

    /// <summary>The count's name before İncelenecekler (same value as ReviewCount), kept one release for a web bundle still open in a tab.</summary>
    [Obsolete("Read ReviewCount; kept one release for web bundles still open in a tab.")]
    public int ProblemCount => ReviewCount;
}
public sealed record InvoiceLineView(Guid Id, int LineSequence, string Description, string? Sku, string Unit, decimal Quantity, decimal UnitPrice, decimal DiscountAmount, decimal VatRate, decimal VatAmount, decimal LineTotal);
public sealed record InvoiceDocumentView(Guid Id, string DocumentType, string Sha256, DateTimeOffset CreatedAt);
public sealed record InvoiceAttemptView(int AttemptNumber, string Outcome, string? ErrorCode, DateTimeOffset StartedAt, DateTimeOffset? CompletedAt);
public sealed record MarketplaceDeliveryView(Guid Id, string DeliveryType, string Status, string? ExternalReference, string? ErrorCode, DateTimeOffset CreatedAt);
public sealed record InvoiceDetailView(Guid Id, Guid OrderId, string OrderNumber, Guid? PackageId, Guid ProviderConnectionId, string InvoiceType,
    string SequencePurpose, string Status, string Currency, decimal TaxExclusiveTotal, decimal DiscountTotal, decimal TaxTotal, decimal PayableTotal,
    string Note, string? InvoiceNumber, string? EttnUuid, DateTimeOffset? DueAt, DateTimeOffset? IssuedAt, string? LastErrorCode,
    IReadOnlyList<InvoiceLineView> Lines, IReadOnlyList<InvoiceDocumentView> Documents, IReadOnlyList<InvoiceAttemptView> Attempts,
    IReadOnlyList<MarketplaceDeliveryView> Deliveries, IReadOnlyList<string> AllowedActions, long Version, bool RequiresSensitiveConfirmation,
    IReadOnlyList<MarketplaceLinkRevocationView>? LinkRevocations = null, InvoiceDeliveryRetryView? DeliveryRetry = null,
    string? ReturnDocumentNote = null)
{
    /// <summary>The provider holds the invoice (it has a provider reference): the dialog's follow-up reads "kesildi" from this,
    /// as the server's own answer does (InvoiceInlineRunner), never from the invoice number.</summary>
    public bool IssuedAtProvider { get; init; }
}
// A marketplace link a cancelled invoice left behind. Mode is AUTOMATIC, VERIFY_ONLY or MANUAL
// (MarketplaceInvoiceLinkRevocationPolicy); Instructions tell the operator what to do on the marketplace.
public sealed record MarketplaceLinkRevocationView(Guid DeliveryStateId, Guid? PackageId, string PlatformCode, string PlatformName,
    string? PackageNumber, string Status, string? ErrorCode, string Mode, string Instructions, bool CanAct, string? BlockedReason,
    DateTimeOffset UpdatedAt);

public interface IInvoicingBillingService
{
    Task<PageResult<InvoiceListView>> ListAsync(Guid tenantId, int limit, string? after, string? status, CancellationToken cancellationToken);
    Task<IReadOnlyList<InvoiceWorkspaceItemView>> WorkspaceAsync(Guid tenantId, CancellationToken cancellationToken);
    Task<InvoiceWorkspacePageView> WorkspacePageAsync(Guid tenantId, InvoiceWorkspacePageQuery query, CancellationToken cancellationToken);
    Task<InvoiceWorkspaceSummaryView> WorkspaceSummaryAsync(Guid tenantId, CancellationToken cancellationToken);
    Task<ServiceResult<bool>> ConfirmMarketplaceDeliveredAsync(Guid tenantId, Guid orderId, string correlationId, CancellationToken cancellationToken);
    // "Çözüldü Olarak İşaretle" / "İşareti Kaldır" (InvoiceReviewPolicy): a mark only; nothing about the invoice changes.
    Task<ServiceResult<InvoiceReviewMarkResult>> MarkReviewedAsync(Guid tenantId, Guid userId, InvoiceReviewMarkCommand command, string correlationId, CancellationToken cancellationToken);
    Task<ServiceResult<InvoiceReviewClearResult>> ClearReviewMarksAsync(Guid tenantId, Guid userId, InvoiceReviewClearCommand command, string correlationId, CancellationToken cancellationToken);
    Task<ServiceResult<InvoiceReturnMoveResult>> MoveToReturnsAsync(Guid tenantId, Guid userId, InvoiceReturnMoveCommand command, bool undo, string correlationId, CancellationToken cancellationToken);
    Task<ServiceResult<bool>> ReplaceCancelledInvoiceAsync(Guid tenantId, Guid orderId, string correlationId, CancellationToken cancellationToken);
    Task<ServiceResult<bool>> ConfirmNoRemoteInvoiceAsync(Guid tenantId, Guid orderId, string correlationId, CancellationToken cancellationToken, bool searchedByOrderNumber = false);
    Task<ServiceResult<Guid>> EnqueueOrderInvoiceReconciliationAsync(Guid tenantId, Guid orderId, string idempotencyKey, string correlationId, CancellationToken cancellationToken);
    Task<ServiceResult<IReadOnlyList<InvoiceWorkspacePreviewItem>>> PreviewWorkspaceInvoicesAsync(Guid tenantId, InvoiceWorkspacePreviewRequest request, CancellationToken cancellationToken);
    Task<ServiceResult<InvoiceWorkspaceConfirmResult>> ConfirmWorkspaceInvoicesAsync(Guid tenantId, InvoiceWorkspacePreviewConfirmRequest request, string idempotencyKey, string correlationId, CancellationToken cancellationToken);
    Task<ServiceResult<InvoiceDetailView>> CreateDraftAsync(Guid tenantId, CreateInvoiceCommand command, string idempotencyKey, CancellationToken cancellationToken);
    Task<ServiceResult<InvoiceDetailView>> GetAsync(Guid tenantId, Guid id, CancellationToken cancellationToken);
    Task<ServiceResult<InvoiceDetailView>> ValidateAsync(Guid tenantId, Guid id, long expectedVersion, CancellationToken cancellationToken);
    Task<ServiceResult<Guid>> EnqueueSubmitAsync(Guid tenantId, Guid id, long expectedVersion, string idempotencyKey, string correlationId, CancellationToken cancellationToken);
    Task<ServiceResult<Guid>> EnqueueStageCapabilityProbeAsync(Guid tenantId, Guid id, long expectedVersion, string idempotencyKey, string correlationId, CancellationToken cancellationToken);
    Task<ServiceResult<Guid>> EnqueueReconcileAsync(Guid tenantId, Guid id, string idempotencyKey, string correlationId, CancellationToken cancellationToken);
    Task<ServiceResult<Guid>> EnqueueDeliveryAsync(Guid tenantId, Guid id, string idempotencyKey, string correlationId, CancellationToken cancellationToken);
    // "Tekrar Dene": fetches the stored invoice's document again when it is missing, then delivers it; never issues a new invoice.
    Task<ServiceResult<Guid>> RetryDeliveryAsync(Guid tenantId, Guid id, string idempotencyKey, string correlationId, CancellationToken cancellationToken);
    Task<ServiceResult<Guid>> EnqueueCancellationAsync(Guid tenantId, Guid id, long expectedVersion, string idempotencyKey, string correlationId, CancellationToken cancellationToken);
    // Operator-triggered only: removes (Trendyol) or verifies the removal of (Hepsiburada) the link a cancelled invoice left on a package.
    Task<ServiceResult<MarketplaceLinkRevocationView>> RevokeMarketplaceLinkAsync(Guid tenantId, Guid invoiceId, Guid deliveryStateId, string idempotencyKey, string correlationId, CancellationToken cancellationToken);
    Task<ServiceResult<(Stream Content, string MimeType, string FileName)>> OpenDocumentAsync(Guid tenantId, Guid invoiceId, Guid documentId, CancellationToken cancellationToken);
}

public interface IInvoicingJobProcessor
{
    /// <summary>Whether the last submission run here was this invoice's and it is certain that no fiscal request left (none of its own, no
    /// earlier one open). False: one left, or it is not known.</summary>
    bool SubmissionNotSent(Guid invoiceId) => false;

    Task<JobExecutionResult> ProcessAsync(Guid tenantId, Guid? connectionId, string jobType, string payloadJson, string correlationId, CancellationToken cancellationToken);
}
