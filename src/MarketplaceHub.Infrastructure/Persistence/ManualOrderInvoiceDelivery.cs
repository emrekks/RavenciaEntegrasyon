using System.Globalization;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The manual-order delivery job (MANUAL_ORDER_INVOICE_DELIVERY): sends the document the owner uploaded for an order to the
// order's marketplace, after reading what the marketplace holds, and keeps the delivery's state. Moved out of
// InvoicingJobProcessor unchanged (slice I-e); DI builds it (AddInvoicingJobClasses) on the scope's context, marketplace port
// and clock. A run that stops throws a JobProcessingException with its result, which the processor's ProcessAsync returns.
internal sealed class ManualOrderInvoiceDelivery(AppDbContext db, IInvoiceMarketplacePort marketplace, TimeProvider timeProvider)
{
    // The job's stages, in the order they always ran: read the payload; load the document, package and order; the stops that
    // need no marketplace call; the marketplace's read before the write; the delivery's request; the delivery state marked
    // STARTED; the send; and its confirmation or read-back. A stage that ends the job returns its answer (a stop throws).
    internal async Task<bool> DeliverManualOrderInvoiceDocument(Guid tenantId, Guid jobConnectionId, string payloadJson, string correlationId, CancellationToken cancellationToken)
    {
        if (ReadDeliveryPayload(payloadJson) is not { } request) return false;
        var loaded = await LoadDeliveryAsync(tenantId, jobConnectionId, correlationId, request, cancellationToken);
        if (loaded.Stops) return loaded.Answer;
        var run = loaded.Value;
        if (await StopBeforeTheReadAsync(run, cancellationToken) is { Stops: true } stoppedBeforeTheRead) return stoppedBeforeTheRead.Answer;
        if (await PrecheckMarketplaceAsync(run, cancellationToken) is { Stops: true } settledByThePrecheck) return settledByThePrecheck.Answer;
        var (payloadJsonValue, deliveryRequestHash) = await BuildDeliveryRequestAsync(run, cancellationToken);
        using var write = await TenantGate.BeginWriteAsync(db, tenantId, cancellationToken);
        if (await MarkDeliveryStartedAsync(run, cancellationToken) is { Stops: true } alreadyConfirmed) return alreadyConfirmed.Answer;
        var sent = await SendDeliveryAsync(run, payloadJsonValue, deliveryRequestHash, cancellationToken);
        if (sent.Stops) return sent.Answer;
        return await ConfirmOrReadBackAsync(run, sent.Value, cancellationToken);
    }

    // The job's payload: the document, the package and whether only a read-back may run. Null when it cannot be read.
    private static ManualDeliveryRequest? ReadDeliveryPayload(string payloadJson)
    {
        Guid documentId;
        Guid packageId;
        var inspectionOnly = false;
        try
        {
            using var payloadDocument = JsonDocument.Parse(payloadJson);
            var root = payloadDocument.RootElement;
            if (!root.TryGetProperty("manualOrderInvoiceDocumentId", out var documentValue)
                || documentValue.ValueKind != JsonValueKind.String
                || !Guid.TryParse(documentValue.GetString(), out documentId)
                || !root.TryGetProperty("packageId", out var packageValue)
                || packageValue.ValueKind != JsonValueKind.String
                || !Guid.TryParse(packageValue.GetString(), out packageId)) return null;
            inspectionOnly = root.TryGetProperty("inspectionOnly", out var inspectionValue)
                && inspectionValue.ValueKind == JsonValueKind.True;
        }
        catch (JsonException) { return null; }
        return new(documentId, packageId, inspectionOnly);
    }

