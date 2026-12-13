using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The delivery of one issued invoice's link to one package (DeliverSinglePackage), split on 10 Dec 2026 from one 695-line method into named
// steps over a PackageDelivery state. Statements, their order, saves, version bumps, clock readings, messages and codes are those of the one
// method it was; only the place of each changed (the order's anonymous projection became a named record, and lines over 250 characters are
// wrapped without touching a token). A step answers null to let the delivery go on, or the value the method returns.
internal sealed partial class InvoicingJobProcessor
{
    // The order's facts the delivery reads.
    private sealed record DeliveryOrder(string OrderNumber, string ExternalOrderId, string CustomerSnapshotJson, DateTimeOffset OrderedAt, DateTimeOffset LastRemoteModifiedAt, string? StoreFrontCode);

    // One delivery as it moves through the steps: what the job names and what each step leaves for the next.
    private sealed class PackageDelivery
    {
        public required Guid TenantId { get; init; }
        public required Guid JobConnectionId { get; init; }
        public required Guid TargetPackageId { get; init; }
        public required string PayloadJson { get; init; }
        public required string CorrelationId { get; init; }
        public OneTimeInvoiceDeliveryAuthorization? OneTimeAuthorization { get; set; }
        public Invoice Invoice { get; set; } = null!;
        public bool ManualDeliveryRetry { get; set; }
        public bool OwnerRetryAfterIdentityChange { get; set; }
        public ShipmentPackage Package { get; set; } = null!;
        public DeliveryOrder? Order { get; set; }
        public string? PlatformCode { get; set; }
        public PermanentInvoiceDocument? PermanentDocument { get; set; }
        public MarketplaceDeliveryState? State { get; set; }
        public string? PermanentUrl { get; set; }
        public bool ProviderLinkChosen { get; set; }
        public Uri Link { get; set; } = null!;
        public string Payload { get; set; } = null!;
        public string RequestHash { get; set; } = null!;
        public bool StateIsNew { get; set; }
        public string StatusBefore { get; set; } = null!;
        public string? ErrorBefore { get; set; }
    }

    // In order: the job's target and its gates, the delivery state and the link to send, what the stored state already says, the uncertain delivery's
    // read-back, the read of the marketplace right before the write and what it shows, the link and the body, the delivery's identity and the
    // environments, the STARTED record, the send and its answer.
    private async Task<bool> DeliverSinglePackage(Guid tenantId, Guid jobConnectionId, Guid targetPackageId, string payloadJson, string correlationId, CancellationToken cancellationToken)
    {
        var run = new PackageDelivery { TenantId = tenantId, JobConnectionId = jobConnectionId, TargetPackageId = targetPackageId, PayloadJson = payloadJson, CorrelationId = correlationId };
        if (await LoadDeliveryTarget(run, cancellationToken) is { } loaded) return loaded;
        if (await SettleDeliveryState(run, cancellationToken) is { } settled) return settled;
        if (await ChooseDeliveryLink(run, cancellationToken) is { } chosen) return chosen;
        if (await ApplyStoredDeliveryState(run, cancellationToken) is { } stored) return stored;
        if (await RecoverUncertainDelivery(run, cancellationToken) is { } recovered) return recovered;
        await RefuseManuallyUploadedInvoice(run, cancellationToken);
        var beforeDelivery = await ReadMarketplaceBeforeDelivery(run, cancellationToken);
        if (await JudgeMarketplaceBeforeDelivery(run, beforeDelivery, cancellationToken) is { } judged) return judged;
        if (await CheckLinkToSend(run, cancellationToken) is { } unsent) return unsent;
        await BuildDeliveryPayload(run, cancellationToken);
        await AdoptDeliveryIdentity(run, cancellationToken);
        await CheckDeliveryEnvironments(run, cancellationToken);
        await StartDeliveryRecord(run, cancellationToken);
        await CheckInvoiceStillDeliverable(run, cancellationToken);
        var result = await SendDeliveryLink(run, cancellationToken);
        await CheckInvoiceAfterSend(run, result, cancellationToken);
        await SettleSendFailure(run, result, cancellationToken);
        return await RecordSubmittedDelivery(run, result, cancellationToken);
    }

