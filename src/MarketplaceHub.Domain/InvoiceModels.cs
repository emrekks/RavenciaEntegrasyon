namespace MarketplaceHub.Domain;

public enum InvoiceStatus
{
    Draft,
    Validating,
    ValidationFailed,
    Ready,
    Submitting,
    UnknownResult,
    Submitted,
    Accepted,
    Rejected,
    MarketplacePending,
    MarketplaceFailed,
    Completed,
    CancellationPending,
    Cancelled,
    CancellationRejected,
    AdjustmentRequired,
    ManualReview,
    CancelledLocal
}

public static class InvoiceStateMachine
{
    private static readonly IReadOnlyDictionary<InvoiceStatus, InvoiceStatus[]> Allowed =
        new Dictionary<InvoiceStatus, InvoiceStatus[]>
        {
            [InvoiceStatus.Draft] = [InvoiceStatus.Validating, InvoiceStatus.CancelledLocal],
            [InvoiceStatus.Validating] = [InvoiceStatus.Ready, InvoiceStatus.ValidationFailed],
            [InvoiceStatus.ValidationFailed] = [InvoiceStatus.Validating, InvoiceStatus.ManualReview, InvoiceStatus.CancelledLocal],
            [InvoiceStatus.Ready] = [InvoiceStatus.Submitting],
            [InvoiceStatus.Submitting] = [InvoiceStatus.Submitted, InvoiceStatus.Rejected, InvoiceStatus.UnknownResult],
            [InvoiceStatus.UnknownResult] = [InvoiceStatus.Submitted, InvoiceStatus.Rejected, InvoiceStatus.ManualReview],
            [InvoiceStatus.Submitted] = [InvoiceStatus.Accepted, InvoiceStatus.Rejected, InvoiceStatus.MarketplacePending, InvoiceStatus.Completed, InvoiceStatus.MarketplaceFailed],
            [InvoiceStatus.Accepted] = [InvoiceStatus.MarketplacePending, InvoiceStatus.CancellationPending, InvoiceStatus.Completed, InvoiceStatus.MarketplaceFailed, InvoiceStatus.AdjustmentRequired],
            [InvoiceStatus.MarketplacePending] = [InvoiceStatus.Completed, InvoiceStatus.MarketplaceFailed, InvoiceStatus.ManualReview, InvoiceStatus.AdjustmentRequired],
            [InvoiceStatus.MarketplaceFailed] = [InvoiceStatus.MarketplacePending, InvoiceStatus.ManualReview, InvoiceStatus.AdjustmentRequired],
            [InvoiceStatus.Completed] = [InvoiceStatus.CancellationPending, InvoiceStatus.AdjustmentRequired, InvoiceStatus.MarketplaceFailed, InvoiceStatus.ManualReview],
            // The order was cancelled or a return was accepted after the sale invoice: the e-Archive is cancelled after
            // review; the panel never issues a return invoice (owner, 6 Nov 2026).
            [InvoiceStatus.AdjustmentRequired] = [InvoiceStatus.CancellationPending, InvoiceStatus.ManualReview],
            [InvoiceStatus.CancellationPending] = [InvoiceStatus.Cancelled, InvoiceStatus.CancellationRejected],
            // A refused cancellation can be requested again from the panel.
            [InvoiceStatus.CancellationRejected] = [InvoiceStatus.CancellationPending],
            // The owner's own actions only (background jobs never move an invoice out of review): a new submission, or
            // the e-Archive cancellation of an issued invoice whose order was cancelled (scan A-2).
            [InvoiceStatus.ManualReview] = [InvoiceStatus.Submitting, InvoiceStatus.CancellationPending]
        };

    public static bool CanTransition(InvoiceStatus current, InvoiceStatus next) =>
        current == next || Allowed.TryGetValue(current, out var allowed) && allowed.Contains(next);
}

public sealed class LegalEntityProfile : IConcurrencyVersioned
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public required string Title { get; set; }
    public required string ProtectedTaxId { get; set; }
    public required string MaskedTaxId { get; set; }
    public required string AddressSnapshotJson { get; set; }
    public required string ContactSnapshotJson { get; set; }
    public required string Status { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public long Version { get; set; } = 1;
}