    // The active document, the package (not cancelled) and its order, all of the job's connection. Stops (false) when one is
    // missing or they do not belong together, or the document has no public https link.
    private async Task<StageOutcome<bool, ManualDeliveryRun>> LoadDeliveryAsync(Guid tenantId, Guid jobConnectionId, string correlationId, ManualDeliveryRequest request,
        CancellationToken cancellationToken)
    {
        var (documentId, packageId, inspectionOnly) = request;
        var document = await db.ManualOrderInvoiceDocuments.SingleOrDefaultAsync(
            item => item.TenantId == tenantId && item.Id == documentId,
            cancellationToken);
        var package = await db.ShipmentPackages.AsNoTracking().SingleOrDefaultAsync(
            item => item.TenantId == tenantId && item.Id == packageId && item.Status != ShipmentPackageStatus.Cancelled,
            cancellationToken);
        var order = package is null ? null : await db.Orders.AsNoTracking().SingleOrDefaultAsync(
            item => item.TenantId == tenantId && item.Id == package.OrderId,
            cancellationToken);
        if (document is null || document.Status != "ACTIVE" || package is null || order is null
            || document.OrderId != order.Id || package.OrderId != order.Id
            || document.ConnectionId != package.ConnectionId || package.ConnectionId != jobConnectionId
            || string.IsNullOrWhiteSpace(document.DocumentUrl)
            || !ProductPublicationComposer.IsPublicHttpsUrl(document.DocumentUrl)) return StageOutcome.Stop(false);
        return StageOutcome.Continue(new ManualDeliveryRun(tenantId, correlationId, document, package, order) { InspectionOnly = inspectionOnly });
    }

    // The stops that need no marketplace call: the delivery state is read, then a cancelled order, a changed document, a
    // missing invoice date and a marketplace that cannot take this document each stop the job. Sets the run's platform facts.
    private async Task<StageOutcome<bool>> StopBeforeTheReadAsync(ManualDeliveryRun run, CancellationToken cancellationToken)
    {
        var (tenantId, document, package, order) = (run.TenantId, run.Document, run.Package, run.Order);
        var state = await db.ManualOrderInvoiceDeliveryStates.SingleOrDefaultAsync(
            item => item.TenantId == tenantId && item.DocumentId == document.Id && item.PackageId == package.Id,
            cancellationToken);
        run.State = state;
        var documentHash = InvoiceJobReadRules.Hash($"{document.DocumentUrl}\n{document.InvoiceNumber}\n{document.IssuedAt:O}");
        run.DocumentHash = documentHash;
        // An earlier run confirmed this document and died before its job closed: the job is done. Nothing is read, so a read that fails or
        // answers late can neither take the confirmation back nor send the document again.
        if (state is { Status: "CONFIRMED" } && string.Equals(state.RequestHash, documentHash, StringComparison.Ordinal)) return StageOutcome.Stop(true);
        run.InspectionOnly |= ManualInvoiceDeliveryPolicy.RequiresReadOnlyInspection(state?.Status);
        // A fully cancelled order's document is not sent (scan A-2, as the delivery endpoint): a job queued before the
        // cancellation stops here, and only the read-back of a delivery whose earlier result is uncertain still runs. Its
        // state leaves "sırada" for FAILED with the reason, so the owner does not see a delivery waiting for ever.
        if (!run.InspectionOnly && !DashboardMetricPolicy.IsInvoiceEligibleOrder(order.DerivedStatus))
            return StageOutcome.Stop(await StopManualOrderInvoiceDelivery(state, "FAILED", InvoiceDeliveryGuardPolicy.OrderCancelledCode, null,
                "Sipariş iptal edildi; manuel fatura belgesi pazaryerine gönderilmedi.", cancellationToken));
        if (state is not null && !string.Equals(state.RequestHash, documentHash, StringComparison.Ordinal))
        {
            return StageOutcome.Stop(await StopManualOrderInvoiceDelivery(state, "MANUAL_REVIEW", "MANUAL_INVOICE_DELIVERY_DOCUMENT_CHANGED", null,
                "Belirsiz önceki teslim başka bir belge sürümüne ait; belge gönderilmedi.", cancellationToken));
        }

        if (document.IssuedAt is null)
        {
            return StageOutcome.Stop(await StopManualOrderInvoiceDelivery(state, "FAILED", "MANUAL_INVOICE_ISSUED_AT_REQUIRED", null,
                "Platforma iletim için faturanın tarihi gereklidir; belge gönderilmedi.", cancellationToken));
        }

        var platformCode = await db.PlatformConnections.AsNoTracking()
            .Where(connection => connection.TenantId == tenantId && connection.Id == package.ConnectionId)
            .Select(connection => connection.PlatformCode)
            .SingleOrDefaultAsync(cancellationToken);
        run.PlatformCode = platformCode;
        if (!ManualInvoiceDeliveryPolicy.SupportsManualDocument(platformCode)
            || platformCode is PlatformCodes.Shopify or PlatformCodes.N11 && string.IsNullOrWhiteSpace(document.InvoiceNumber))
        {
            return StageOutcome.Stop(await StopManualOrderInvoiceDelivery(state, "FAILED", "MANUAL_INVOICE_PLATFORM_FIELDS_REQUIRED", null,
                "Pazaryeri bu belgeyi gerekli alanlar (fatura numarası) olmadan almıyor; belge gönderilmedi.", cancellationToken));
        }
        // n11, Pazarama and PTT AVM cannot read an invoice back before the write (report item 11): their read answers
        // UNVERIFIED (PTT AVM: true once its lines hold an API invoice), and the owner's local state decides.
        run.ReadsUnverified = ManualInvoiceDeliveryPolicy.ReadsUnverified(platformCode);
        run.ResendReplacesLink = InvoiceDeliveryAutoRetryPolicy.ResendReplacesLink(platformCode);
        return StageOutcome.Continue();
    }