    // The invoice, the package and the order the job names, and the gates that stop a delivery before anything is read: the invoice's own status, an order cancelled as a whole, an invoice in review that only the owner may take out.
    private async Task<bool?> LoadDeliveryTarget(PackageDelivery run, CancellationToken cancellationToken)
    {
        var tenantId = run.TenantId;
        var jobConnectionId = run.JobConnectionId;
        var targetPackageId = run.TargetPackageId;
        var payloadJson = run.PayloadJson;
        if (!TryReadOneTimeInvoiceDeliveryAuthorization(payloadJson, out var oneTimeAuthorization)) return false;
        var invoice = await FindInvoice(tenantId, payloadJson, cancellationToken);
        if (invoice is null) return false;
        if (InvoiceDeliveryGuardPolicy.InvoiceBlocksDelivery(invoice.Status))
            throw new JobProcessingException(JobExecutionResult.Blocked(InvoiceDeliveryGuardPolicy.InvoiceNotDeliverableCode,
                "Fatura iptal sürecinde, iptal edilmiş, reddedilmiş veya düzeltme bekliyor; pazaryerine fatura linki gönderilmedi."));
        // ManualReview belongs to the owner: no delivery job (automatic, recovery or retry) takes the invoice out of it.
        // The owner's own "Tekrar Gönder" moves it to MarketplacePending before its job runs (EnqueueDeliveryAsync); the
        // one-time delivery the owner authorized for a fixed order keeps its own checks.
        // A job queued before the order was cancelled (EnqueueDeliveryAsync refuses one after it) sends nothing either.
        if (await OrderFullyCancelledAsync(tenantId, invoice.OrderId, cancellationToken))
            throw new JobProcessingException(JobExecutionResult.Blocked(InvoiceDeliveryGuardPolicy.OrderCancelledCode,
                "Sipariş iptal edildi; fatura linki pazaryerine gönderilmedi. Kesilmiş faturanın e-Arşiv iptali gerekli."));
        if (invoice.Status == InvoiceStatus.ManualReview && oneTimeAuthorization is null)
            throw new JobProcessingException(JobExecutionResult.Blocked(InvoiceDeliveryGuardPolicy.ManualReviewOwnerOnlyCode,
                "Fatura incelemede; pazaryerine iletim yalnız sizin işleminizle (Tekrar Gönder) başlar. Otomatik iş faturanın durumunu değiştirmedi."));
        using var deliveryJobPayload = JsonDocument.Parse(payloadJson);
        var ownerRetry = deliveryJobPayload.RootElement.TryGetProperty("manualDeliveryRetry", out var retryValue)
            && retryValue.ValueKind == JsonValueKind.True;
        var manualDeliveryRetry = ownerRetry && invoice.LastErrorCode == InvoiceMarketplaceRetryPolicy.RepeatedRemoteFailure;
        // The owner sent again a delivery that stopped on another identity: this attempt takes the current one.
        var ownerRetryAfterIdentityChange = ownerRetry && invoice.LastErrorCode == InvoiceMarketplaceRetryPolicy.DeliveryIdentityChanged;
        // Tracked: the delivery reads write the marketplace's invoice state onto the package. Read without tracking,
        // those writes were dropped, so the stored references never caught up and every attempt added the same
        // reference-history row again.
        var package = await db.ShipmentPackages.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == targetPackageId && x.OrderId == invoice.OrderId, cancellationToken);
        var order = package is null
            ? null
            : await db.Orders.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == package.OrderId).Select(x => new DeliveryOrder(x.OrderNumber, x.ExternalOrderId, x.CustomerSnapshotJson, x.OrderedAt, x.LastRemoteModifiedAt,
                x.StoreFrontCode)).SingleOrDefaultAsync(cancellationToken);
        if (package is null || package.ConnectionId != jobConnectionId) return false;
        var platformCode = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == package.ConnectionId).Select(x => x.PlatformCode).SingleOrDefaultAsync(cancellationToken);
        var permanentDocument = await LoadPermanentInvoiceDocumentAsync(tenantId, invoice.Id, cancellationToken);
        run.OneTimeAuthorization = oneTimeAuthorization;
        run.Invoice = invoice;
        run.ManualDeliveryRetry = manualDeliveryRetry;
        run.OwnerRetryAfterIdentityChange = ownerRetryAfterIdentityChange;
        run.Package = package;
        run.Order = order;
        run.PlatformCode = platformCode;
        run.PermanentDocument = permanentDocument;
        return null;
    }

    // The delivery state of the package, the link it carried, a link in removal, the one-time delivery's own check, and an uncertain delivery on a marketplace that resends.
    private async Task<bool?> SettleDeliveryState(PackageDelivery run, CancellationToken cancellationToken)
    {
        var tenantId = run.TenantId;
        var jobConnectionId = run.JobConnectionId;
        var correlationId = run.CorrelationId;
        var oneTimeAuthorization = run.OneTimeAuthorization;
        var invoice = run.Invoice;
        var package = run.Package;
        var order = run.Order;
        var platformCode = run.PlatformCode;
        var permanentDocument = run.PermanentDocument;
        var state = await LoadDeliveryState(tenantId, invoice.Id, package.Id, cancellationToken);
        // A delivery that already carried a link keeps it (resends, confirmation, recovery); one recorded before the link
        // was stored keeps the link it was chosen with then, the latest document's.
        var permanentUrl = state?.InvoiceLink ?? permanentDocument?.PermanentUrl;
        // A link in removal (or already removed) belongs to a cancelled invoice and is never sent again.
        if (InvoiceDeliveryGuardPolicy.StateBlocksDelivery(state?.Status))
            throw new JobProcessingException(JobExecutionResult.Blocked(InvoiceDeliveryGuardPolicy.LinkRevocationOpenCode,
                "Bu paketteki fatura linki kaldırma sürecinde veya kaldırıldı; pazaryerine yeniden gönderilmedi."));
        if (oneTimeAuthorization is not null
            && !await IsValidOneTimeInvoiceDeliveryAsync(tenantId, jobConnectionId, invoice, package, order?.OrderNumber, oneTimeAuthorization, state, cancellationToken))
            return false;
        // Report item 11: an uncertain delivery on n11, Pazarama or PTT AVM goes to the automatic retry schedule. It is
        // settled here, before the document-bound link is chosen below, so a resend carries the same link.
        if (oneTimeAuthorization is null && state?.Status is "UNKNOWN" or "STARTED" && InvoiceDeliveryAutoRetryPolicy.RetriesUncertainDelivery(platformCode)
            && await SettleUncertainDeliveryAsync(tenantId, invoice, package, state, platformCode!, order?.OrderNumber, order?.OrderedAt, order?.LastRemoteModifiedAt, order?.StoreFrontCode, correlationId, cancellationToken))
            return true;
        run.State = state;
        run.PermanentUrl = permanentUrl;
        return null;
    }

    // The link a delivery that carried none yet will send: E-Faturam's permanent URL or the panel's document-bound link.
    private async Task<bool?> ChooseDeliveryLink(PackageDelivery run, CancellationToken cancellationToken)
    {
        var tenantId = run.TenantId;
        var oneTimeAuthorization = run.OneTimeAuthorization;
        var invoice = run.Invoice;
        var order = run.Order;
        var platformCode = run.PlatformCode;
        var state = run.State;
        var permanentUrl = run.PermanentUrl;
        // The link of a delivery that carried none yet (MarketplaceInvoiceLinkPolicy, 17 Nov 2026): E-Faturam's permanent
        // URL, which the PDF was downloaded from and checked, unless the setting says Panel or the marketplace takes only
        // links ending in a document extension (n11, Pazarama, PTT AVM); those get the document-bound panel link, which the API
        // also serves as .../invoice.pdf. An invoice that already has a panel delivery link keeps it. A delivery in
        // flight, or one that recorded its link, is never given another one here.
        var choosesLink = state?.InvoiceLink is null
            && state?.Status is not ("STARTED" or "UNKNOWN" or "SUBMITTED" or "CONFIRMATION_RETRYABLE" or "CONFIRMED");
        var existingPanelLink = choosesLink
            ? await db.InvoiceDocuments.SingleOrDefaultAsync(x => x.TenantId == tenantId
                && x.InvoiceId == invoice.Id && x.DocumentType == InvoiceDeliveredLinks.MarketplaceDeliveryDocumentType, cancellationToken)
            : null;
        var panelLink = choosesLink
            && (existingPanelLink is not null
                || oneTimeAuthorization is not null && OneTimeInvoiceDeliveryPolicy.IsAuthorizedStageDocument(order?.OrderNumber, invoice.Id)
                || !MarketplaceInvoiceLinkPolicy.UsesProviderLink(platformCode, configuration[MarketplaceInvoiceLinkPolicy.SettingKey]));
        var providerLinkChosen = choosesLink && !panelLink;
        if (providerLinkChosen)
        {
            // Only the PDF row INVOICE_DOCUMENT_FETCH wrote after the download and the PDF checks passed holds a verified
            // E-Faturam URL; it is checked right before the send below.
            permanentUrl = await db.InvoiceDocuments.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.InvoiceId == invoice.Id && x.DocumentType == "PDF" && x.PermanentUrl != null)
                .OrderByDescending(x => x.CreatedAt).Select(x => x.PermanentUrl).FirstOrDefaultAsync(cancellationToken);
        }
        if (panelLink)
        {
            // Publish only the already stored PDF, through a document-bound bearer link.
            var deliveryLinkDocument = existingPanelLink;
            if (deliveryLinkDocument is null)
            {
                var document = await db.InvoiceDocuments.Where(x => x.TenantId == tenantId && x.InvoiceId == invoice.Id && x.DocumentType == "PDF")
                    .OrderByDescending(x => x.CreatedAt).FirstOrDefaultAsync(cancellationToken);
                if (document is null) return false;
                deliveryLinkDocument = new InvoiceDocument
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = tenantId,
                    InvoiceId = invoice.Id,
                    DocumentType = "MARKETPLACE_DELIVERY",
                    FileAssetId = document.FileAssetId,
                    Sha256 = document.Sha256,
                    CreatedAt = timeProvider.GetUtcNow()
                };
                deliveryLinkDocument.PermanentUrl = InvoiceDocumentLink.Create(dataProtection, configuration["Marketplace:PublicBaseUrl"] ?? "", tenantId, invoice.Id, deliveryLinkDocument.Id);
                db.InvoiceDocuments.Add(deliveryLinkDocument);
                await db.SaveChangesAsync(cancellationToken);
            }
            if (!Uri.TryCreate(deliveryLinkDocument.PermanentUrl, UriKind.Absolute, out var publicDocumentUri)
                || !publicDocumentUri.AbsolutePath.StartsWith("/api/v1/public/invoice-documents/", StringComparison.Ordinal)) return false;
            permanentUrl = deliveryLinkDocument.PermanentUrl;
        }
        run.PermanentUrl = permanentUrl;
        run.ProviderLinkChosen = providerLinkChosen;
        return null;
    }

    // What the stored delivery state already says: confirmed, submitted, waiting for a confirmation, refused, or interrupted after STARTED.
    private async Task<bool?> ApplyStoredDeliveryState(PackageDelivery run, CancellationToken cancellationToken)
    {
        var tenantId = run.TenantId;
        var correlationId = run.CorrelationId;
        var oneTimeAuthorization = run.OneTimeAuthorization;
        var invoice = run.Invoice;
        var package = run.Package;
        var platformCode = run.PlatformCode;
        var state = run.State;
        if (state?.Status == "CONFIRMED") return true;
        if (oneTimeAuthorization is not null && state?.Status == "STARTED")
            throw new JobProcessingException(JobExecutionResult.ManualReview("ONE_TIME_INVOICE_DELIVERY_ALREADY_STARTED", "Tek seferlik fatura isteği daha önce başlatıldı; dış sonuç doğrulanmadan tekrar gönderilmedi."));
        if (invoice.Status == InvoiceStatus.Completed && state is null)
            throw new JobProcessingException(JobExecutionResult.ManualReview("INVOICE_DELIVERY_EVIDENCE_MISSING",
                "Mali faturanın tamamlanma kaydı var ancak aynı faturanın pazaryerine iletildiğine dair teslim kanıtı bulunamadı; yeniden gönderim yapılmadı."));
        if (invoice.Status == InvoiceStatus.Completed && state?.Status is not "CONFIRMED")
            throw new JobProcessingException(JobExecutionResult.ManualReview("INVOICE_DELIVERY_EVIDENCE_MISSING", "Mali fatura tamamlandı görünse de pazaryeri teslimi doğrulanmamış; kayıt incelemede bırakıldı."));
        if (state?.Status == "SUBMITTED")
        {
            if (string.IsNullOrWhiteSpace(state.ExternalReference))
                throw new JobProcessingException(JobExecutionResult.ManualReview("DELIVERY_REFERENCE_MISSING", "Gönderilmiş fatura bağlantısı için uzak referans bulunamadı; yeniden gönderim yapılmadı."));
            if (string.Equals(platformCode, PlatformCodes.Shopify, StringComparison.OrdinalIgnoreCase))
                return await ConfirmDelivery(tenantId, invoice, package, state, correlationId, cancellationToken);
            // A previous 201 only proves that Trendyol accepted the link
            // submission. Keep it pending until order stream/webhook data
            // reports invoiceStatus=Invoiced or Rejected.
            InvoiceStatusTransition.Move(invoice, InvoiceStatus.MarketplacePending, null);
            invoice.UpdatedAt = timeProvider.GetUtcNow();
            invoice.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        if (state?.Status == "CONFIRMATION_RETRYABLE")
        {
            // The confirmation read is repeated under the state machine and the optimistic lock: a status the machine
            // does not allow to wait for the marketplace (ManualReview never reaches here) stays as it is.
            if (invoice.Status != InvoiceStatus.MarketplacePending)
            {
                if (!InvoiceDeliveryGuardPolicy.BackgroundMayMove(invoice.Status, InvoiceStatus.MarketplacePending))
                    throw new JobProcessingException(JobExecutionResult.Blocked(InvoiceDeliveryGuardPolicy.InvoiceNotDeliverableCode,
                        $"Fatura {invoice.Status} durumunda; pazaryeri teyidi bu durumdan yeniden başlatılmadı."));
                InvoiceStatusTransition.SetStatus(invoice, InvoiceStatus.MarketplacePending);
                invoice.UpdatedAt = timeProvider.GetUtcNow();
                invoice.BumpVersion();
                await db.SaveChangesAsync(cancellationToken);
            }
            return await ConfirmDelivery(tenantId, invoice, package, state, correlationId, cancellationToken);
        }
        if (state?.Status == "FAILED" && oneTimeAuthorization is null)
            throw new JobProcessingException(JobExecutionResult.Blocked("DELIVERY_ALREADY_FAILED", "Önceki fatura bağlantısı teslimi kalıcı olarak reddedildi; yeni dış işlem başlatılmadı."));
        if (state?.Status == "FAILED" && oneTimeAuthorization is not null
            && !OneTimeInvoiceDeliveryPolicy.IsSafePriorFailure(state.Status, state.ErrorCode, state.ExternalReference))
            throw new JobProcessingException(JobExecutionResult.Blocked("ONE_TIME_INVOICE_PRIOR_ATTEMPT_UNSAFE", "Önceki teslim sonucu tek seferlik yeniden gönderim için güvenli değil."));
        if (state?.Status == "STARTED" && oneTimeAuthorization is null)
        {
            // A crash after persisting STARTED may have happened either before
            // or after the remote request. Treat it as uncertain and reconcile
            // by read only; never send a second write from this state.
            AppendDeliveryHistory(state, "UNKNOWN", state.ExternalReference, "DELIVERY_ATTEMPT_INTERRUPTED", timeProvider.GetUtcNow());
            await db.SaveChangesAsync(cancellationToken);
        }
        return null;
    }

    // An uncertain delivery (UNKNOWN, or STARTED after a crash) is reconciled by read only; a send is never repeated from here.
    private async Task<bool?> RecoverUncertainDelivery(PackageDelivery run, CancellationToken cancellationToken)
    {
        var state = run.State;
        if (state?.Status is "UNKNOWN" or "STARTED")
        {
            if (await ReadBackShopifyDelivery(run, cancellationToken) is { } shopify) return shopify;
            if (await ReadBackHepsiburadaDelivery(run, cancellationToken) is { } hepsiburada) return hepsiburada;
            if (await DecideUncertainDelivery(run, cancellationToken) is { } decided) return decided;
        }

        return null;
    }

    // Shopify: the order's metafields are read back before an uncertain delivery is decided.
    private async Task<bool?> ReadBackShopifyDelivery(PackageDelivery run, CancellationToken cancellationToken)
    {
        var tenantId = run.TenantId;
        var correlationId = run.CorrelationId;
        var invoice = run.Invoice;
        var package = run.Package;
        var order = run.Order;
        var platformCode = run.PlatformCode;
        var state = run.State!;
        if (string.Equals(platformCode, PlatformCodes.Shopify, StringComparison.OrdinalIgnoreCase))
        {
            var unknownPermanentUrl = await DeliveredLinkAsync(tenantId, invoice.Id, state, cancellationToken);
            var orderGid = InvoiceJobReadRules.ShopifyOrderGid(order?.ExternalOrderId);
            var liveReadback = await marketplace.QueryDeliveryAsync(
                Context(tenantId, package.ConnectionId, correlationId, $"delivery-recovery-read:{invoice.Id:N}"),
                new(state.ExternalReference ?? package.ExternalPackageId, order?.OrderNumber, orderGid, invoice.InvoiceNumber, unknownPermanentUrl,
                    InvoiceJobReadRules.LookupFor(order?.OrderedAt, order?.LastRemoteModifiedAt, order?.StoreFrontCode, package)),
                cancellationToken);
            if (!liveReadback.IsSuccess) throw JobProcessingException.FromAdapter(liveReadback.Error!);
            if (InvoiceJobReadRules.HasExactDeliveryProof(liveReadback.Value!, invoice.InvoiceNumber, await InvoiceDeliveredLinks.OwnAsync(db, tenantId, invoice.Id, cancellationToken)))
            {
                AppendDeliveryHistory(state, "CONFIRMED", liveReadback.Value!.ExternalReference, null, timeProvider.GetUtcNow());
                await SetInvoiceDeliveryOutcome(tenantId, invoice, cancellationToken);
                await db.SaveChangesAsync(cancellationToken);
                return true;
            }
            if (MarketplaceInvoiceStatePolicy.FromRemote(liveReadback.Value!.RawStatus) == MarketplaceInvoiceStatus.NotInvoiced)
            {
                AppendDeliveryHistory(state, "RETRYABLE_FAILURE", state.ExternalReference, "REMOTE_NOT_INVOICED", timeProvider.GetUtcNow());
                await db.SaveChangesAsync(cancellationToken);
            }
            else
            {
                InvoiceStatusTransition.Move(invoice, InvoiceStatus.ManualReview, "REMOTE_INVOICE_NUMBER_MISMATCH");
                invoice.UpdatedAt = timeProvider.GetUtcNow();
                invoice.BumpVersion();
                AppendDeliveryHistory(state, "UNKNOWN", state.ExternalReference, invoice.LastErrorCode, timeProvider.GetUtcNow());
                await db.SaveChangesAsync(cancellationToken);
                throw new JobProcessingException(JobExecutionResult.ManualReview(invoice.LastErrorCode!, "Shopify'da bu mali faturayla eşleşen iki metafield doğrulanamadı. Belirsiz yazma otomatik tekrarlanmadı."));
            }
        }
        return null;
    }

    // Hepsiburada: the order is read live and the package's invoice state refreshed before an uncertain delivery is decided.
    private async Task<bool?> ReadBackHepsiburadaDelivery(PackageDelivery run, CancellationToken cancellationToken)
    {
        var tenantId = run.TenantId;
        var correlationId = run.CorrelationId;
        var invoice = run.Invoice;
        var package = run.Package;
        var order = run.Order;
        var platformCode = run.PlatformCode;
        var state = run.State!;
        if (string.Equals(platformCode, PlatformCodes.Hepsiburada, StringComparison.OrdinalIgnoreCase))
        {
            var liveReadback = await marketplace.QueryDeliveryAsync(
                Context(tenantId, package.ConnectionId, correlationId, $"delivery-recovery-read:{invoice.Id:N}"),
                new(package.ExternalPackageId, order?.OrderNumber, Lookup: InvoiceJobReadRules.LookupFor(order?.OrderedAt, order?.LastRemoteModifiedAt, order?.StoreFrontCode, package)),
                cancellationToken);
            if (!liveReadback.IsSuccess)
                throw JobProcessingException.FromAdapter(liveReadback.Error!);

            // Hepsiburada exposes hasInvoice on order detail. Refresh the
            // decision from this live read instead of waiting for an order
            // stream that may not update MarketplaceInvoiceObservedAt.
            package.MarketplaceInvoiceStatus = MarketplaceInvoiceStatePolicy.FromRemote(liveReadback.Value!.RawStatus);
            package.MarketplaceInvoiceRawStatus = liveReadback.Value.RawStatus;
            var readAt = timeProvider.GetUtcNow();
            MarketplaceInvoiceReferenceHistoryRecorder.RecordPreviousReferences(
                db, package, liveReadback.Value.VerifiedInvoiceNumber, liveReadback.Value.VerifiedInvoiceLink,
                readAt, "DELIVERY_RECOVERY_READBACK");
            package.MarketplaceInvoiceNumber = liveReadback.Value.VerifiedInvoiceNumber;
            package.MarketplaceInvoiceUrl = liveReadback.Value.VerifiedInvoiceLink;
            package.MarketplaceInvoiceObservedAt = readAt;
            package.UpdatedAt = readAt;
            package.BumpVersion();

            // The package was read empty right before the link was sent and Hepsiburada accepted the request, so an
            // invoice it shows afterwards is this one; its read shows only that an invoice exists, never its number,
            // which made every such delivery a "different invoice number" for manual review.
            if (InvoiceDeliveryRecoveryPolicy.ConfirmsAcceptedHepsiburadaAttemptReadback(
                    state.Status,
                    state.ErrorCode,
                    package.MarketplaceInvoiceStatus,
                    package.MarketplaceInvoiceObservedAt,
                    state.UpdatedAt))
            {
                var confirmedAt = timeProvider.GetUtcNow();
                AppendDeliveryHistory(state, "CONFIRMED", liveReadback.Value.ExternalReference ?? package.ExternalPackageId, null, confirmedAt);
                await SetInvoiceDeliveryOutcome(tenantId, invoice, cancellationToken, confirmedAt);
                await db.SaveChangesAsync(cancellationToken);
                return true;
            }
        }
        return null;
    }

    // What the package's invoice state says about an uncertain delivery: confirm it, send again, stop it refused or send it to review; null sends it again under the usual gates.
    private async Task<bool?> DecideUncertainDelivery(PackageDelivery run, CancellationToken cancellationToken)
    {
        var tenantId = run.TenantId;
        var oneTimeAuthorization = run.OneTimeAuthorization;
        var invoice = run.Invoice;
        var manualDeliveryRetry = run.ManualDeliveryRetry;
        var package = run.Package;
        var platformCode = run.PlatformCode;
        var state = run.State!;
        var recovery = InvoiceDeliveryRecoveryPolicy.Decide(
            package.MarketplaceInvoiceStatus,
            package.MarketplaceInvoiceNumber,
            invoice.InvoiceNumber,
            package.MarketplaceInvoiceObservedAt,
            state.UpdatedAt);
        switch (recovery)
        {
            case InvoiceDeliveryRecoveryAction.ConfirmDelivery:
                AppendDeliveryHistory(state, "CONFIRMED", state.ExternalReference ?? package.ExternalPackageId, null, timeProvider.GetUtcNow());
                await SetInvoiceDeliveryOutcome(tenantId, invoice, cancellationToken);
                await db.SaveChangesAsync(cancellationToken);
                return true;
            case InvoiceDeliveryRecoveryAction.RetryDelivery when oneTimeAuthorization is null:
                if (!manualDeliveryRetry && InvoiceDeliveryRecoveryPolicy.ShouldStopAfterRemoteFailures(
                    platformCode,
                    await db.MarketplaceDeliveries.AsNoTracking().CountAsync(
                        attempt => attempt.TenantId == tenantId
                            && attempt.InvoiceId == invoice.Id
                            && attempt.PackageId == package.Id
                            && attempt.ErrorCode == "HEPSIBURADA_REMOTE_ERROR",
                        cancellationToken)))
                {
                    const string errorCode = "HEPSIBURADA_INVOICE_DELIVERY_REPEATED_500";
                    AppendDeliveryHistory(state, "FAILED", state.ExternalReference, errorCode, timeProvider.GetUtcNow());
                    InvoiceStatusTransition.Move(invoice, InvoiceStatus.ManualReview, errorCode);
                    invoice.UpdatedAt = timeProvider.GetUtcNow();
                    invoice.BumpVersion();
                    await db.SaveChangesAsync(cancellationToken);
                    throw new JobProcessingException(JobExecutionResult.ManualReview(
                        errorCode,
                        "Hepsiburada faturayı üç veya daha fazla kez HTTP 500 ile reddetti. Siparişte fatura görünmediği doğrudan doğrulandı; yeni otomatik gönderim durduruldu."));
                }
                AppendDeliveryHistory(state, "RETRYABLE_FAILURE", state.ExternalReference, "REMOTE_NOT_INVOICED", timeProvider.GetUtcNow());
                InvoiceStatusTransition.Move(invoice, InvoiceStatus.MarketplacePending, null);
                invoice.UpdatedAt = timeProvider.GetUtcNow();
                invoice.BumpVersion();
                await db.SaveChangesAsync(cancellationToken);
                break;
            case InvoiceDeliveryRecoveryAction.RetryDelivery:
                throw new JobProcessingException(JobExecutionResult.ManualReview("ONE_TIME_INVOICE_DELIVERY_ALREADY_ATTEMPTED", "Tek seferlik gönderim belirsiz sonuçlandı; uzlaştırma yeni dış gönderim izni olmadan ikinci kez çalıştırılmadı."));
            case InvoiceDeliveryRecoveryAction.StopRejected:
                AppendDeliveryHistory(state, "FAILED", state.ExternalReference, "REMOTE_INVOICE_REJECTED", timeProvider.GetUtcNow());
                InvoiceStatusTransition.Move(invoice, InvoiceStatus.MarketplaceFailed, "REMOTE_INVOICE_REJECTED");
                invoice.UpdatedAt = timeProvider.GetUtcNow();
                invoice.BumpVersion();
                await db.SaveChangesAsync(cancellationToken);
                throw new JobProcessingException(JobExecutionResult.Blocked("REMOTE_INVOICE_REJECTED", "Pazaryeri bu fatura bağlantısını reddetti; yeniden gönderim yapılmadı."));
            case InvoiceDeliveryRecoveryAction.ManualReview:
                InvoiceStatusTransition.SetErrorCode(invoice, "REMOTE_INVOICE_NUMBER_MISMATCH");
                invoice.UpdatedAt = timeProvider.GetUtcNow();
                invoice.BumpVersion();
                await db.SaveChangesAsync(cancellationToken);
                throw new JobProcessingException(JobExecutionResult.ManualReview("REMOTE_INVOICE_NUMBER_MISMATCH", "Pazaryerinde başka bir fatura numarası görünüyor; kayıt tamamlanmadan önce incelenmeli."));
            default:
                throw new JobProcessingException(JobExecutionResult.Retry("DELIVERY_RESULT_UNKNOWN", "Belirsiz fatura gönderiminden sonra siparişin güncel fatura durumu bekleniyor; yeni dış istek yapılmadı.",
                    TimeSpan.FromMinutes(2), state.ExternalIdempotencyKey));
        }
        return null;
    }

    // A package the seller marked as holding an uploaded invoice gets no link.
    private async Task RefuseManuallyUploadedInvoice(PackageDelivery run, CancellationToken cancellationToken)
    {
        var invoice = run.Invoice;
        var package = run.Package;
        // A package the seller marked as holding an uploaded invoice gets no link: on Pazarama a new link replaces the
        // seller's own upload, and no marketplace read can tell that the order already holds one.
        if (MarketplaceInvoiceStatePolicy.IsManuallyUploaded(package.ManualInvoiceStatus))
        {
            InvoiceStatusTransition.Move(invoice, InvoiceStatus.ManualReview, "PLATFORM_INVOICE_ALREADY_PRESENT");
            invoice.UpdatedAt = timeProvider.GetUtcNow();
            invoice.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);
            throw new JobProcessingException(JobExecutionResult.ManualReview(invoice.LastErrorCode!,
                "Sipariş fatura yüklendi olarak işaretlenmiş. Üzerine yazılmadı ve yeni belge gönderilmedi."));
        }
    }

    // The read of the marketplace right before the write; a failed read stops the delivery with its reason.
    private async Task<AdapterResult<InvoiceDeliveryStatus>> ReadMarketplaceBeforeDelivery(PackageDelivery run, CancellationToken cancellationToken)
    {
        var tenantId = run.TenantId;
        var correlationId = run.CorrelationId;
        var invoice = run.Invoice;
        var package = run.Package;
        var order = run.Order;
        // Each delivery is gated by a fresh read immediately before the write.
        // A previous precheck (including the one before fiscal submission) is
        // not sufficient because the marketplace may have changed meanwhile.
        var beforeDelivery = await marketplace.QueryDeliveryAsync(
            Context(tenantId, package.ConnectionId, correlationId, $"delivery-precheck:{invoice.Id:N}:{package.Id:N}", IntegrationOperation.Automatic),
            new(package.ExternalPackageId, order?.OrderNumber, InvoiceJobReadRules.ShopifyOrderGid(order?.ExternalOrderId), Lookup: InvoiceJobReadRules.LookupFor(order?.OrderedAt, order?.LastRemoteModifiedAt, order?.StoreFrontCode, package)),
            cancellationToken);
        if (!beforeDelivery.IsSuccess)
        {
            // Hepsiburada left the invoice information out on some lines of the order: whether the package already holds
            // an invoice is unknown, so no link is sent and the invoice waits for the owner with the reason.
            if (beforeDelivery.Error!.Code == HepsiburadaInvoiceInfoPolicy.LineInvoiceInfoMissingCode)
            {
                InvoiceStatusTransition.Move(invoice, InvoiceStatus.ManualReview, HepsiburadaInvoiceInfoPolicy.LineInvoiceInfoMissingCode);
                invoice.UpdatedAt = timeProvider.GetUtcNow();
                invoice.BumpVersion();
                await db.SaveChangesAsync(cancellationToken);
                throw new JobProcessingException(JobExecutionResult.ManualReview(HepsiburadaInvoiceInfoPolicy.LineInvoiceInfoMissingCode, HepsiburadaInvoiceInfoPolicy.Message));
            }
            InvoiceStatusTransition.Move(invoice, InvoiceStatus.MarketplacePending, "MARKETPLACE_INVOICE_PRECHECK_FAILED");
            invoice.UpdatedAt = timeProvider.GetUtcNow();
            invoice.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);
            throw JobProcessingException.FromAdapter(beforeDelivery.Error!);
        }
        return beforeDelivery;
    }

    // What the read says: an invoice shown (this one: confirmed; another one or no clear status: review) or an explicit "not invoiced", which lets the delivery go on.
    private async Task<bool?> JudgeMarketplaceBeforeDelivery(PackageDelivery run, AdapterResult<InvoiceDeliveryStatus> beforeDelivery, CancellationToken cancellationToken)
    {
        var tenantId = run.TenantId;
        var invoice = run.Invoice;
        var package = run.Package;
        var platformCode = run.PlatformCode;
        var state = run.State;
        var permanentUrl = run.PermanentUrl;
        var latestMarketplaceInvoice = beforeDelivery.Value!;
        var observedAt = timeProvider.GetUtcNow();
        var unverified = MarketplaceInvoiceStatePolicy.IsUnverified(latestMarketplaceInvoice.RawStatus);
        // The seller reopened the package after a cancelled invoice (n11, Pazarama, PTT AVM): the invoice it shows is
        // that cancelled one's link, which this delivery replaces.
        var reopened = MarketplaceInvoiceReopen.Overrides(package, await MarketplaceInvoiceReopen.ReopenedPackageIdsAsync(db, tenantId, [package.Id], cancellationToken));
        if (unverified)
        {
            // n11 / PTT AVM cannot show a seller-panel invoice: the package keeps its state, and a link is sent only
            // while nothing local (an observed invoice or a hand-set "uploaded") says the order already holds one.
            if (MarketplaceInvoiceStatePolicy.UnverifiedReadShowsInvoice(package.MarketplaceInvoiceStatus, package.ManualInvoiceStatus) && !reopened)
            {
                InvoiceStatusTransition.Move(invoice, InvoiceStatus.ManualReview, "PLATFORM_INVOICE_ALREADY_PRESENT");
                invoice.UpdatedAt = observedAt;
                invoice.BumpVersion();
                await db.SaveChangesAsync(cancellationToken);
                throw new JobProcessingException(JobExecutionResult.ManualReview(invoice.LastErrorCode!,
                    "Siparişte pazaryeri faturası var veya fatura yüklendi olarak işaretlenmiş. Üzerine yazılmadı ve yeni belge gönderilmedi."));
            }
        }
        else
        {
            var explicitlyNotInvoiced = MarketplaceInvoiceStatePolicy.FromRemote(
                latestMarketplaceInvoice.RawStatus,
                invoiceNumber: latestMarketplaceInvoice.VerifiedInvoiceNumber,
                invoiceUrl: latestMarketplaceInvoice.VerifiedInvoiceLink) == MarketplaceInvoiceStatus.NotInvoiced;
            package.MarketplaceInvoiceRawStatus = latestMarketplaceInvoice.RawStatus;
            package.MarketplaceInvoiceStatus = MarketplaceInvoiceStatePolicy.FromRemote(
                latestMarketplaceInvoice.RawStatus,
                invoiceNumber: latestMarketplaceInvoice.VerifiedInvoiceNumber,
                invoiceUrl: latestMarketplaceInvoice.VerifiedInvoiceLink);
            var latestReferences = explicitlyNotInvoiced
                ? (InvoiceNumber: (string?)null, InvoiceUrl: (string?)null)
                : MarketplaceInvoiceStatePolicy.MergeReferences(
                    package.MarketplaceInvoiceNumber,
                    package.MarketplaceInvoiceUrl,
                    latestMarketplaceInvoice.VerifiedInvoiceNumber,
                    latestMarketplaceInvoice.VerifiedInvoiceLink,
                    latestMarketplaceInvoice.ReferencesAreAuthoritative);
            MarketplaceInvoiceReferenceHistoryRecorder.RecordPreviousReferences(
                db, package, latestReferences.InvoiceNumber, latestReferences.InvoiceUrl, observedAt, "DELIVERY_PRECHECK");
            package.MarketplaceInvoiceNumber = latestReferences.InvoiceNumber;
            package.MarketplaceInvoiceUrl = latestReferences.InvoiceUrl;
            package.MarketplaceInvoiceObservedAt = observedAt;
            package.UpdatedAt = observedAt;
            package.BumpVersion();

            if (!explicitlyNotInvoiced)
            {
                // Any link the panel stored for this invoice is its own: E-Faturam's URL or the panel link, whichever
                // an earlier delivery (or the seller) put there.
                if (InvoiceJobReadRules.HasExactDeliveryProof(latestMarketplaceInvoice, invoice.InvoiceNumber, await InvoiceDeliveredLinks.OwnAsync(db, tenantId, invoice.Id, cancellationToken)))
                {
                    state ??= new MarketplaceDeliveryState
                    {
                        Id = Guid.CreateVersion7(),
                        TenantId = tenantId,
                        InvoiceId = invoice.Id,
                        ConnectionId = package.ConnectionId,
                        PackageId = package.Id,
                        AttemptNumber = 0,
                        ExternalIdempotencyKey = $"delivery:{invoice.Id:N}:{package.Id:N}",
                        RequestHash = InvoiceJobReadRules.Hash($"remote-proof:{invoice.Id:N}:{package.Id:N}:{invoice.InvoiceNumber}:{permanentUrl}"),
                        DeliveryType = "LINK",
                        Status = "UNKNOWN",
                        ExternalReference = package.ExternalPackageId,
                        CreatedAt = observedAt,
                        UpdatedAt = observedAt,
                        Version = 1
                    };
                    if (db.Entry(state).State == EntityState.Detached) db.MarketplaceDeliveryStates.Add(state);
                    AppendDeliveryHistory(state, "CONFIRMED", latestMarketplaceInvoice.ExternalReference, null, observedAt);
                    await SetInvoiceDeliveryOutcome(tenantId, invoice, cancellationToken, observedAt);
                    await db.SaveChangesAsync(cancellationToken);
                    return true;
                }

                var presentButDifferent = package.MarketplaceInvoiceStatus is MarketplaceInvoiceStatus.Invoiced or MarketplaceInvoiceStatus.Received;
                // The invoice shown is the cancelled one's link on a reopened package. PTT AVM's read (IsInvoice per line)
                // cannot tell a second link from the first and its answer to one is not documented, so the seller puts
                // the new link in place in the seller panel; nothing is sent.
                if (reopened && presentButDifferent && !MarketplaceInvoiceReopenPolicy.ApiReplacesLink(platformCode))
                {
                    InvoiceStatusTransition.Move(invoice, InvoiceStatus.ManualReview, MarketplaceInvoiceReopenPolicy.PttAvmManualReplacementCode);
                    invoice.UpdatedAt = observedAt;
                    invoice.BumpVersion();
                    await db.SaveChangesAsync(cancellationToken);
                    throw new JobProcessingException(JobExecutionResult.ManualReview(invoice.LastErrorCode!, MarketplaceInvoiceReopenPolicy.PttAvmManualReplacementMessage));
                }
                InvoiceStatusTransition.Move(invoice, InvoiceStatus.ManualReview, presentButDifferent ? "PLATFORM_INVOICE_ALREADY_PRESENT" : "PLATFORM_INVOICE_STATUS_NOT_CLEAR");
                invoice.UpdatedAt = observedAt;
                invoice.BumpVersion();
                await db.SaveChangesAsync(cancellationToken);
                throw new JobProcessingException(JobExecutionResult.ManualReview(invoice.LastErrorCode!,
                    presentButDifferent
                        ? "Pazaryerinde mevcut fatura veya farklı bir belge bulundu. Üzerine yazılmadı ve yeni belge gönderilmedi."
                        : "Pazaryeri açık bir 'fatura yok' cevabı vermedi. Güvenli iletim için işlem durduruldu."));
            }
        }
        run.State = state;
        return null;
    }

    // The saved package read, E-Faturam's URL missing or unusable (nothing is sent, the panel link is not put in its place) and the https link itself.
    private async Task<bool?> CheckLinkToSend(PackageDelivery run, CancellationToken cancellationToken)
    {
        var invoice = run.Invoice;
        var platformCode = run.PlatformCode;
        var permanentUrl = run.PermanentUrl;
        var providerLinkChosen = run.ProviderLinkChosen;
        await db.SaveChangesAsync(cancellationToken);

        // E-Faturam's URL missing or unusable: nothing is sent and the panel link is not put in its place. The invoice
        // shows why and the owner's Tekrar Gönder (or the Panel setting) sends it again.
        if (providerLinkChosen && MarketplaceInvoiceLinkPolicy.ProviderLinkRejection(platformCode, permanentUrl) is { } rejection)
        {
            if (InvoiceDeliveryGuardPolicy.BackgroundMayMove(invoice.Status, InvoiceStatus.MarketplaceFailed)) InvoiceStatusTransition.SetStatus(invoice, InvoiceStatus.MarketplaceFailed);
            InvoiceStatusTransition.SetErrorCode(invoice, rejection.Code);
            invoice.UpdatedAt = timeProvider.GetUtcNow();
            invoice.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);
            throw new JobProcessingException(JobExecutionResult.Blocked(rejection.Code, rejection.Message));
        }
        if (string.IsNullOrWhiteSpace(permanentUrl) || !Uri.TryCreate(permanentUrl, UriKind.Absolute, out var link) || link.Scheme != Uri.UriSchemeHttps) return false;
        run.Link = link;
        return null;
    }

    // The body the marketplace gets: the package, the link, the invoice's number and date and what each marketplace attaches the link to.
    private async Task BuildDeliveryPayload(PackageDelivery run, CancellationToken cancellationToken)
    {
        var tenantId = run.TenantId;
        var invoice = run.Invoice;
        var package = run.Package;
        var order = run.Order;
        var platformCode = run.PlatformCode;
        var permanentDocument = run.PermanentDocument;
        var link = run.Link;
        var deliveryPayload = new Dictionary<string, object?>
        {
            ["shipmentPackageId"] = package.ExternalPackageId,
            ["invoiceLink"] = link.AbsoluteUri,
            ["invoiceDateTime"] = invoice.IssuedAt?.ToUnixTimeMilliseconds(),
            ["invoiceNumber"] = invoice.InvoiceNumber,
            ["micro"] = order is not null && InvoiceJobReadRules.NeedsMicroExportInvoiceFields(platformCode, order.StoreFrontCode, order.CustomerSnapshotJson)
        };
        if (string.Equals(platformCode, PlatformCodes.Hepsiburada, StringComparison.OrdinalIgnoreCase))
        {
            deliveryPayload["arrangementDate"] = invoice.IssuedAt?.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
            deliveryPayload["contentType"] = permanentDocument?.MimeType;
            deliveryPayload["orderNumber"] = order?.OrderNumber;
        }
        if (string.Equals(platformCode, PlatformCodes.Shopify, StringComparison.OrdinalIgnoreCase))
            deliveryPayload["shopifyOrderId"] = InvoiceJobReadRules.ShopifyOrderGid(order?.ExternalOrderId);
        if (string.Equals(platformCode, PlatformCodes.N11, StringComparison.OrdinalIgnoreCase))
            deliveryPayload["orderNumber"] = order?.OrderNumber;
        // Pazarama attaches the link to the order by its GUID, which the order snapshot keeps.
        if (string.Equals(platformCode, PlatformCodes.Pazarama, StringComparison.OrdinalIgnoreCase))
        {
            deliveryPayload["orderNumber"] = order?.OrderNumber;
            deliveryPayload["pazaramaOrderId"] = InvoiceJobReadRules.PazaramaOrderId(order?.CustomerSnapshotJson);
        }
        // PTT AVM attaches the invoice to order lines: the LineItemId of every line not cancelled.
        if (string.Equals(platformCode, PlatformCodes.PttAvm, StringComparison.OrdinalIgnoreCase))
        {
            deliveryPayload["orderNumber"] = order?.OrderNumber;
            deliveryPayload["lineItemIds"] = await db.OrderLines.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.OrderId == package.OrderId && x.OrderedQuantity > x.CancelledQuantity)
                .OrderBy(x => x.ExternalLineId)
                .Select(x => x.ExternalLineId)
                .ToListAsync(cancellationToken);
        }
        var payload = JsonSerializer.Serialize(deliveryPayload);
        run.Payload = payload;
    }

    // The delivery is keyed by its identity; a record under another identity stops the delivery in review unless the owner sent it again or the record was revoked.
    private async Task AdoptDeliveryIdentity(PackageDelivery run, CancellationToken cancellationToken)
    {
        var oneTimeAuthorization = run.OneTimeAuthorization;
        var invoice = run.Invoice;
        var ownerRetryAfterIdentityChange = run.OwnerRetryAfterIdentityChange;
        var package = run.Package;
        var order = run.Order;
        var state = run.State;
        var payload = run.Payload;
        // The delivery is keyed by its identity (invoice, package, invoice number), not by its payload: the latest document
        // link, the customer snapshot and the package's current lines change between attempts of the same delivery, and a
        // payload hash turned every such retry into DELIVERY_RETRY_PAYLOAD_CHANGED.
        var requestHash = InvoiceJobReadRules.Hash(InvoiceMarketplaceRetryPolicy.DeliveryIdentity(invoice.Id, package.ExternalPackageId, invoice.InvoiceNumber));
        if (state is not null && !string.Equals(state.RequestHash, requestHash, StringComparison.Ordinal))
        {
            // A state written before the identity key holds its payload's hash: the same payload is the same delivery.
            var legacySamePayload = string.Equals(state.RequestHash, InvoiceJobReadRules.Hash(payload), StringComparison.Ordinal);
            // REVOKED means a read-back proved the platform does not hold the invoice, so sending again cannot duplicate it.
            var adopt = legacySamePayload
                || state.Status == "REVOKED"
                || ownerRetryAfterIdentityChange
                || state.Status == "FAILED" && oneTimeAuthorization is not null
                    && OneTimeInvoiceDeliveryPolicy.IsAuthorizedStageDocument(order?.OrderNumber, invoice.Id);
            if (!adopt)
            {
                // Another invoice number or package is on record for this delivery. Nothing is sent; the invoice shows
                // the stop (it no longer waits silently) and only the owner's "Tekrar Dene" sends it under the new identity.
                InvoiceStatusTransition.Move(invoice, InvoiceStatus.ManualReview, InvoiceMarketplaceRetryPolicy.DeliveryIdentityChanged);
                invoice.UpdatedAt = timeProvider.GetUtcNow();
                invoice.BumpVersion();
                await db.SaveChangesAsync(cancellationToken);
                throw new JobProcessingException(JobExecutionResult.ManualReview(InvoiceMarketplaceRetryPolicy.DeliveryIdentityChanged,
                    "Bu paket için daha önce başka bir fatura numarası veya paketle teslim kaydı var; fatura bağlantısı gönderilmedi. Pazaryeri panelinde kontrol edip faturadan Tekrar Dene ile gönderebilirsiniz."));
            }
            state.RequestHash = requestHash;
            state.UpdatedAt = timeProvider.GetUtcNow();
            await db.SaveChangesAsync(cancellationToken);
        }
        run.RequestHash = requestHash;
    }

    // The provider's and the marketplace's environments must match (a STAGE invoice never goes to a PRODUCTION order).
    private async Task CheckDeliveryEnvironments(PackageDelivery run, CancellationToken cancellationToken)
    {
        var tenantId = run.TenantId;
        var oneTimeAuthorization = run.OneTimeAuthorization;
        var invoice = run.Invoice;
        var package = run.Package;
        var order = run.Order;
        var environments = await db.PlatformConnections.AsNoTracking()
            .Where(connection => connection.TenantId == tenantId && (connection.Id == invoice.ProviderConnectionId || connection.Id == package.ConnectionId))
            .Select(connection => new { connection.Id, connection.Environment })
            .ToDictionaryAsync(connection => connection.Id, connection => connection.Environment, cancellationToken);
        environments.TryGetValue(invoice.ProviderConnectionId, out var providerEnvironment);
        environments.TryGetValue(package.ConnectionId, out var marketplaceEnvironment);
        if (!InvoiceDeliveryEnvironmentPolicy.IsCompatible(providerEnvironment, marketplaceEnvironment)
            && !(oneTimeAuthorization is not null
                && providerEnvironment == "STAGE" && marketplaceEnvironment == "PRODUCTION"
                && OneTimeInvoiceDeliveryPolicy.IsAuthorizedStageDocument(order?.OrderNumber, invoice.Id)))
        {
            InvoiceStatusTransition.Move(invoice, InvoiceStatus.ManualReview, InvoiceDeliveryEnvironmentPolicy.MismatchErrorCode);
            invoice.UpdatedAt = timeProvider.GetUtcNow();
            invoice.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);
            throw new JobProcessingException(JobExecutionResult.Blocked(
                InvoiceDeliveryEnvironmentPolicy.MismatchErrorCode,
                InvoiceDeliveryEnvironmentPolicy.DescribeMismatch(providerEnvironment, marketplaceEnvironment)));
        }
    }

    // The STARTED record, saved before anything is sent, with the link this delivery sends.
    private async Task StartDeliveryRecord(PackageDelivery run, CancellationToken cancellationToken)
    {
        var tenantId = run.TenantId;
        var invoice = run.Invoice;
        var package = run.Package;
        var state = run.State;
        var link = run.Link;
        var requestHash = run.RequestHash;
        var now = timeProvider.GetUtcNow();
        if (state is null)
        {
            state = new MarketplaceDeliveryState
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                InvoiceId = invoice.Id,
                ConnectionId = package.ConnectionId,
                PackageId = package.Id,
                ExternalIdempotencyKey = $"delivery:{invoice.Id:N}:{package.Id:N}",
                RequestHash = requestHash,
                DeliveryType = "LINK",
                Status = "STARTED",
                CreatedAt = now,
                UpdatedAt = now
            };
            db.MarketplaceDeliveryStates.Add(state);
        }

        // The link this delivery sends, kept with it: a resend, the confirmation and the Hepsiburada exchange re-send use
        // exactly this link whatever the setting says later.
        state.InvoiceLink = link.AbsoluteUri;
        var stateIsNew = db.Entry(state).State == EntityState.Added;
        var (statusBefore, errorBefore) = (state.Status, state.ErrorCode);
        AppendDeliveryHistory(state, "STARTED", null, null, now);
        await db.SaveChangesAsync(cancellationToken);
        run.State = state;
        run.StateIsNew = stateIsNew;
        run.StatusBefore = statusBefore;
        run.ErrorBefore = errorBefore;
    }

    // The invoice is read again once the STARTED record is saved; a cancellation that began meanwhile stops the send and the record goes back to what it was.
    private async Task CheckInvoiceStillDeliverable(PackageDelivery run, CancellationToken cancellationToken)
    {
        var tenantId = run.TenantId;
        var invoice = run.Invoice;
        var state = run.State!;
        var stateIsNew = run.StateIsNew;
        var statusBefore = run.StatusBefore;
        var errorBefore = run.ErrorBefore;
        // Scan 2 Dec 2026, SF-3: the invoice was checked from the row this job loaded at its start. The owner may have
        // asked to cancel it since; the cancellation marks the links to remove from the delivery records it finds. Read
        // after the STARTED record is saved, the invoice either still allows the delivery (and a cancellation from now
        // on finds STARTED and marks it) or no longer does, and nothing is sent: the record goes back to what it was.
        var currentStatus = await db.Invoices.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Id == invoice.Id)
            .Select(x => x.Status)
            .SingleAsync(cancellationToken);
        if (InvoiceDeliveryGuardPolicy.InvoiceBlocksDelivery(currentStatus))
        {
            if (stateIsNew) AppendDeliveryHistory(state, "FAILED", null, InvoiceDeliveryGuardPolicy.InvoiceNotDeliverableCode, timeProvider.GetUtcNow());
            else AppendDeliveryHistory(state, statusBefore, null, errorBefore, timeProvider.GetUtcNow());
            await db.SaveChangesAsync(CancellationToken.None);
            throw new JobProcessingException(JobExecutionResult.Blocked(InvoiceDeliveryGuardPolicy.InvoiceNotDeliverableCode,
                "Fatura bu iş çalışırken iptal sürecine girdi veya artık gönderilemez; pazaryerine fatura linki gönderilmedi."));
        }
    }

    // The send itself; a timeout, a cancellation or any other exception leaves the record UNKNOWN.
    private async Task<AdapterResult<InvoiceDeliveryResult>> SendDeliveryLink(PackageDelivery run, CancellationToken cancellationToken)
    {
        var tenantId = run.TenantId;
        var correlationId = run.CorrelationId;
        var oneTimeAuthorization = run.OneTimeAuthorization;
        var package = run.Package;
        var order = run.Order;
        var state = run.State!;
        var payload = run.Payload;
        AdapterResult<InvoiceDeliveryResult> result;
        try
        {
            var context = Context(tenantId, package.ConnectionId, correlationId, state.ExternalIdempotencyKey,
                oneTimeAuthorization is null ? IntegrationOperation.Automatic : IntegrationOperation.Manual) with
            {
                IsAutomaticInvoiceMarketplaceDelivery = oneTimeAuthorization is null
            };
            if (oneTimeAuthorization is not null)
                context = context with
                {
                    IsOneTimeInvoiceDeliveryAuthorized = true,
                    OneTimeInvoiceDeliveryOrderNumber = oneTimeAuthorization.OrderNumber
                };
            result = await marketplace.DeliverAsync(context, new(package.ExternalPackageId, state.DeliveryType, payload, state.RequestHash, order?.StoreFrontCode), cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            AppendDeliveryHistory(state, "UNKNOWN", null, "DELIVERY_TIMEOUT", timeProvider.GetUtcNow());
            await db.SaveChangesAsync(CancellationToken.None);
            throw new JobProcessingException(JobExecutionResult.ManualReview("DELIVERY_TIMEOUT", "Fatura bağlantısı isteği zaman aşımına uğradı; aynı dış işlem anahtarıyla uzlaştırma yapılmadan yeniden gönderilmedi.", state.ExternalIdempotencyKey));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            AppendDeliveryHistory(state, "UNKNOWN", null, "DELIVERY_CANCELLED", timeProvider.GetUtcNow());
            await db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
        catch (Exception)
        {
            AppendDeliveryHistory(state, "UNKNOWN", null, "DELIVERY_RESULT_UNKNOWN", timeProvider.GetUtcNow());
            await db.SaveChangesAsync(CancellationToken.None);
            throw new JobProcessingException(JobExecutionResult.ManualReview("DELIVERY_RESULT_UNKNOWN", "Fatura bağlantısı sonucu kesinleşmedi; aynı dış işlem körlemesine tekrarlanmadı."));
        }
        return result;
    }

    // The invoice is read once more after the send: a cancellation that began or ended while the link was on its way marks the link for removal.
    private async Task CheckInvoiceAfterSend(PackageDelivery run, AdapterResult<InvoiceDeliveryResult> result, CancellationToken cancellationToken)
    {
        var tenantId = run.TenantId;
        var invoice = run.Invoice;
        var state = run.State!;
        // Review of 2 Dec 2026 (SF-3): the owner's cancellation may have begun, or even ended, while the link was on its
        // way; its link-removal pass may have looked at the delivery records before this one was saved. The send's outcome
        // is kept on this record alone (the invoice row is the cancellation's now) and, when the cancellation already
        // ended, this record is marked for link removal here, with its notice. A pending one marks it when it ends.
        var statusAfterSend = await db.Invoices.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Id == invoice.Id)
            .Select(x => x.Status)
            .SingleAsync(CancellationToken.None);
        if (InvoiceDeliveryGuardPolicy.InvoiceBlocksDelivery(statusAfterSend))
        {
            var refused = !result.IsSuccess && InvoiceDeliveryFailurePolicy.Classify(result.Error!.Class) != InvoiceDeliveryFailureDisposition.Unknown;
            AppendDeliveryHistory(state, result.IsSuccess ? "SUBMITTED" : refused ? "FAILED" : "UNKNOWN", result.Value?.ExternalReference, result.Error?.Code, timeProvider.GetUtcNow());
            await db.SaveChangesAsync(CancellationToken.None);
            if (statusAfterSend is InvoiceStatus.Cancelled or InvoiceStatus.CancelledLocal && !refused)
            {
                await InvoiceAdjustmentTracking.MarkLinkRevocationRequiredAsync(db, invoice, timeProvider.GetUtcNow(), CancellationToken.None);
                await db.SaveChangesAsync(CancellationToken.None);
            }
            throw new JobProcessingException(JobExecutionResult.Blocked(InvoiceDeliveryGuardPolicy.InvoiceNotDeliverableCode,
                "Fatura bağlantısı gönderilirken fatura iptal sürecine girdi; bağlantı pazaryerinde kaldıysa kaldırılması için işaretlendi."));
        }
    }

    // A refused or unclear send: uncertain, refused once for the one-time delivery, retryable or final.
    private async Task SettleSendFailure(PackageDelivery run, AdapterResult<InvoiceDeliveryResult> result, CancellationToken cancellationToken)
    {
        var oneTimeAuthorization = run.OneTimeAuthorization;
        var invoice = run.Invoice;
        var platformCode = run.PlatformCode;
        var state = run.State!;
        if (!result.IsSuccess)
        {
            var disposition = InvoiceDeliveryFailurePolicy.Classify(result.Error!.Class);
            if (disposition == InvoiceDeliveryFailureDisposition.Unknown)
            {
                AppendDeliveryHistory(state, "UNKNOWN", result.Value?.ExternalReference, result.Error.Code, timeProvider.GetUtcNow());
                InvoiceStatusTransition.Move(invoice, InvoiceStatus.MarketplacePending, result.Error.Code);
                invoice.UpdatedAt = timeProvider.GetUtcNow();
                invoice.BumpVersion();
                await db.SaveChangesAsync(CancellationToken.None);
                if (oneTimeAuthorization is not null)
                    throw new JobProcessingException(JobExecutionResult.ManualReview("DELIVERY_RESULT_UNKNOWN", "Tek seferlik fatura gönderiminin sonucu kesinleşmedi; aynı dış işlem körlemesine tekrarlanmadı.",
                        result.Error.RemoteRequestId ?? state.ExternalIdempotencyKey));
                // n11, Pazarama, PTT AVM: the uncertain delivery goes to the automatic retry schedule (report item 11);
                // the five-minute recovery brings it back to SettleUncertainDeliveryAsync when it is due.
                // With its resends used up or the invoice past the 14-day window, no automatic try follows: the recovery
                // puts the invoice in review (scan 2 Dec 2026, SF-6), and the note says so.
                if (InvoiceDeliveryAutoRetryPolicy.RetriesUncertainDelivery(platformCode))
                    throw new JobProcessingException(InvoiceDeliveryAutoRetryPolicy.UncertainResendDue(invoice.DeliveryRetryAttempts, state.UpdatedAt, invoice.IssuedAt ?? invoice.CreatedAt, state.UpdatedAt) ==
                        InvoiceDeliveryAutoRetryPolicy.UncertainResend.Exhausted
                        ? JobExecutionResult.SuccessWithNote(InvoiceDeliveryAutoRetryPolicy.UncertainResendExhaustedCode,
                            "Fatura linkinin pazaryerine ulaşıp ulaşmadığı belirsiz; otomatik deneme hakkı veya süresi bittiği için yeniden gönderilmeyecek, fatura incelemeye alınacak. Pazaryeri panelini kontrol edip Tekrar Gönder ile" +
                                " gönderebilirsiniz.")
                        : JobExecutionResult.SuccessWithNote(InvoiceDeliveryAutoRetryPolicy.UncertainResendScheduledCode,
                            "Fatura linkinin pazaryerine ulaşıp ulaşmadığı belirsiz; otomatik tekrar deneme takvimine alındı."));
                throw new JobProcessingException(JobExecutionResult.Retry("DELIVERY_RESULT_UNKNOWN", "Pazaryerindeki fatura durumu okunana kadar yeniden denenecek; her denemeden önce sipariş durumu doğrulanır.",
                    TimeSpan.FromMinutes(2), result.Error.RemoteRequestId ?? state.ExternalIdempotencyKey));
            }

            if (oneTimeAuthorization is not null && disposition == InvoiceDeliveryFailureDisposition.Retry)
            {
                AppendDeliveryHistory(state, "FAILED", result.Value?.ExternalReference, result.Error.Code, timeProvider.GetUtcNow());
                InvoiceStatusTransition.Move(invoice, InvoiceStatus.MarketplaceFailed, result.Error.Code);
                invoice.UpdatedAt = timeProvider.GetUtcNow();
                invoice.BumpVersion();
                await db.SaveChangesAsync(CancellationToken.None);
                throw new JobProcessingException(JobExecutionResult.Blocked("ONE_TIME_INVOICE_DELIVERY_FAILED", "Tek seferlik fatura iletimi reddedildi; ikinci bir dış istek otomatik olarak gönderilmedi."));
            }

            var status = disposition == InvoiceDeliveryFailureDisposition.Retry ? "RETRYABLE_FAILURE" : "FAILED";
            AppendDeliveryHistory(state, status, result.Value?.ExternalReference, result.Error.Code, timeProvider.GetUtcNow());
            InvoiceStatusTransition.Move(invoice, disposition == InvoiceDeliveryFailureDisposition.Retry ? InvoiceStatus.MarketplacePending : InvoiceStatus.MarketplaceFailed, result.Error.Code);
            invoice.UpdatedAt = timeProvider.GetUtcNow();
            invoice.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);
            throw JobProcessingException.FromAdapter(result.Error!);
        }
    }

    // The link was accepted: SUBMITTED, then the confirmation read.
    private async Task<bool> RecordSubmittedDelivery(PackageDelivery run, AdapterResult<InvoiceDeliveryResult> result, CancellationToken cancellationToken)
    {
        var tenantId = run.TenantId;
        var correlationId = run.CorrelationId;
        var invoice = run.Invoice;
        var package = run.Package;
        var state = run.State!;
        AppendDeliveryHistory(state, "SUBMITTED", result.Value?.ExternalReference, null, timeProvider.GetUtcNow());
        InvoiceStatusTransition.Move(invoice, InvoiceStatus.MarketplacePending, null);
        invoice.UpdatedAt = timeProvider.GetUtcNow();
        invoice.BumpVersion();
        await db.SaveChangesAsync(cancellationToken);
        return await ConfirmDelivery(tenantId, invoice, package, state, correlationId, cancellationToken, result.Value);
    }
}