public sealed class InvoicePolicy : IConcurrencyVersioned
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ProviderConnectionId { get; set; }
    public required string TriggerState { get; set; }
    public required string PackageScope { get; set; }
    public required string DueRule { get; set; }
    public required string RoundingRule { get; set; }
    public required string AdjustmentRule { get; set; }
    // Always written false and read by nothing: the panel never issues an invoice by itself. The column stays.
    public bool AutoSubmit { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public long Version { get; set; } = 1;
}

public sealed class Invoice : IConcurrencyVersioned
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid OrderId { get; set; }
    public Guid? PackageId { get; set; }
    // New sale invoices claim one durable fiscal slot for the whole order.
    // Legacy duplicates stay unguarded and are blocked by application review.
    public bool OrderFiscalGuarded { get; set; }
    public Guid ProviderConnectionId { get; set; }
    public Guid LegalEntityProfileId { get; set; }
    public Guid InvoicePolicyId { get; set; }
    public required string InvoiceType { get; set; }
    public required string SequencePurpose { get; set; }
    // VERITABANI-DAGITIM-11: "SequenceNumber" was never written or read (the official number is InvoiceNumber, from the
    // provider). Expand-contract: the model stopped mapping it (20261116090000_StopMappingInvoiceSequenceNumber); the column
    // is dropped in the next release (20261116180000_DropInvoiceSequenceNumber, expand-contract phase 2).
    public InvoiceStatus Status { get; set; } = InvoiceStatus.Draft;
    public required string Currency { get; set; }
    public decimal TaxExclusiveTotal { get; set; }
    public decimal DiscountTotal { get; set; }
    public decimal TaxTotal { get; set; }
    public decimal PayableTotal { get; set; }
    public required string Note { get; set; }
    // Off unless the owner turns it on (report item 18), as the invoice preview starts.
    public bool IncludeInternetSalesInfo { get; set; }
    public required string IdempotencyKey { get; set; }
    public string? ExternalReference { get; set; }
    public string? InvoiceNumber { get; set; }
    public string? EttnUuid { get; set; }
    public DateTimeOffset? DueAt { get; set; }
    public DateTimeOffset? IssuedAt { get; set; }
    public Guid? OriginalInvoiceId { get; set; }
    public string? LastErrorCode { get; set; }
    // The scheduler's retry of the document fetch and marketplace delivery (InvoiceDeliveryAutoRetryPolicy): attempts
    // made since the last manual retry, and when the next one is due. Derived like DueAt: they change neither Version
    // nor UpdatedAt.
    public int DeliveryRetryAttempts { get; set; }
    public DateTimeOffset? DeliveryRetryNextAt { get; set; }
    // When the owner confirmed "Yine de Kes" on the warning "Bu Sipariş İçin Fatura Gerekmiyor" for an order whose every
    // unit was returned (InvoiceNoInvoiceDuePolicy, 1 Dec 2026). Without it a sale invoice of such an order is never drafted,
    // approved or issued; with it the invoice covers the whole sale and the last check before issuing lets it through.
    public DateTimeOffset? NoInvoiceDueAcknowledgedAt { get; set; }
    // The VAT rates the owner picked for lines whose reported rate is not the panel's, each with the rates it was picked between
    // (InvoiceVatRateConflictPolicy, 26 Dec 2026). The last check before issuing takes one only while the rates are still those.
    public string? VatRateChoicesJson { get; set; }
    // The returned or cancelled units the owner chose to put on this invoice, each with the line's units it was chosen on
    // (InvoiceRemovedUnitChoicePolicy, 27 Dec 2026); null when they are left out. Once those units are others it is not issued.
    public string? RemovedUnitChoicesJson { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public long Version { get; set; } = 1;
}

public sealed class InvoiceLine
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid InvoiceId { get; set; }
    public Guid? OrderLineId { get; set; }
    public int LineSequence { get; set; }
    public required string DescriptionSnapshot { get; set; }
    public string? SkuSnapshot { get; set; }
    public required string UnitSnapshot { get; set; }
    public decimal Quantity { get; set; }
    public decimal UnitPrice { get; set; }
    public decimal DiscountAmount { get; set; }
    public decimal VatRate { get; set; }
    public decimal VatAmount { get; set; }
    public decimal LineTotal { get; set; }
}