    // What the marketplace holds before the write. An invoice that is this document confirms the delivery; anything that is
    // not a clear "no invoice" (or a delivery that may only be inspected) stops the job. Goes on when the document may be sent.
    private async Task<StageOutcome<bool>> PrecheckMarketplaceAsync(ManualDeliveryRun run, CancellationToken cancellationToken)
    {
        var (tenantId, correlationId, document, package, order, state) = (run.TenantId, run.CorrelationId, run.Document, run.Package, run.Order, run.State);
        var (platformCode, readsUnverified, resendReplacesLink) = (run.PlatformCode, run.ReadsUnverified, run.ResendReplacesLink);
        var deliveryContext = Context(tenantId, package.ConnectionId, correlationId,
            state?.IdempotencyKey ?? $"manual-invoice-delivery:{document.Id:N}:{package.Id:N}");
        var reference = new ExternalInvoiceDeliveryReference(
            package.ExternalPackageId,
            order.OrderNumber,
            platformCode == PlatformCodes.Shopify ? InvoiceJobReadRules.ShopifyOrderGid(order.ExternalOrderId) : null,
            readsUnverified ? null : document.InvoiceNumber,
            readsUnverified ? null : document.DocumentUrl,
            InvoiceJobReadRules.LookupFor(order.OrderedAt, order.LastRemoteModifiedAt, order.StoreFrontCode, package));
        run.DeliveryContext = deliveryContext;
        run.Reference = reference;
        var before = await marketplace.QueryDeliveryAsync(deliveryContext, reference, cancellationToken);
        // Nothing of this document was ever sent and nothing is sent now: the read is tried again (a temporary error) or the owner may send
        // again (FAILED). Kept in review, the delivery would be read only from then on, though no earlier send is uncertain.
        if (!before.IsSuccess && !run.InspectionOnly)
        {
            var error = before.Error!;
            if (error.Class is AdapterErrorClass.TransientNetwork or AdapterErrorClass.RateLimit or AdapterErrorClass.Remote5xx)
            {
                if (state is not null) SetManualInvoiceDeliveryState(state, "RETRYABLE_FAILURE", error.Code, null, timeProvider.GetUtcNow());
                await db.SaveChangesAsync(cancellationToken);
                throw new JobProcessingException(JobExecutionResult.Retry(error.Code,
                    "Pazaryerindeki fatura durumu geçici bir hata yüzünden okunamadı; belge gönderilmedi, yeniden denenecek.",
                    error.RetryAfter ?? TimeSpan.FromSeconds(30), deliveryContext.IdempotencyKey));
            }
            return StageOutcome.Stop(await StopManualOrderInvoiceDelivery(state, "FAILED", error.Code, null,
                "Pazaryerindeki fatura durumu okunamadı; belge gönderilmedi. Nedeni giderip belgeyi yeniden iletebilirsiniz.", cancellationToken));
        }
        if (!before.IsSuccess)
        {
            return StageOutcome.Stop(await StopManualOrderInvoiceDelivery(state, "MANUAL_REVIEW", before.Error!.Code, null,
                "Pazaryerindeki fatura durumu okunamadı; belge gönderilmedi.", cancellationToken));
        }

        var beforeStatus = MarketplaceInvoiceStatePolicy.FromRemote(before.Value!.RawStatus,
            invoiceNumber: before.Value.VerifiedInvoiceNumber, invoiceUrl: before.Value.VerifiedInvoiceLink);
        if (readsUnverified && MarketplaceInvoiceStatePolicy.IsUnverified(before.Value.RawStatus))
        {
            // Nothing local may say the order already holds an invoice (an observed one, a hand-set "uploaded").
            if (MarketplaceInvoiceStatePolicy.UnverifiedReadShowsInvoice(package.MarketplaceInvoiceStatus, package.ManualInvoiceStatus))
                return StageOutcome.Stop(await StopManualOrderInvoiceDelivery(state, "MANUAL_REVIEW", "PLATFORM_INVOICE_ALREADY_PRESENT", before.Value.ExternalReference,
                    "Siparişte pazaryeri faturası var veya fatura yüklendi olarak işaretlenmiş; belge gönderilmedi.", cancellationToken));
            // No invoice is visible: on n11 and Pazarama a new link replaces any earlier one, and PTT AVM's lines say no
            // API invoice is there (an earlier uncertain send did not land), so the document is sent.
            beforeStatus = MarketplaceInvoiceStatus.NotInvoiced;
            if (resendReplacesLink || platformCode == PlatformCodes.PttAvm)
            {
                // The read-back becomes a send here, and a cancelled order's document is never sent (StopBeforeTheReadAsync).
                if (run.InspectionOnly && !DashboardMetricPolicy.IsInvoiceEligibleOrder(order.DerivedStatus))
                    return StageOutcome.Stop(await StopManualOrderInvoiceDelivery(state, "MANUAL_REVIEW", InvoiceDeliveryGuardPolicy.OrderCancelledCode, before.Value.ExternalReference,
                        "Sipariş iptal edildi; önceki iletimin sonucu belirsiz, manuel fatura belgesi yeniden gönderilmedi.", cancellationToken));
                run.InspectionOnly = false;
            }
        }
        // PTT AVM: an earlier uncertain send of this document that its lines now show (IsInvoice=true; the package was
        // read without an invoice right before it) is this delivery.
        if (platformCode == PlatformCodes.PttAvm && beforeStatus == MarketplaceInvoiceStatus.Invoiced && state?.Status is "UNKNOWN" or "STARTED")
        {
            await ConfirmManualOrderInvoiceDelivery(tenantId, package, state, before.Value.ExternalReference, document.InvoiceNumber, document.DocumentUrl, cancellationToken);
            return StageOutcome.Stop(true);
        }
        if (beforeStatus == MarketplaceInvoiceStatus.Invoiced)
        {
            if (!ManualInvoiceIdentityMatches(document, before.Value.VerifiedInvoiceNumber, before.Value.VerifiedInvoiceLink))
                return StageOutcome.Stop(await StopManualOrderInvoiceDelivery(state, "MANUAL_REVIEW", "MARKETPLACE_HAS_DIFFERENT_OR_UNVERIFIABLE_INVOICE", before.Value.ExternalReference,
                    "Pazaryerinde farklı veya doğrulanamayan bir fatura var; üzerine yazılmadı.", cancellationToken));
            await ConfirmManualOrderInvoiceDelivery(tenantId, package, state, before.Value.ExternalReference, before.Value.VerifiedInvoiceNumber, before.Value.VerifiedInvoiceLink, cancellationToken);
            return StageOutcome.Stop(true);
        }
        if (beforeStatus != MarketplaceInvoiceStatus.NotInvoiced)
        {
            return StageOutcome.Stop(await StopManualOrderInvoiceDelivery(state, "MANUAL_REVIEW", "MARKETPLACE_INVOICE_PRECHECK_NOT_CLEAR", before.Value.ExternalReference,
                "Pazaryeri açık bir 'fatura yok' cevabı vermedi; belge gönderilmedi.", cancellationToken));
        }
        var inspectionOnly = run.InspectionOnly;
        var resendSettlesUncertainty = readsUnverified && !inspectionOnly && beforeStatus == MarketplaceInvoiceStatus.NotInvoiced;
        if (inspectionOnly || !resendSettlesUncertainty && !ManualInvoiceDeliveryPolicy.CanSubmitAfterPrecheck(state?.Status, beforeStatus))
        {
            return StageOutcome.Stop(await StopManualOrderInvoiceDelivery(state, "MANUAL_REVIEW", "MANUAL_INVOICE_DELIVERY_ABSENCE_REQUIRES_REVIEW", before.Value.ExternalReference,
                "Önceki iletimin sonucu belirsizdi ve pazaryerinde fatura görünmüyor; yeni gönderim yapılmadı, inceleme gerekiyor.", cancellationToken));
        }
        return StageOutcome.Continue();
    }

