using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

// ISLEYICI-9 stage 5 step 3d (16 Nov 2026): the product writes — PRODUCT_CREATE, PRODUCT_UPDATE (Trendyol's content and
// update groups, PTT AVM's own update), PRODUCT_ARCHIVE (a sale-status job is SaleStatusJobService's) and PRODUCT_APPROVAL_RECONCILE —
// with the publication-side link writes (ProductLinks), moved out of the job processor whole: each of its partial files
// became a part of this class unchanged but for its class line. Every send opens, sends and closes its ExternalEffect
// record through the processor's ExternalEffectGuard and checks the same write switches (JobWriteSwitches). It works for
// one run of one job (run) on the job's AppDbContext.
internal sealed partial class ProductJobService(
    AppDbContext db,
    IssueRecorder issues,
    IProductPort products,
    IReferenceDataPort references,
    IConfiguration configuration,
    TimeProvider timeProvider,
    ExternalEffectGuard effectGuard,
    JobWriteSwitches writeSwitches,
    OrderIngestionService orderIngestion,
    VariantLinkBookkeeping variantLinks,
    JobErrorMask? errorMask,
    JobRunContext run)
{
    // The payload deadline is the authoritative approval bound. The worker currently
    // applies exponential backoff, but this ceiling also keeps retry accounting from
    // becoming the earlier bound if the polling schedule is made more frequent later.

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    // The approval check's per-card steps (ProductApprovalReconciler), built once per run over this run's classes.
    private ProductApprovalReconciler? approvals;
    private ProductApprovalReconciler Approvals => approvals ??= new(this, db, products, timeProvider, errorMask);

    // What the moved code used from the processor: the same classes and helpers the processor calls.
    private Task RecordIssue(Guid tenantId, string key, string code, string summary, CancellationToken cancellationToken) =>
        issues.RecordAsync(tenantId, key, code, summary, timeProvider.GetUtcNow(), cancellationToken);

    // The notice of a card Trendyol no longer knows, the one the nightly verification leaves (ListingVerificationService).
    internal Task RecordListingNotFound(Guid tenantId, Guid connectionId, int variants, CancellationToken cancellationToken) =>
        RecordIssue(tenantId, $"listing-not-found:{connectionId}", "LISTING_NOT_FOUND", ListingVerificationPolicy.NotFoundSummary(PlatformCodes.Trendyol, 1, variants), cancellationToken);

    internal AdapterContext Context(Guid tenantId, Guid connectionId, string correlationId, string idempotency) => new(tenantId, connectionId, correlationId, idempotency, timeProvider.GetUtcNow().AddMinutes(2));

    internal void TrackRequest() => run.TrackRequest();

    private void TrackReceived() => run.TrackReceived();

    internal void TrackResultFailure(AdapterError? error) => run.TrackResultFailure(error);

    private static string Hash(string value) => TextValues.Sha256Hex(value);

    private static string Short(string? value, int maximum) => CatalogAttributeService.Short(value, maximum);

    private static string AmbiguousCreateSummary(AdapterError error) => PriceStockService.AmbiguousCreateSummary(error);

    internal Task<string?> ConnectionPlatformCode(Guid tenantId, Guid connectionId, CancellationToken cancellationToken) =>
        orderIngestion.ConnectionPlatformCode(tenantId, connectionId, cancellationToken);

    private Task<bool> ExternalIdTaken(Guid tenantId, Guid connectionId, string externalId, Guid? exceptLinkId, CancellationToken cancellationToken) =>
        variantLinks.ExternalIdTaken(tenantId, connectionId, externalId, exceptLinkId, cancellationToken);

    private Task<bool> ExternalWriteMasterAllowedAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken) =>
        writeSwitches.ExternalWriteMasterAllowedAsync(tenantId, connectionId, cancellationToken);

    private Task<bool> PttAvmManualWritesAllowedAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken) =>
        writeSwitches.PttAvmManualWritesAllowedAsync(tenantId, connectionId, cancellationToken);

    private Task<bool> HasHepsiburadaPublicationEvidenceAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken) =>
        writeSwitches.HasHepsiburadaPublicationEvidenceAsync(tenantId, connectionId, cancellationToken);

    // Write gates (ARC-012 F4, 19 Dec 2026): a gate of the product-create SUBMIT answered `allowed`. A refusal is decided with
    // WritePermission's PublicationSubmit stage at once (a closed gate closes the stage; the decision is counted), an open gate only
    // when it is the last one (`last`), since the stage is open only when every gate is: there the stage must also pass
    // (MarketplaceSync:WriteGates:Publication:UseWritePermission, bound by default; WriteGateDecision).
    private async Task<bool> PublicationSubmitGate(Guid tenantId, Guid connectionId, bool allowed, CancellationToken cancellationToken, bool last = false) =>
        !allowed || last
            ? (await WriteGateDecision.DecideByIdAsync(db, configuration, WriteGateFamily.Publication, "ProductJobService.CreateProductCore (submit)", WriteGateStage.PublicationSubmit,
                tenantId, connectionId, allowed, cancellationToken)).Allowed
            : allowed;

    // WritePermission's refusal of a SUBMIT every gate let through (a difference the decision logs as an Error), named as the first
    // gate names its own.
    private Task<JobExecutionResult> PublicationWritesOff(Guid tenantId, Guid connectionId, ChannelListingProfile profile, ProductPublicationJobPayload payload, CancellationToken cancellationToken) =>
        MarkPublicationResult(tenantId, connectionId, profile, "BLOCKED", "EXTERNAL_WRITES_DISABLED",
            JobExecutionResult.Blocked("EXTERNAL_WRITES_DISABLED", "Dış yazma anahtarı kapalı; pazar yeri isteği gönderilmedi."), cancellationToken, payload.PayloadHash);
}
