using System.Globalization;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

// The marketplace delivery job (INVOICE_MARKETPLACE_DELIVERY): sends an issued invoice's link to the marketplace of each of its
// packages, or (an exchange) the delivered link again. It WRITES to the marketplace. Moved out of InvoicingJobProcessor unchanged
// (slice I-f); DI builds it (AddInvoicingJobClasses) on the scope's context, marketplace port, clock, configuration and data
// protection. The delivery of one package was split on 10 Dec 2026 from one method into named steps over a PackageDelivery: a step
// answers null to let the delivery go on, or the value the method returns; the second half of the steps is InvoiceDeliverySend.
// A run that stops throws a JobProcessingException with its result, which the processor's ProcessAsync returns.
internal sealed class MarketplaceInvoiceDelivery(AppDbContext db, IInvoiceMarketplacePort marketplace, TimeProvider timeProvider, IConfiguration configuration,
    IDataProtectionProvider dataProtection, InvoiceDeliveryConfirmation confirmation, InvoiceDeliverySend send, OneTimeInvoiceDeliveryAuthority oneTimeAuthority)
{
    // Why the run's method answered false, and the note a run ended with, as in InvoicingJobProcessor; reset at the start of every RunAsync.
    private JobExecutionResult? rejection;
    private JobExecutionResult? finished;

    // One run of the job: what its method answered, with its named refusal or its own note, which the processor takes over.
    internal async Task<InvoiceDeliveryRun> RunAsync(Guid tenantId, Guid jobConnectionId, string payloadJson, string correlationId, CancellationToken cancellationToken)
    {
        rejection = null;
        finished = null;
        var succeeded = await Deliver(tenantId, jobConnectionId, payloadJson, correlationId, cancellationToken);
        return new(succeeded, rejection, finished);
    }

    private bool Rejected(string code, string summary)
    {
        rejection = JobExecutionResult.Blocked(code, summary);
        return false;
    }

    private bool Finished(string code, string summary)
    {
        finished = JobExecutionResult.SuccessWithNote(code, summary);
        return true;
    }

    private async Task<bool> Deliver(Guid tenantId, Guid jobConnectionId, string payloadJson, string correlationId, CancellationToken cancellationToken)
    {
        if (ReadExchangeResendClaimId(payloadJson) is { } exchangeClaimId)
            return await ResendForExchange(tenantId, jobConnectionId, exchangeClaimId, payloadJson, correlationId, cancellationToken);
        if (!OneTimeInvoiceDeliveryAuthority.TryReadOneTimeInvoiceDeliveryAuthorization(payloadJson, out var oneTimeAuthorization))
            return Rejected("INVOICE_DELIVERY_PAYLOAD_INVALID", "Fatura bağlantısı gönderim isteği okunamadı; pazaryerine gönderilmedi.");
        var invoice = await InvoiceJobLookups.FindInvoice(db, tenantId, payloadJson, cancellationToken);
        if (invoice is null) return Rejected("INVOICE_DELIVERY_INVOICE_NOT_FOUND", "Gönderilecek fatura bulunamadı; pazaryerine gönderilmedi.");
        var requestedPackageId = InvoiceJobReadRules.ReadPackageId(payloadJson);
        var packageIds = invoice.PackageId is { } legacyPackageId
            ? new[] { legacyPackageId }
            : requestedPackageId is { } selectedPackageId
                ? new[] { selectedPackageId }
                : await InvoiceDeliveryRecoveryRules.DeliveryTargetPackages(db, tenantId, invoice).Select(item => item.Id).ToArrayAsync(cancellationToken);
        if (packageIds.Length == 0 || oneTimeAuthorization is not null && packageIds.Length != 1)
            return Rejected("INVOICE_DELIVERY_NO_PACKAGE", "Faturanın gönderileceği paket bulunamadı; pazaryerine gönderilmedi.");

        foreach (var packageId in packageIds)
        {
            var succeeded = await DeliverSinglePackage(tenantId, jobConnectionId, packageId, payloadJson, correlationId, cancellationToken);
            // A package whose run finished with its own note (Finished) ends the job there, as a refusal does.
            if (!succeeded || finished is not null) return succeeded;
        }
        return true;
    }

    // The order's own status says it was cancelled as a whole (a partly cancelled order is not, and still delivers).
    private async Task<bool> OrderFullyCancelledAsync(Guid tenantId, Guid orderId, CancellationToken cancellationToken) =>
        !DashboardMetricPolicy.IsInvoiceEligibleOrder(await db.Orders.AsNoTracking()
            .Where(order => order.TenantId == tenantId && order.Id == orderId).Select(order => order.DerivedStatus).SingleOrDefaultAsync(cancellationToken)
            ?? string.Empty);

    private static Guid? ReadExchangeResendClaimId(string payloadJson)
    {
        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("exchangeResendClaimId", out var value)
                && value.ValueKind == JsonValueKind.String
                && Guid.TryParse(value.GetString(), out var claimId)
                ? claimId
                : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// Owner decision (6 Nov 2026, ExchangeInvoiceResendPolicy): a Hepsiburada claim closed as an exchange sends the SAME
    /// invoice link again to the package it was delivered to. No new invoice, no cancellation, no E-Faturam call; the
    /// invoice and its delivery record stay as they are. Everything is checked again here, since the claim, the invoice or
    /// the switches may have changed after the job was queued; a stop or a failure leaves a note for the owner.
    /// No STARTED record stands before the send, so a lost answer (timeout, 5xx, a killed worker) is sent again by the job's own retry
    /// (six attempts at most). On purpose (16 Dec 2026): it is the same PUT of the same link to the same package, as this re-send already
    /// is, and no read can tell whether it arrived (the package holds the invoice either way), so a record could only stop it for good.
    /// Hepsiburada's guide answers 409 for a package that already has an invoice ("Fatura Linki Gönderme"), which this one always is: a
    /// refusal is the answer to expect, it stops the job and leaves the note; whether the same link is taken again has not been seen on live.
    /// </summary>
    private async Task<bool> ResendForExchange(Guid tenantId, Guid jobConnectionId, Guid claimId, string payloadJson, string correlationId, CancellationToken cancellationToken)
    {
        var invoice = await InvoiceJobLookups.FindInvoice(db, tenantId, payloadJson, cancellationToken);
        var packageId = InvoiceJobReadRules.ReadPackageId(payloadJson);
        if (invoice is null || packageId is null) return false;
        var claim = await db.ReturnClaims.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == claimId, cancellationToken);
        var package = await db.ShipmentPackages.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == packageId && x.OrderId == invoice.OrderId, cancellationToken);
        if (claim is null || package is null || claim.OrderId != invoice.OrderId || package.ConnectionId != jobConnectionId || claim.ConnectionId != jobConnectionId) return false;
        var platformCode = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == package.ConnectionId).Select(x => x.PlatformCode).SingleOrDefaultAsync(cancellationToken);
        if (!string.Equals(platformCode, PlatformCodes.Hepsiburada, StringComparison.OrdinalIgnoreCase)) return false;
        var order = await db.Orders.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == invoice.OrderId).Select(x => new { x.OrderNumber, x.StoreFrontCode }).SingleOrDefaultAsync(cancellationToken);
        var issueKey = ExchangeInvoiceResendPolicy.IssueKey(claim.Id);
        var facts = $"sipariş {order?.OrderNumber}, fatura {invoice.InvoiceNumber}, paket {package.ExternalPackageId}";

        var panelApprovedWith = claim.ResolvedWith is null
            ? await db.ReturnDecisions.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.ClaimId == claim.Id && x.Action == "APPROVE" && x.Status == "SUCCEEDED")
                .OrderByDescending(x => x.CreatedAt).Select(x => x.ReasonCode).FirstOrDefaultAsync(cancellationToken)
            : null;
        if (!ExchangeInvoiceResendPolicy.ClosedAsExchange(claim.Status, claim.RawStatus, claim.ResolvedWith, panelApprovedWith))
            throw new JobProcessingException(JobExecutionResult.Blocked("HEPSIBURADA_EXCHANGE_NOT_CONFIRMED",
                $"Talep {claim.ExternalClaimId} artık değişimle kapanmış görünmüyor; fatura yeniden gönderilmedi ({facts})."));
        if (InvoiceDeliveryGuardPolicy.InvoiceBlocksDelivery(invoice.Status))
            throw new JobProcessingException(JobExecutionResult.Blocked(InvoiceDeliveryGuardPolicy.InvoiceNotDeliverableCode,
                $"Fatura iptal sürecinde, iptal edilmiş, reddedilmiş veya düzeltme bekliyor; Hepsiburada'ya yeniden gönderilmedi ({facts})."));
        if (await OrderFullyCancelledAsync(tenantId, invoice.OrderId, cancellationToken))
            throw new JobProcessingException(JobExecutionResult.Blocked(InvoiceDeliveryGuardPolicy.OrderCancelledCode,
                $"Sipariş iptal edildi; fatura Hepsiburada'ya yeniden gönderilmedi ({facts})."));
        var state = await db.MarketplaceDeliveryStates.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.InvoiceId == invoice.Id && x.PackageId == package.Id, cancellationToken);
        var document = await confirmation.LoadPermanentInvoiceDocumentAsync(tenantId, invoice.Id, cancellationToken);
        // The SAME link means the one this package's delivery carried (E-Faturam's URL or the panel link), never the one
        // the setting would choose today.
        var deliveredLink = state?.InvoiceLink ?? document?.PermanentUrl;
        if (state?.Status != "CONFIRMED" || string.IsNullOrWhiteSpace(invoice.InvoiceNumber) || document is null
            || !Uri.TryCreate(deliveredLink, UriKind.Absolute, out var link) || link.Scheme != Uri.UriSchemeHttps)
            throw new JobProcessingException(JobExecutionResult.Blocked("HEPSIBURADA_EXCHANGE_INVOICE_NOT_DELIVERED",
                $"Bu paketin faturası Hepsiburada'ya teslim edilmiş görünmüyor veya fatura bağlantısı yok; yeniden gönderilmedi ({facts})."));

        var now = timeProvider.GetUtcNow();
        if (!IntegrationRuntimePolicy.AllowsAutomaticInvoiceMarketplaceDeliveryQueue(
                configuration.GetValue<bool>("FeatureFlags:ExternalWrites"),
                configuration.GetValue<bool>("FeatureFlags:InvoiceMarketplaceDeliveryWrites")))
        {
            var message = $"Değişim onaylandı ancak pazaryerine fatura iletme kapalı; mevcut fatura Hepsiburada'ya yeniden gönderilmedi ({facts}).";
            await HepsiburadaExchangeInvoiceResend.NoteAsync(db, tenantId, issueKey, ExchangeInvoiceResendPolicy.DeliveryDisabledCode, message, now, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            throw new JobProcessingException(JobExecutionResult.Blocked(ExchangeInvoiceResendPolicy.DeliveryDisabledCode, message));
        }

        var payload = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["shipmentPackageId"] = package.ExternalPackageId,
            ["invoiceLink"] = link.AbsoluteUri,
            ["invoiceDateTime"] = invoice.IssuedAt?.ToUnixTimeMilliseconds(),
            ["invoiceNumber"] = invoice.InvoiceNumber,
            ["arrangementDate"] = invoice.IssuedAt?.ToString("O", CultureInfo.InvariantCulture),
            ["contentType"] = document!.MimeType,
            ["orderNumber"] = order?.OrderNumber,
            ["micro"] = false
        });
        var context = Context(tenantId, package.ConnectionId, correlationId, ExchangeInvoiceResendPolicy.JobKey(claim.Id), IntegrationOperation.Automatic) with
        {
            IsAutomaticInvoiceMarketplaceDelivery = true,
            IsExchangeInvoiceResend = true
        };
        AdapterResult<InvoiceDeliveryResult> result;
        try
        {
            result = await marketplace.DeliverAsync(context, new(package.ExternalPackageId, "LINK", payload, InvoiceJobReadRules.Hash($"exchange-resend:{claim.Id:N}:{invoice.Id:N}:{package.Id:N}"), order?.StoreFrontCode), cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is not JobProcessingException)
        {
            var message = $"Değişim için fatura Hepsiburada'ya yeniden gönderilirken sonuç alınamadı; otomatik tekrar gönderilmedi ({facts}).";
            await HepsiburadaExchangeInvoiceResend.NoteAsync(db, tenantId, issueKey, ExchangeInvoiceResendPolicy.FailedCode, message, timeProvider.GetUtcNow(), CancellationToken.None);
            await db.SaveChangesAsync(CancellationToken.None);
            throw new JobProcessingException(JobExecutionResult.ManualReview("DELIVERY_RESULT_UNKNOWN", message));
        }

        if (!result.IsSuccess)
        {
            var error = result.Error!;
            await HepsiburadaExchangeInvoiceResend.NoteAsync(db, tenantId, issueKey, ExchangeInvoiceResendPolicy.FailedCode,
                $"Değişim onaylandı ancak mevcut fatura Hepsiburada'ya yeniden gönderilemedi ({facts}): {error.SafeMessage}", timeProvider.GetUtcNow(), CancellationToken.None);
            await db.SaveChangesAsync(CancellationToken.None);
            throw JobProcessingException.FromAdapter(error);
        }

        var done = $"Değişim onaylandı; mevcut fatura Hepsiburada'ya yeniden gönderildi ({facts}).";
        var doneAt = timeProvider.GetUtcNow();
        await HepsiburadaExchangeInvoiceResend.NoteAsync(db, tenantId, issueKey, ExchangeInvoiceResendPolicy.ResentCode, done, doneAt, cancellationToken, resolved: true);
        db.AuditLogs.Add(new AuditLog
        {
            TenantId = tenantId,
            Action = ExchangeInvoiceResendPolicy.ResentCode,
            TargetType = "Invoice",
            TargetId = invoice.Id.ToString("D"),
            Reason = $"exchange-claim:{claim.ExternalClaimId}:package:{package.ExternalPackageId}",
            CorrelationId = correlationId,
            CreatedAt = doneAt
        });
        await db.SaveChangesAsync(cancellationToken);
        return Finished(ExchangeInvoiceResendPolicy.ResentCode, done);
    }

    // In order: the job's target and its gates, the delivery state and the link to send, what the stored state already says, the uncertain delivery's
    // read-back; then the read before the write, the send and its answer (InvoiceDeliverySend).
    private async Task<bool> DeliverSinglePackage(Guid tenantId, Guid jobConnectionId, Guid targetPackageId, string payloadJson, string correlationId, CancellationToken cancellationToken)
    {
        var run = new PackageDelivery { TenantId = tenantId, JobConnectionId = jobConnectionId, TargetPackageId = targetPackageId, PayloadJson = payloadJson, CorrelationId = correlationId };
        if (await LoadDeliveryTarget(run, cancellationToken) is { Stops: true } loaded) return loaded.Answer;
        if (await SettleDeliveryState(run, cancellationToken) is { Stops: true } settled) return settled.Answer;
        if (await ChooseDeliveryLink(run, cancellationToken) is { Stops: true } chosen) return chosen.Answer;
        if (await ApplyStoredDeliveryState(run, cancellationToken) is { Stops: true } stored) return stored.Answer;
        if (await RecoverUncertainDelivery(run, cancellationToken) is { Stops: true } recovered) return recovered.Answer;
        return await send.ReadAndSend(run, cancellationToken);
    }

    // The invoice, the package and the order the job names, and the gates that stop a delivery before anything is read: the invoice's own status, an order cancelled as a whole, an invoice in review that only the owner may take out.
    private async Task<StageOutcome<bool>> LoadDeliveryTarget(PackageDelivery run, CancellationToken cancellationToken)
    {
        var tenantId = run.TenantId;
        var jobConnectionId = run.JobConnectionId;
        var targetPackageId = run.TargetPackageId;
        var payloadJson = run.PayloadJson;
        if (!OneTimeInvoiceDeliveryAuthority.TryReadOneTimeInvoiceDeliveryAuthorization(payloadJson, out var oneTimeAuthorization)) return StageOutcome.Stop(false);
        var invoice = await InvoiceJobLookups.FindInvoice(db, tenantId, payloadJson, cancellationToken);
        if (invoice is null) return StageOutcome.Stop(false);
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
        if (package is null || package.ConnectionId != jobConnectionId) return StageOutcome.Stop(false);
        var platformCode = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == package.ConnectionId).Select(x => x.PlatformCode).SingleOrDefaultAsync(cancellationToken);
        var permanentDocument = await confirmation.LoadPermanentInvoiceDocumentAsync(tenantId, invoice.Id, cancellationToken);
        run.OneTimeAuthorization = oneTimeAuthorization;
        run.Invoice = invoice;
        run.ManualDeliveryRetry = manualDeliveryRetry;
        run.OwnerRetryAfterIdentityChange = ownerRetryAfterIdentityChange;
        run.Package = package;
        run.Order = order;
        run.PlatformCode = platformCode;
        run.PermanentDocument = permanentDocument;
        return StageOutcome.Continue();
    }

    // The delivery state of the package, the link it carried, a link in removal, the one-time delivery's own check, and an uncertain delivery on a marketplace that resends.
    private async Task<StageOutcome<bool>> SettleDeliveryState(PackageDelivery run, CancellationToken cancellationToken)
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
        var state = await confirmation.LoadDeliveryState(tenantId, invoice.Id, package.Id, cancellationToken);
        // A delivery that already carried a link keeps it (resends, confirmation, recovery); one recorded before the link
        // was stored keeps the link it was chosen with then, the latest document's.
        var permanentUrl = state?.InvoiceLink ?? permanentDocument?.PermanentUrl;
        // A link in removal (or already removed) belongs to a cancelled invoice and is never sent again.
        if (InvoiceDeliveryGuardPolicy.StateBlocksDelivery(state?.Status))
            throw new JobProcessingException(JobExecutionResult.Blocked(InvoiceDeliveryGuardPolicy.LinkRevocationOpenCode,
                "Bu paketteki fatura linki kaldırma sürecinde veya kaldırıldı; pazaryerine yeniden gönderilmedi."));
        // A link the marketplace dropped is not put back once the whole order came back: the return may have been stored after this job was
        // queued (by the return read, or while the job waited for its retry). Nor while what the order says cannot be read.
        if (state?.Status == "REVOKED" && await InvoiceAdjustmentTracking.DroppedLinkAsync(db, invoice, cancellationToken) is var link and not DroppedLink.Due)
            throw new JobProcessingException(JobExecutionResult.Blocked(InvoiceDeliveryGuardPolicy.InvoiceNotDeliverableCode, link == DroppedLink.Off
                ? "Siparişin tüm ürünleri iade ya da iptal edildi; pazaryerinden kalkan fatura linki yeniden gönderilmedi. Kesilmiş faturanın e-Arşiv iptali gerekli."
                : "Siparişin durumu incelemede ya da bir iadesinin durumu okunamıyor; pazaryerinden kalkan fatura linki, durum netleşene kadar gönderilmedi. "
                    + "Siparişin ve iadenin durumunu pazaryeri panelinden kontrol edin; durum netleşince link kendiliğinden gider."));
        if (oneTimeAuthorization is not null
            && !await oneTimeAuthority.IsValidOneTimeInvoiceDeliveryAsync(tenantId, jobConnectionId, invoice, package, order?.OrderNumber, oneTimeAuthorization, state, cancellationToken))
            return StageOutcome.Stop(false);
        // Report item 11: an uncertain delivery on n11, Pazarama or PTT AVM goes to the automatic retry schedule. It is
        // settled here, before the document-bound link is chosen below, so a resend carries the same link.
        if (oneTimeAuthorization is null && state?.Status is "UNKNOWN" or "STARTED" && InvoiceDeliveryAutoRetryPolicy.RetriesUncertainDelivery(platformCode)
            && await SettleUncertainDeliveryAsync(tenantId, invoice, package, state, platformCode!, order?.OrderNumber, order?.OrderedAt, order?.LastRemoteModifiedAt, order?.StoreFrontCode, correlationId, cancellationToken))
            return StageOutcome.Stop(true);
        run.State = state;
        run.PermanentUrl = permanentUrl;
        return StageOutcome.Continue();
    }

    // The link a delivery that carried none yet will send: E-Faturam's permanent URL or the panel's document-bound link.
    private async Task<StageOutcome<bool>> ChooseDeliveryLink(PackageDelivery run, CancellationToken cancellationToken)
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
                if (document is null) return StageOutcome.Stop(false);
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
                || !publicDocumentUri.AbsolutePath.StartsWith("/api/v1/public/invoice-documents/", StringComparison.Ordinal)) return StageOutcome.Stop(false);
            permanentUrl = deliveryLinkDocument.PermanentUrl;
        }
        run.PermanentUrl = permanentUrl;
        run.ProviderLinkChosen = providerLinkChosen;
        return StageOutcome.Continue();
    }

    // What the stored delivery state already says: confirmed, submitted, waiting for a confirmation, refused, or interrupted after STARTED.
    private async Task<StageOutcome<bool>> ApplyStoredDeliveryState(PackageDelivery run, CancellationToken cancellationToken)
    {
        var tenantId = run.TenantId;
        var correlationId = run.CorrelationId;
        var oneTimeAuthorization = run.OneTimeAuthorization;
        var invoice = run.Invoice;
        var package = run.Package;
        var platformCode = run.PlatformCode;
        var state = run.State;
        if (state?.Status == "CONFIRMED") return StageOutcome.Stop(true);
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
                return StageOutcome.Stop(await confirmation.ConfirmDelivery(tenantId, invoice, package, state, correlationId, cancellationToken));
            // A previous 201 only proves that Trendyol accepted the link
            // submission. Keep it pending until order stream/webhook data
            // reports invoiceStatus=Invoiced or Rejected.
            InvoiceStatusTransition.Move(invoice, InvoiceStatus.MarketplacePending, null);
            invoice.UpdatedAt = timeProvider.GetUtcNow();
            invoice.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);
            return StageOutcome.Stop(true);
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
            return StageOutcome.Stop(await confirmation.ConfirmDelivery(tenantId, invoice, package, state, correlationId, cancellationToken));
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
        return StageOutcome.Continue();
    }

    // An uncertain delivery (UNKNOWN, or STARTED after a crash) is reconciled by read only; a send is never repeated from here.
    private async Task<StageOutcome<bool>> RecoverUncertainDelivery(PackageDelivery run, CancellationToken cancellationToken)
    {
        var state = run.State;
        if (state?.Status is "UNKNOWN" or "STARTED")
        {
            if (await ReadBackShopifyDelivery(run, cancellationToken) is { Stops: true } shopify) return shopify;
            if (await ReadBackHepsiburadaDelivery(run, cancellationToken) is { Stops: true } hepsiburada) return hepsiburada;
            if (await DecideUncertainDelivery(run, cancellationToken) is { Stops: true } decided) return decided;
        }

        return StageOutcome.Continue();
    }

    // Shopify: the order's metafields are read back before an uncertain delivery is decided.
    private async Task<StageOutcome<bool>> ReadBackShopifyDelivery(PackageDelivery run, CancellationToken cancellationToken)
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
            var unknownPermanentUrl = await confirmation.DeliveredLinkAsync(tenantId, invoice.Id, state, cancellationToken);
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
                await confirmation.SetInvoiceDeliveryOutcome(tenantId, invoice, cancellationToken);
                await db.SaveChangesAsync(cancellationToken);
                return StageOutcome.Stop(true);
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
        return StageOutcome.Continue();
    }

    // Hepsiburada: the order is read live and the package's invoice state refreshed before an uncertain delivery is decided.
    private async Task<StageOutcome<bool>> ReadBackHepsiburadaDelivery(PackageDelivery run, CancellationToken cancellationToken)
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
                await confirmation.SetInvoiceDeliveryOutcome(tenantId, invoice, cancellationToken, confirmedAt);
                await db.SaveChangesAsync(cancellationToken);
                return StageOutcome.Stop(true);
            }
        }
        return StageOutcome.Continue();
    }

    // What the package's invoice state says about an uncertain delivery: confirm it, send again, stop it refused or send it to review; Continue sends it again under the usual gates.
    private async Task<StageOutcome<bool>> DecideUncertainDelivery(PackageDelivery run, CancellationToken cancellationToken)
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
                await confirmation.SetInvoiceDeliveryOutcome(tenantId, invoice, cancellationToken);
                await db.SaveChangesAsync(cancellationToken);
                return StageOutcome.Stop(true);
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
        return StageOutcome.Continue();
    }

    // Report item 11. An uncertain delivery (UNKNOWN, or STARTED after a crash) on n11, Pazarama or PTT AVM. When it is
    // due (InvoiceDeliveryAutoRetryPolicy.UncertainResendDue; at once after the owner's "Tekrar Gönder"): PTT AVM reads
    // the order first and confirms the delivery when its lines say IsInvoice=true (the package was read without an
    // invoice right before the uncertain write); otherwise, and always on n11 and Pazarama, whose new link replaces the
    // earlier one, the state is reopened (RETRYABLE_FAILURE) and the job sends the stored link again under its usual
    // gates. Returns true when the read confirmed it; false when the job goes on to send. Before it is due, or once the
    // resends are used up, the job ends without writing (true, Finished with its note: the five-minute recovery looks
    // again; Tekrar Gönder stays).
    // Only the issued invoice's stored link is ever sent; no invoice is issued here.
    private async Task<bool> SettleUncertainDeliveryAsync(Guid tenantId, Invoice invoice, ShipmentPackage package, MarketplaceDeliveryState state, string platformCode,
        string? orderNumber, DateTimeOffset? orderedAt, DateTimeOffset? lastRemoteModifiedAt, string? storeFrontCode, string correlationId, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var ownerAsked = string.Equals(state.ErrorCode, InvoiceDeliveryAutoRetryPolicy.OwnerRetryCode, StringComparison.Ordinal);
        if (!ownerAsked)
        {
            switch (InvoiceDeliveryAutoRetryPolicy.UncertainResendDue(invoice.DeliveryRetryAttempts, state.UpdatedAt, invoice.IssuedAt ?? invoice.CreatedAt, now))
            {
                case InvoiceDeliveryAutoRetryPolicy.UncertainResend.Wait:
                    return Finished(InvoiceDeliveryAutoRetryPolicy.UncertainResendScheduledCode,
                        "Fatura linkinin pazaryerine ulaşıp ulaşmadığı belirsiz; otomatik tekrar deneme takvimine alındı, zamanı gelince yeniden gönderilecek.");
                case InvoiceDeliveryAutoRetryPolicy.UncertainResend.Exhausted:
                    return Finished(InvoiceDeliveryAutoRetryPolicy.UncertainResendExhaustedCode,
                        "Belirsiz fatura iletimi için otomatik denemeler bitti; pazaryeri panelini kontrol edip faturadan Tekrar Gönder ile gönderebilirsiniz.");
            }
        }
        if (string.Equals(platformCode, PlatformCodes.PttAvm, StringComparison.OrdinalIgnoreCase))
        {
            var read = await marketplace.QueryDeliveryAsync(
                Context(tenantId, package.ConnectionId, correlationId, $"delivery-recovery-read:{invoice.Id:N}"),
                new(package.ExternalPackageId, orderNumber, Lookup: InvoiceJobReadRules.LookupFor(orderedAt, lastRemoteModifiedAt, storeFrontCode, package)),
                cancellationToken);
            if (!read.IsSuccess) throw JobProcessingException.FromAdapter(read.Error!);
            if (MarketplaceInvoiceStatePolicy.FromRemote(read.Value!.RawStatus) == MarketplaceInvoiceStatus.Invoiced)
            {
                AppendDeliveryHistory(state, "CONFIRMED", read.Value.ExternalReference ?? state.ExternalReference ?? package.ExternalPackageId, null, now);
                await confirmation.SetInvoiceDeliveryOutcome(tenantId, invoice, cancellationToken, now);
                await db.SaveChangesAsync(cancellationToken);
                return true;
            }
        }
        if (!ownerAsked) InvoiceDeliveryRetryReader.RecordAutomaticAttempt(invoice, now);
        AppendDeliveryHistory(state, "RETRYABLE_FAILURE", state.ExternalReference, InvoiceDeliveryAutoRetryPolicy.UncertainResendCode, now);
        InvoiceStatusTransition.SetStatus(invoice, InvoiceStatus.MarketplacePending);
        invoice.UpdatedAt = now;
        invoice.BumpVersion();
        await db.SaveChangesAsync(cancellationToken);
        return false;
    }

    private MarketplaceDelivery AppendDeliveryHistory(MarketplaceDeliveryState state, string status, string? externalReference, string? errorCode, DateTimeOffset now) =>
        InvoiceAdjustmentTracking.AppendDeliveryHistory(db, state, status, externalReference, errorCode, now);

    // The adapter context of a call, as InvoicingJobProcessor.Context builds it (two minutes from the clock's now).
    private AdapterContext Context(Guid tenantId, Guid connectionId, string correlationId, string idempotencyKey, IntegrationOperation operation = IntegrationOperation.Manual) =>
        new(tenantId, connectionId, correlationId, idempotencyKey, timeProvider.GetUtcNow().AddMinutes(2), Operation: operation);
}

// What one run of an invoice job class (the marketplace delivery, the submission, the status read, the document, the cancellation, the
// stage probe) left: whether it succeeded, the refusal it named, the note it ended with.
internal sealed record InvoiceDeliveryRun(bool Succeeded, JobExecutionResult? Rejection, JobExecutionResult? Finished);