    // The delivery's request: the fields every marketplace takes and each marketplace's own, serialized, with its hash.
    private async Task<(string PayloadJson, string RequestHash)> BuildDeliveryRequestAsync(ManualDeliveryRun run, CancellationToken cancellationToken)
    {
        var (tenantId, document, package, order, platformCode) = (run.TenantId, run.Document, run.Package, run.Order, run.PlatformCode);
        var deliveryPayload = new Dictionary<string, object?>
        {
            ["shipmentPackageId"] = package.ExternalPackageId,
            ["invoiceLink"] = document.DocumentUrl,
            ["invoiceDateTime"] = document.IssuedAt!.Value.ToUnixTimeMilliseconds(),
            ["invoiceNumber"] = document.InvoiceNumber,
            ["micro"] = InvoiceJobReadRules.NeedsMicroExportInvoiceFields(platformCode, order.StoreFrontCode, order.CustomerSnapshotJson)
        };
        if (platformCode == PlatformCodes.Hepsiburada)
        {
            deliveryPayload["arrangementDate"] = document.IssuedAt.Value.ToString("O", CultureInfo.InvariantCulture);
            deliveryPayload["contentType"] = "application/pdf";
            deliveryPayload["orderNumber"] = order.OrderNumber;
        }
        if (platformCode == PlatformCodes.Shopify) deliveryPayload["shopifyOrderId"] = InvoiceJobReadRules.ShopifyOrderGid(order.ExternalOrderId);
        // The same fields the automatic delivery sends to n11, Pazarama and PTT AVM; their adapters apply each
        // marketplace's rules (n11: https link to a pdf/png/jpeg, 16-character number; the .pdf form of an uploaded PDF).
        if (platformCode is PlatformCodes.N11 or PlatformCodes.Pazarama or PlatformCodes.PttAvm) deliveryPayload["orderNumber"] = order.OrderNumber;
        if (platformCode == PlatformCodes.Pazarama) deliveryPayload["pazaramaOrderId"] = InvoiceJobReadRules.PazaramaOrderId(order.CustomerSnapshotJson);
        if (platformCode == PlatformCodes.PttAvm)
            deliveryPayload["lineItemIds"] = await db.OrderLines.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.OrderId == package.OrderId && x.OrderedQuantity > x.CancelledQuantity)
                .OrderBy(x => x.ExternalLineId)
                .Select(x => x.ExternalLineId)
                .ToListAsync(cancellationToken);
        var payloadJsonValue = JsonSerializer.Serialize(deliveryPayload);
        var deliveryRequestHash = InvoiceJobReadRules.Hash(payloadJsonValue);
        return (payloadJsonValue, deliveryRequestHash);
    }

    // The delivery state before the send: created STARTED, or an earlier one set STARTED again with one more attempt, and
    // saved. Stops (true) when an earlier run already confirmed it (nothing is sent); goes on when the send goes ahead.
    private async Task<StageOutcome<bool>> MarkDeliveryStartedAsync(ManualDeliveryRun run, CancellationToken cancellationToken)
    {
        var (tenantId, document, package, state, documentHash) = (run.TenantId, run.Document, run.Package, run.State, run.DocumentHash);
        if (state is null)
        {
            state = new ManualOrderInvoiceDeliveryState
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                DocumentId = document.Id,
                ConnectionId = package.ConnectionId,
                PackageId = package.Id,
                IdempotencyKey = $"manual-invoice-delivery:{document.Id:N}:{package.Id:N}",
                RequestHash = documentHash,
                Status = "STARTED",
                AttemptCount = 1,
                CreatedAt = timeProvider.GetUtcNow(),
                UpdatedAt = timeProvider.GetUtcNow(),
                Version = 1
            };
            db.ManualOrderInvoiceDeliveryStates.Add(state);
            run.State = state;
        }
        else
        {
            if (state.Status == "CONFIRMED") return StageOutcome.Stop(true);
            state.Status = "STARTED";
            state.ErrorCode = null;
            state.AttemptCount++;
            state.UpdatedAt = timeProvider.GetUtcNow();
            state.CompletedAt = null;
            state.BumpVersion();
        }
        await db.SaveChangesAsync(cancellationToken);
        return StageOutcome.Continue();
    }

    // The send, as an explicit manual delivery. A timeout, an exception or a refusal stops the job (a safe temporary error
    // is retried); it goes on with the result when the marketplace accepted it.
    private async Task<StageOutcome<bool, AdapterResult<InvoiceDeliveryResult>>> SendDeliveryAsync(ManualDeliveryRun run, string payloadJsonValue,
        string deliveryRequestHash, CancellationToken cancellationToken)
    {
        var (tenantId, correlationId, package, order, state) = (run.TenantId, run.CorrelationId, run.Package, run.Order, run.State!);
        AdapterResult<InvoiceDeliveryResult> submitted;
        try
        {
            var explicitContext = Context(tenantId, package.ConnectionId, correlationId, state.IdempotencyKey, IntegrationOperation.Manual) with
            {
                IsExplicitManualInvoiceDelivery = true
            };
            submitted = await marketplace.DeliverAsync(explicitContext,
                new(package.ExternalPackageId, "LINK", payloadJsonValue, deliveryRequestHash, order.StoreFrontCode), cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return StageOutcome.Stop(await StopManualOrderInvoiceDelivery(state, "UNKNOWN", "MANUAL_INVOICE_DELIVERY_TIMEOUT", null,
                "Fatura iletimi zaman aşımına uğradı; sonuç doğrulanmadan yeniden gönderilmedi.", CancellationToken.None));
        }
        catch (Exception)
        {
            return StageOutcome.Stop(await StopManualOrderInvoiceDelivery(state, "UNKNOWN", "MANUAL_INVOICE_DELIVERY_RESULT_UNKNOWN", null,
                "Fatura iletiminin sonucu kesinleşmedi; yeniden gönderilmedi.", CancellationToken.None));
        }

        if (!submitted.IsSuccess)
        {
            var outcome = InvoiceDeliveryFailurePolicy.Classify(submitted.Error!.Class);
            var newState = outcome switch
            {
                InvoiceDeliveryFailureDisposition.Retry => "RETRYABLE_FAILURE",
                InvoiceDeliveryFailureDisposition.Unknown => "UNKNOWN",
                _ => "FAILED"
            };
            if (outcome == InvoiceDeliveryFailureDisposition.Retry)
            {
                SetManualInvoiceDeliveryState(state, newState, submitted.Error.Code, submitted.Value?.ExternalReference, timeProvider.GetUtcNow());
                await db.SaveChangesAsync(cancellationToken);
                throw new JobProcessingException(JobExecutionResult.Retry(submitted.Error.Code,
                    "Pazaryeri faturayı kesin olarak kabul etmedi; güvenli geçici hata yeniden denenecek.",
                    submitted.Error.RetryAfter ?? TimeSpan.FromSeconds(30), state.IdempotencyKey));
            }
            return StageOutcome.Stop(await StopManualOrderInvoiceDelivery(state, newState, submitted.Error.Code, submitted.Value?.ExternalReference,
                newState == "FAILED"
                    ? "Pazaryeri fatura iletimini reddetti; yeniden gönderilmedi."
                    : "Pazaryerinin fatura iletimine cevabı kesinleşmedi; yeniden gönderilmedi.", cancellationToken));
        }
        return StageOutcome.Continue(submitted);
    }

    // After an accepted send: the same attempt's verified invoice, or the marketplace read again, confirms the delivery; an
    // invoice that cannot be verified leaves it UNKNOWN for review, never sent again.
    private async Task<bool> ConfirmOrReadBackAsync(ManualDeliveryRun run, AdapterResult<InvoiceDeliveryResult> submitted, CancellationToken cancellationToken)
    {
        var (tenantId, document, package, state, deliveryContext, reference) = (run.TenantId, run.Document, run.Package, run.State, run.DeliveryContext, run.Reference);
        if (submitted.Value!.SameAttemptVerified)
        {
            await ConfirmManualOrderInvoiceDelivery(tenantId, package, state,
                submitted.Value.ExternalReference,
                submitted.Value.VerifiedInvoiceNumber,
                submitted.Value.VerifiedInvoiceLink,
                cancellationToken);
            return true;
        }

        var after = await marketplace.QueryDeliveryAsync(deliveryContext, reference, cancellationToken);
        if (after.IsSuccess && MarketplaceInvoiceStatePolicy.FromRemote(after.Value!.RawStatus,
                invoiceNumber: after.Value.VerifiedInvoiceNumber, invoiceUrl: after.Value.VerifiedInvoiceLink) == MarketplaceInvoiceStatus.Invoiced
            && ManualInvoiceIdentityMatches(document, after.Value.VerifiedInvoiceNumber, after.Value.VerifiedInvoiceLink))
        {
            await ConfirmManualOrderInvoiceDelivery(tenantId, package, state, after.Value.ExternalReference,
                after.Value.VerifiedInvoiceNumber, after.Value.VerifiedInvoiceLink, cancellationToken);
            return true;
        }

        var readbackCode = !after.IsSuccess ? after.Error!.Code : "MANUAL_INVOICE_DELIVERY_READBACK_UNVERIFIED";
        return await StopManualOrderInvoiceDelivery(state, "UNKNOWN", readbackCode, submitted.Value.ExternalReference,
            "Pazaryeri iletimi kabul etti ancak fatura siparişte doğrulanamadı; yeniden gönderilmedi.", cancellationToken);
    }

    // The job payload's fields.
    private readonly record struct ManualDeliveryRequest(Guid DocumentId, Guid PackageId, bool InspectionOnly);

    // One run's facts, passed from stage to stage: the records, then what the stages learn (the delivery state, whether only a
    // read-back may run, the document's hash, the platform facts, the read's context and reference).
    private sealed class ManualDeliveryRun(Guid tenantId, string correlationId, ManualOrderInvoiceDocument document, ShipmentPackage package, Order order)
    {
        public Guid TenantId { get; } = tenantId;
        public string CorrelationId { get; } = correlationId;
        public ManualOrderInvoiceDocument Document { get; } = document;
        public ShipmentPackage Package { get; } = package;
        public Order Order { get; } = order;
        public ManualOrderInvoiceDeliveryState? State { get; set; }
        public bool InspectionOnly { get; set; }
        public string DocumentHash { get; set; } = "";
        public string? PlatformCode { get; set; }
        public bool ReadsUnverified { get; set; }
        public bool ResendReplacesLink { get; set; }
        public AdapterContext DeliveryContext { get; set; } = null!;
        public ExternalInvoiceDeliveryReference Reference { get; set; } = null!;
    }

    // A manual-order delivery that did not end in a verified invoice is not a success: the job ends in review, or blocked
    // when the marketplace refused it or the request cannot be sent, with the delivery state's own code. A job marked
    // SUCCEEDED for a timeout or a refusal hid the problem from the job list.
    private async Task<bool> StopManualOrderInvoiceDelivery(ManualOrderInvoiceDeliveryState? state, string status, string errorCode,
        string? externalReference, string message, CancellationToken cancellationToken)
    {
        if (state is not null) SetManualInvoiceDeliveryState(state, status, errorCode, externalReference, timeProvider.GetUtcNow());
        await db.SaveChangesAsync(cancellationToken);
        throw new JobProcessingException(status == "FAILED"
            ? JobExecutionResult.Blocked(errorCode, message)
            : JobExecutionResult.ManualReview(errorCode, message));
    }

    private async Task ConfirmManualOrderInvoiceDelivery(Guid tenantId, ShipmentPackage package,
        ManualOrderInvoiceDeliveryState? state, string? externalReference, string? verifiedInvoiceNumber, string? verifiedInvoiceLink,
        CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        if (state is not null) SetManualInvoiceDeliveryState(state, "CONFIRMED", null, externalReference, now);
        var trackedPackage = await db.ShipmentPackages.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == package.Id, cancellationToken);
        if (trackedPackage is not null)
        {
            MarketplaceInvoiceReferenceHistoryRecorder.RecordPreviousReferences(
                db, trackedPackage, verifiedInvoiceNumber, verifiedInvoiceLink, now, "MANUAL_DELIVERY_READBACK");
            trackedPackage.MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.Invoiced;
            trackedPackage.MarketplaceInvoiceNumber = verifiedInvoiceNumber;
            trackedPackage.MarketplaceInvoiceUrl = verifiedInvoiceLink;
            trackedPackage.MarketplaceInvoiceObservedAt = now;
            trackedPackage.UpdatedAt = now;
            trackedPackage.BumpVersion();
        }
        await db.SaveChangesAsync(cancellationToken);
    }

    private static void SetManualInvoiceDeliveryState(ManualOrderInvoiceDeliveryState state, string status, string? errorCode, string? externalReference, DateTimeOffset now)
    {
        state.Status = status;
        state.ErrorCode = errorCode;
        state.ExternalReference = externalReference;
        state.UpdatedAt = now;
        state.CompletedAt = status is "CONFIRMED" or "FAILED" or "MANUAL_REVIEW" ? now : null;
        state.BumpVersion();
    }

    private static bool ManualInvoiceIdentityMatches(ManualOrderInvoiceDocument document, string? remoteNumber, string? remoteUrl)
    {
        if (!string.IsNullOrWhiteSpace(document.InvoiceNumber) && !string.IsNullOrWhiteSpace(remoteNumber)
            && !string.Equals(document.InvoiceNumber.Trim(), remoteNumber.Trim(), StringComparison.Ordinal)) return false;
        if (!string.IsNullOrWhiteSpace(remoteUrl)
            && !string.Equals(document.DocumentUrl.TrimEnd('/'), remoteUrl.Trim().TrimEnd('/'), StringComparison.OrdinalIgnoreCase)) return false;
        var numberMatches = !string.IsNullOrWhiteSpace(document.InvoiceNumber)
            && string.Equals(document.InvoiceNumber.Trim(), remoteNumber?.Trim(), StringComparison.Ordinal);
        var urlMatches = !string.IsNullOrWhiteSpace(remoteUrl)
            && string.Equals(document.DocumentUrl.TrimEnd('/'), remoteUrl.Trim().TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
        return numberMatches || urlMatches;
    }

    // The adapter context of a call, as InvoicingJobProcessor.Context builds it (two minutes from the clock's now).
    private AdapterContext Context(Guid tenantId, Guid connectionId, string correlationId, string idempotencyKey, IntegrationOperation operation = IntegrationOperation.Manual) =>
        new(tenantId, connectionId, correlationId, idempotencyKey, timeProvider.GetUtcNow().AddMinutes(2), Operation: operation);
}