public sealed class InvoicePartySnapshot
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid InvoiceId { get; set; }
    public required string Role { get; set; }
    public required string ProtectedContent { get; set; }
    public required string ContentHash { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class InvoiceDocument
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid InvoiceId { get; set; }
    public required string DocumentType { get; set; }
    public Guid FileAssetId { get; set; }
    public required string Sha256 { get; set; }
    public string? ExternalDocumentId { get; set; }
    public string? PermanentUrl { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>
/// A document supplied by the operator for an order. It deliberately has no
/// dependency on a fiscal provider connection or a fiscal Invoice row.
/// Uploading it is local-only; delivery is a separate, explicit action.
/// </summary>
public sealed class ManualOrderInvoiceDocument : IConcurrencyVersioned
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid OrderId { get; set; }
    public Guid? PackageId { get; set; }
    public Guid ConnectionId { get; set; }
    public string? InvoiceNumber { get; set; }
    public DateTimeOffset? IssuedAt { get; set; }
    public required string IdempotencyKey { get; set; }
    public required string DocumentType { get; set; }
    public required string DocumentUrl { get; set; }
    public Guid? FileAssetId { get; set; }
    public string? Sha256 { get; set; }
    public required string Status { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public long Version { get; set; } = 1;
}

public sealed class ManualOrderInvoiceDeliveryState : IConcurrencyVersioned
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid DocumentId { get; set; }
    public Guid ConnectionId { get; set; }
    public Guid PackageId { get; set; }
    public required string IdempotencyKey { get; set; }
    public required string RequestHash { get; set; }
    public required string Status { get; set; }
    public int AttemptCount { get; set; }
    public string? ExternalReference { get; set; }
    public string? ErrorCode { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public long Version { get; set; } = 1;
}

public sealed class InvoiceSubmissionAttempt
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid InvoiceId { get; set; }
    public int AttemptNumber { get; set; }
    public required string RequestHash { get; set; }
    public required string Outcome { get; set; }
    public string? ErrorClass { get; set; }
    public string? ErrorCode { get; set; }
    public string? RemoteRequestId { get; set; }
    public string? ExternalReference { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
}

public sealed class MarketplaceDelivery
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid InvoiceId { get; set; }
    public Guid ConnectionId { get; set; }
    public Guid? PackageId { get; set; }
    public int AttemptNumber { get; set; }
    public required string IdempotencyKey { get; set; }
    public string? ExternalIdempotencyKey { get; set; }
    public required string RequestHash { get; set; }
    public required string DeliveryType { get; set; }
    public required string Status { get; set; }
    public string? ExternalReference { get; set; }
    public string? ErrorCode { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
}

public sealed class MarketplaceDeliveryState : IConcurrencyVersioned
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid InvoiceId { get; set; }
    public Guid ConnectionId { get; set; }
    public Guid? PackageId { get; set; }
    public int AttemptNumber { get; set; }
    public required string ExternalIdempotencyKey { get; set; }
    public required string RequestHash { get; set; }
    public required string DeliveryType { get; set; }
    public required string Status { get; set; }
    public string? ExternalReference { get; set; }
    public string? ErrorCode { get; set; }
    // The link this delivery sent (E-Faturam's permanent URL or the panel's public link, stored form). Null on deliveries
    // recorded before 17 Nov 2026: their link is read the old way (InvoiceDeliveredLinks).
    public string? InvoiceLink { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public long Version { get; set; } = 1;
}

/// <summary>
/// "Çözüldü Olarak İşaretle" (owner, 29 Nov 2026): the owner's statement that he handled a row of Faturalar › İncelenecekler
/// (issued a return document himself, checked the marketplace...). Only a mark: it never changes the invoice, its retries or
/// anything sent to a provider or marketplace. It holds for the exact situation it was made for (ReasonKey: the row's review
/// reason and code); once the row's reason differs the mark no longer applies and the row is listed again. One per package;
/// removing the mark deletes the row. Both are audited (AuditLog).
/// </summary>
// Faturalar › İadeler: the owner moved this order there by hand (owner, 1 Dec 2026): a returned order with no invoice that
// he wants listed with the returns. Only a list placement; it never changes an order or an invoice.
public sealed class InvoiceReturnMove
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid OrderId { get; set; }
    public Guid MovedByUserId { get; set; }
    public string? MovedByName { get; set; }
    public DateTimeOffset MovedAt { get; set; }
}

public sealed class InvoiceReviewMark
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid PackageId { get; set; }
    public Guid? InvoiceId { get; set; }
    public required string ReasonKey { get; set; }
    public string? Note { get; set; }
    public Guid MarkedByUserId { get; set; }
    public string? MarkedByName { get; set; }
    public DateTimeOffset MarkedAt { get; set; }
}
